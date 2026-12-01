using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// 🚨 A hub turn must start with NO ambient identity but its own delivery's: never the identity
/// of whichever flow happened to start the hub's drain.
///
/// <para><b>The mechanism under test.</b> <see cref="AccessService.Context"/> and
/// <see cref="AccessService.CircuitContext"/> are <c>AsyncLocal</c>s, so they travel with the
/// <c>ExecutionContext</c>. A hub's turn pump is started by <c>Task.Factory.StartNew</c> from the
/// thread that posted to the idle hub (or from the thread that completed an async turn), and that
/// task CAPTURES the starter's <c>ExecutionContext</c>. Every turn the drain then trampolines
/// through, up to a batch, runs under it, whoever sent the message. The delivery pipeline
/// overwrites <c>Context</c> only when the delivery carries a USER identity, and nothing ever
/// overwrote <c>CircuitContext</c>, so a turn for user B could read user A's identity, and the
/// post pipeline (<c>Context ?? CircuitContext ?? standing identity</c>) stamped A on B's
/// follow-up posts.</para>
///
/// <para><b>How the test makes it deterministic.</b> carol's flow posts <c>Warmup</c> to the idle
/// host, so carol's flow starts the drain. Inside the Warmup turn the handler enqueues <c>Probe</c>
/// from a CLEAN <c>ExecutionContext</c>, the way an unrelated caller would. The hub is busy, so
/// Probe is queued behind Warmup and the same drain task runs it next: Probe runs on the drain
/// carol started, although nothing about Probe involves carol. No sleep, no race.</para>
///
/// <para>See Doc/Architecture/AccessContextPropagation → "A turn inherits nothing".</para>
/// </summary>
public class AHubTurnInheritsNoPreviousUsersIdentityTest(ITestOutputHelper output) : HubTestBase(output)
{
    private static readonly AccessContext Carol = new() { ObjectId = "carol", Name = "Carol" };
    private static readonly AccessContext Bob = new() { ObjectId = "bob", Name = "Bob" };

    private sealed record Warmup(string ProbeMode);
    private sealed record Probe;

    // Identity-free control traffic ([CanBeIgnored] is exempt from the never-null rule, so it is
    // legitimately delivered with NO AccessContext): heartbeats, disposal, timers. Its handler then
    // does something that is not identity-free.
    [CanBeIgnored]
    private sealed record Tick;
    private sealed record Echo;

    /// <summary>What the Probe turn saw, and what its un-attributed follow-up post was stamped with.</summary>
    private sealed record Observation(string? Context, string? CircuitContext, string? EchoStampedAs);

    private readonly ReplaySubject<(string? Context, string? Circuit)> probeSeen = new();
    private readonly ReplaySubject<string?> echoSeen = new();

    // Captured on the test thread BEFORE any identity is set: the "unrelated caller" flow.
    private readonly ExecutionContext cleanFlow = CaptureClean();

    private static ExecutionContext CaptureClean()
        => ExecutionContext.Capture()
           ?? throw new InvalidOperationException("the test thread must not run with ExecutionContext flow suppressed");

    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => configuration
            .WithTypes(typeof(Warmup), typeof(Probe), typeof(Tick), typeof(Echo))
            .WithHandler<Warmup>((hub, request) =>
            {
                // Enqueue Probe from a CLEAN flow while this turn is still running: it lands
                // behind Warmup on the drain carol's post started.
                var mode = request.Message.ProbeMode;
                ExecutionContext.Run(cleanFlow.CreateCopy(), _ =>
                {
                    if (mode == "bob")
                        hub.Post(new Probe(), o => o.WithTarget(hub.Address).WithAccessContext(Bob));
                    else
                        hub.Post(new Tick(), o => o.WithTarget(hub.Address));
                }, null);
                return request.Processed();
            })
            .WithHandler<Probe>((hub, request) =>
            {
                var access = hub.ServiceProvider.GetRequiredService<AccessService>();
                probeSeen.OnNext((access.Context?.ObjectId, access.CircuitContext?.ObjectId));
                // A follow-up post with NO explicit identity: the post pipeline resolves it from
                // the ambient. It must never resolve to carol.
                hub.Post(new Echo(), o => o.WithTarget(hub.Address));
                return request.Processed();
            })
            .WithHandler<Tick>((hub, request) =>
            {
                var access = hub.ServiceProvider.GetRequiredService<AccessService>();
                probeSeen.OnNext((access.Context?.ObjectId, access.CircuitContext?.ObjectId));
                hub.Post(new Echo(), o => o.WithTarget(hub.Address));
                return request.Processed();
            })
            .WithHandler<Echo>((hub, request) =>
            {
                echoSeen.OnNext(request.AccessContext?.ObjectId);
                return request.Processed();
            });

