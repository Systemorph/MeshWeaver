using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>A <see cref="GetDataRequest"/> is ONE read and gets ONE answer</b> — the root of
/// <see href="https://github.com/Systemorph/MeshWeaver/issues/5636">#5636</see>:
///
/// <code>
/// MESSAGE STORM detected in hub Hosting/Build: the key (sender=Hosting/Build,
///   target=portal/reads-rqEH…, type=GetDataResponse) exceeded 2000 messages within 1s
/// </code>
///
/// <para>The generic read handler (<c>DataExtensions.HandleGetDataRequest</c>) subscribed the owner's
/// workspace stream for the reference and posted a <see cref="GetDataResponse"/> for EVERY emission —
/// "no Take(1): updates flow continuously to the consumer". There is no such consumer: a requester
/// correlates the reply through an <c>AsyncSubject</c> that takes exactly one and is then removed, so
/// every later response arrives with no subject and is dropped ("No subject found for response …
/// treating as processed"). Meanwhile the owner's subscription lived until the OWNER died. So every
/// one-shot read ever served by a long-lived hub stayed subscribed, and each change to that node
/// shipped one dead response per read ever taken — the key #5636 reports (one long-lived node hub,
/// one reads hub, GetDataResponse), which on memex reached 2001 in a second
/// before the storm breaker cut it.</para>
///
/// <para>This measures the dead responses at the REQUESTER, which is where they were being dropped,
/// and requires none. The control proves the instrument can count one.</para>
/// </summary>
public class OneReadOneAnswerTest : MonolithMeshTestBase
{
    private const string NodeId = "OneReadOneAnswerProbe";
    private static readonly string NodePath = $"{TestPartition}/{NodeId}";

    /// <summary>How many times the node changes after the read was answered.</summary>
    private const int Changes = 5;

    private readonly DroppedResponseCapture _capture = new();

    public OneReadOneAnswerTest(ITestOutputHelper output) : base(output)
        // After the base constructor's ClearProviders(). The drop is reported at Debug by the
        // requester's MessageHub, so this provider — and only this provider — reads that category
        // at Debug; nothing else in the mesh changes level.
        => Services.AddLogging(l =>
        {
            l.Services.AddSingleton<ILoggerProvider>(_capture);
            l.AddFilter<DroppedResponseCapture>(typeof(MessageHub).FullName, LogLevel.Debug);
        });

    /// <summary>
    /// 🚨 THE MEASUREMENT. Read a node once, change it <see cref="Changes"/> times, and the reader
    /// must receive no response beyond the one it asked for.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task AReadOfANodeThatThenChanges_IsAnsweredOnce_NotOncePerChange()
    {
        var ct = TestContext.Current.CancellationToken;
        await NodeFactory.CreateNode(new MeshNode(NodeId, TestPartition) { Name = "v0", NodeType = "Markdown" })
            .Should().Emit("the node must exist, or the read is answered as absent and never subscribes", cancellationToken: ct);

        var reader = GetClient();
        var first = await reader.Observe(new GetDataRequest(new MeshNodeReference()), o => o.WithTarget(new Address(NodePath)))
            .Take(1).Timeout(TimeSpan.FromSeconds(20)).Await(ct);
        first.Message.Should().BeOfType<GetDataResponse>();
        // The drop line names no hub, so the reading is a DELTA across the window below — taken
        // after the answered read, so the read itself cannot contribute.
        var before = _capture.DroppedIds.Count;

        // 🚨 THE FENCE (#10205). A second read is NOT a barrier: the owner answers a MeshNodeReference
        // read from the read-validator pipeline's own Subscribe, so two reads' answers are not ordered,
        // and a zero read behind one can mean "the dead responses are still on their way". Instead the
        // OWNER posts one response nobody awaits, from a subscription to the very stream the read
        // handler serves from, taken AFTER the read. A stream notifies its subscribers in subscription
        // order, so a read that is still listening has posted its response to the last change before
        // this one, on the same route to the same reader, and one hub's posts to one target stay in
        // order. Its arrival, by id, is the proof that everything ahead of it has arrived — and that
        // the instrument counts.
        var owner = Mesh.GetHostedHub(new Address(NodePath), HostedHubCreation.Never)
            ?? throw new InvalidOperationException(
                "the node hub that answered the read is the one that would keep listening, and it is not hosted");
        var ownNode = owner.GetWorkspace().GetNullableStream(new MeshNodeReference())
            ?? throw new InvalidOperationException("the owner has no stream for its own node, so nothing could post the fence");
        var fence = ownNode
            .Where(change => change.Value?.Name == $"v{Changes}")
            .Take(1)
            .Select(_ => (owner.Post(new GetDataResponse(null, 0),
                    o => o.ResponseFor(first).WithTarget(reader.Address))
                ?? throw new InvalidOperationException("the owner refused to post the fence")).Id)
            .Replay(1);
        using var fenceSubscription = fence.Connect();

        for (var i = 1; i <= Changes; i++)
        {
            var name = $"v{i}";
            await Mesh.GetMeshNodeStream(NodePath).Update(n => n with { Name = name })
                .Should().Emit($"change {i} must land, or there is nothing a live read could re-ship", cancellationToken: ct);
        }
        var fenceId = await fence
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the owner must have seen the last change, and posted the fence behind it", cancellationToken: ct);
        var dropped = await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => _capture.DroppedIds)
            .Should().Within(TestTimeouts.Convergence)
            .Match(ids => ids.Contains(fenceId),
                "the fence must reach the reader and be counted, or the reading below proves nothing", ct);

        dropped.Skip(before).Where(id => id != fenceId).Should().BeEmpty(
            "#5636: the read handler kept the owner's stream subscribed after answering, so each of the "
            + $"{Changes} changes shipped another GetDataResponse the reader had no subject for. One read, "
            + "one answer — the owner must stop listening once it has answered");
    }

    /// <summary>
    /// 🚨 THE CONTROL. A response the reader has no subject for — a raw post with no Observe — must be
    /// COUNTED, or the zero above is an instrument that cannot see a drop.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TheCapture_CountsAResponseTheReaderHasNoSubjectFor()
    {
        var ct = TestContext.Current.CancellationToken;
        await NodeFactory.CreateNode(new MeshNode(NodeId, TestPartition) { Name = "v0", NodeType = "Markdown" })
            .Should().Emit(cancellationToken: ct);

        var reader = GetClient();
        var before = _capture.Dropped;
        reader.Post(new GetDataRequest(new MeshNodeReference()), o => o.WithTarget(new Address(NodePath)));
        await reader.Observe(new GetDataRequest(new MeshNodeReference()), o => o.WithTarget(new Address(NodePath)))
            .Take(1).Timeout(TimeSpan.FromSeconds(20)).Await(ct);

        // 🚨 Wait for the drop, do not assume the barrier delivered it. The owner answers a
        // MeshNodeReference read from the read-validator pipeline's own Subscribe, off its turn, so
        // the two answers are not ordered: CI (run 36926964455, shard 3) saw the observed read
        // answered while the raw read's answer had not reached the reader yet — Dropped was 0.
        await Observable.Interval(TimeSpan.FromMilliseconds(50)).StartWith(0L)
            .Select(_ => _capture.Dropped - before)
            .Where(dropped => dropped >= 1)
            .Take(1)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the un-observed read's single answer must be counted as a drop", cancellationToken: ct);
        (_capture.Dropped - before).Should().Be(1, "one read, one answer — counted once");
    }

    /// <summary>Counts the requester-side "no subject" drops of <see cref="GetDataResponse"/>, mesh-wide.</summary>
    private sealed class DroppedResponseCapture : ILoggerProvider
    {
        private ImmutableList<string> _droppedIds = [];

        /// <summary>The delivery id of every dropped response, in the order the drops were logged.</summary>
        internal ImmutableList<string> DroppedIds => Volatile.Read(ref _droppedIds);

        internal int Dropped => DroppedIds.Count;

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void Dispose() { }

        private sealed class CapturingLogger(DroppedResponseCapture owner) : ILogger
        {
            private sealed class NullScope : IDisposable
            {
                internal static readonly NullScope Instance = new();
                public void Dispose() { }
            }

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (!formatter(state, exception).StartsWith(
                        "No subject found for response message GetDataResponse", StringComparison.Ordinal))
                    return;
                var id = (state as IEnumerable<KeyValuePair<string, object?>>)?
                    .FirstOrDefault(p => p.Key == "MessageId").Value?.ToString() ?? "(no id)";
                ImmutableInterlocked.Update(ref owner._droppedIds, ids => ids.Add(id));
            }
        }
    }
}