    private async Task<Observation> RunAsync(string kickerKind, string probeMode)
    {
        var host = GetHost(c => ConfigureHost(c).WithPostingIdentity(PostingIdentity.User));
        var access = host.ServiceProvider.GetRequiredService<AccessService>();
        var ct = TestContext.Current.CancellationToken;

        // carol's flow starts the host's drain. "circuit" = a Blazor inbound activity
        // (CircuitAccessHandler); "request" = a hub turn or HTTP request running as carol.
        await Task.Run(() =>
        {
            if (kickerKind == "circuit")
                access.SetCircuitContext(Carol);
            else
                access.SetContext(Carol);
            host.Post(new Warmup(probeMode), o => o.WithTarget(host.Address).WithAccessContext(Carol));
        }, ct);

        var probe = await probeSeen.FirstAsync().Timeout(10.Seconds()).ToTask(ct);
        // A refused follow-up never reaches Echo: "nothing within 2 s" is the fail-closed answer.
        var echo = await echoSeen.FirstAsync().Timeout(2.Seconds(), Observable.Return<string?>("(refused)")).ToTask(ct);
        var seen = new Observation(probe.Context, probe.Circuit, echo);
        return seen;
    }

    /// <summary>
    /// A Blazor circuit's identity (carol) starts the drain; bob's own message runs next on it.
    /// Bob's turn must see bob, and NO circuit identity: a hub turn is not on any circuit.
    /// </summary>
    [Fact]
    public async Task A_circuit_identity_does_not_reach_another_users_turn()
    {
        var seen = await RunAsync("circuit", "bob");

        seen.Context.Should().Be("bob", because: "the turn runs as its delivery's user");
        seen.CircuitContext.Should().BeNull(
            because: "a hub turn is no Blazor circuit's inbound activity. A non-null value here is the " +
                     "circuit identity of whichever flow STARTED the drain, inherited through the " +
                     "ExecutionContext the pump task captured, and it is the post pipeline's fallback " +
                     "for any post that loses Context on the way");
        seen.EchoStampedAs.Should().Be("bob");
    }

    /// <summary>
    /// The drain was started by carol's circuit; the next turn is identity-free control traffic
    /// (no user). Its un-attributed follow-up must not be stamped as carol: it is refused (no
    /// identity, no delivery) or, on a System hub, runs as System.
    /// </summary>
    [Fact]
    public async Task A_circuit_identity_is_not_stamped_on_a_turn_that_carries_no_user()
    {
        var seen = await RunAsync("circuit", "unattributed");

        seen.Context.Should().NotBe("carol");
        seen.CircuitContext.Should().NotBe("carol");
        seen.EchoStampedAs.Should().NotBe("carol",
            because: "the follow-up was posted by a turn that has nothing to do with carol. Stamping " +
                     "carol hands carol's rights to whatever this turn does: the cross-user leak");
    }

    /// <summary>
    /// Same, with carol's REQUEST context (a hub turn or HTTP request running as carol) as the
    /// starter of the drain: the delivery pipeline keeps the inherited Context for a delivery that
    /// carries no user.
    /// </summary>
    [Fact]
    public async Task A_request_identity_is_not_stamped_on_a_turn_that_carries_no_user()
    {
        var seen = await RunAsync("request", "unattributed");

        seen.Context.Should().NotBe("carol",
            because: "Context of a turn is its delivery's user or nothing, never the previous " +
                     "flow's — the pump task must not hand the starter's identity on");
        seen.EchoStampedAs.Should().NotBe("carol");
    }

    /// <summary>
    /// The control: the circuit's OWN flow posting directly (a Blazor event handler, not a hub turn)
    /// still carries the circuit's user. The post pipeline runs synchronously inside Post on the
    /// caller's flow, so the circuit identity is resolved there and travels on the delivery.
    /// </summary>
    [Fact]
    public async Task A_circuits_own_post_still_carries_the_circuit_user()
    {
        var host = GetHost(c => ConfigureHost(c).WithPostingIdentity(PostingIdentity.User));
        var access = host.ServiceProvider.GetRequiredService<AccessService>();
        var ct = TestContext.Current.CancellationToken;

        await Task.Run(() =>
        {
            access.SetCircuitContext(Carol);
            try { host.Post(new Probe(), o => o.WithTarget(host.Address)); }
            finally { access.SetCircuitContext(null); }
        }, ct);

        var probe = await probeSeen.FirstAsync().Timeout(10.Seconds()).ToTask(ct);
        probe.Context.Should().Be("carol",
            because: "the circuit's own post is stamped with the circuit user on the circuit's flow, " +
                     "and the turn runs as that delivery's user");
        var echo = await echoSeen.FirstAsync().Timeout(10.Seconds()).ToTask(ct);
        echo.Should().Be("carol", because: "a follow-up inside carol's own turn runs as carol");
    }
}
