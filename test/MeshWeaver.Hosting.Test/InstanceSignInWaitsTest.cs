using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reactive.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The other instance limits how often a registration may exchange its key and answers 429 with
/// <c>Retry-After</c> (Doc/Architecture/InstanceIdentity). The client waits that long and asks again; it
/// never reports the pause as a refused key.
/// </summary>
public class InstanceSignInWaitsTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Home = "https://home.example.test";

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .ConfigureServices(services => services.AddSingleton(new PluginCatalogOptions
            {
                InstallPreInstalledPackages = false,
                Registries = [new PluginRegistryReference { Name = "home", Url = Home, Token = "mwi_configured" }],
            }));

    private InstanceSignIn SignIn(Target target, TimeProvider? clock = null) => new(Mesh, new RegistryTokenResolver(
        Mesh, Mesh.ServiceProvider.GetRequiredService<ILogger<RegistryTokenResolver>>()))
    {
        Http = new HttpClient(target),
        Clock = clock ?? TimeProvider.System,
    };

    /// <summary>The wait is real, the second request is sent only after it, and the caller sees only the token.</summary>
    [Fact(Timeout = 60_000)]
    public async Task APauseIsWaitedOut_ThenTheTokenArrives()
    {
        var target = new Target(n => n == 1 ? Pause(new RetryConditionHeaderValue(TimeSpan.FromSeconds(2))) : Issued());

        var token = await SignIn(target).Token(Home)
            .Should().Within(TestTimeouts.Convergence)
            .Emit("the pause is waited out", TestContext.Current.CancellationToken);

        token.Should().Be("mw_token");
        target.Sent.Should().HaveCount(2);
        var gap = target.Sent.Last() - target.Sent.First();
        gap.Should().BeGreaterThan(TimeSpan.FromSeconds(1.9), "the target asked for two seconds");
    }

    /// <summary>Many callers that start together, and are paused together, cost one request each time: the
    /// end of a pause is not a new burst at the target that asked for it.</summary>
    [Fact(Timeout = 60_000)]
    public async Task CallersThatWaitTogether_ShareOneExchange()
    {
        var target = new Target(n => n == 1 ? Pause(new RetryConditionHeaderValue(TimeSpan.FromSeconds(1))) : Issued())
        {
            Latency = TimeSpan.FromMilliseconds(200),
        };
        var signIn = SignIn(target);

        var answers = await Enumerable.Range(0, 20).Select(_ => signIn.Token(Home)).Merge().ToList()
            .Should().Within(TestTimeouts.Convergence)
            .Emit("every caller is served", TestContext.Current.CancellationToken);

        answers.Should().HaveCount(20).And.OnlyContain(token => token == "mw_token");
        target.Sent.Should().HaveCount(2, "one request is told to wait, one gets the token for all");
    }

    /// <summary>The target counts per registration, so callers that want DIFFERENT tokens take turns too: when
    /// the first one after a pause is told to wait again, the others have not asked.</summary>
    [Fact(Timeout = 60_000)]
    public async Task CallersWithDifferentScopes_TakeTurns()
    {
        var target = new Target(n => n <= 2 ? Pause(new RetryConditionHeaderValue(TimeSpan.FromSeconds(1))) : Issued())
        {
            Latency = TimeSpan.FromMilliseconds(200),
        };
        var signIn = SignIn(target);

        var answers = await new[] { "relay", "read", "write" }
            .Select(scope => signIn.Token(Home, [scope])).Merge().ToList()
            .Should().Within(TestTimeouts.Convergence)
            .Emit("every caller is served", TestContext.Current.CancellationToken);

        answers.Should().HaveCount(3);
        target.MostAtOnce.Should().Be(1, "one exchange per registration at a time");
        target.Sent.Should().HaveCount(5, "two requests are told to wait, then each token costs one");
    }

    /// <summary>A refusal belongs to the token it was asked for: a caller that only waited for its turn asks
    /// for its own.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ARefusalOfOneToken_DoesNotReachTheNextCaller()
    {
        var target = new Target(n => n == 1 ? new HttpResponseMessage(HttpStatusCode.Forbidden) : Issued())
        {
            Latency = TimeSpan.FromMilliseconds(200),
        };
        var signIn = SignIn(target);

        var answers = await new[] { "relay", "read" }
            .Select(scope => signIn.Token(Home, [scope])
                .Catch((InvalidOperationException _) => Observable.Return("refused")))
            .Merge().ToList()
            .Should().Within(TestTimeouts.Convergence)
            .Emit("both callers are answered", TestContext.Current.CancellationToken);

        answers.OrderBy(a => a, StringComparer.Ordinal).Should().Equal("mw_token", "refused");
        target.MostAtOnce.Should().Be(1);
    }

    /// <summary>A pause longer than a call may wait fails as a connection problem that names the wait, and no
    /// caller of that registration sends anything until it is over, whatever scopes it asks for.</summary>
    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALongPause_IsNotARefusal_AndHoldsForEveryCaller(bool asDate)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock();
        var target = new Target(n => n == 1
            ? Pause(asDate
                ? new RetryConditionHeaderValue(clock.Now.AddMinutes(10))
                : new RetryConditionHeaderValue(TimeSpan.FromMinutes(10)))
            : Issued());
        var signIn = SignIn(target, clock);

        foreach (var scopes in new[] { null, new[] { "relay" } })
        {
            var failure = await signIn.Token(Home, scopes)
                .Select(_ => (Exception?)null)
                .Catch((Exception ex) => Observable.Return<Exception?>(ex))
                .Should().Within(TestTimeouts.Convergence).Emit("the call answers", ct);
            var paused = failure.Should().BeOfType<HttpRequestException>().Which;
            paused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            paused.Message.Should().Contain("600 s").And.Contain("was not refused").And.NotContain("mwi_");
        }
        target.Sent.Should().ContainSingle("nothing is sent during the pause");

        clock.Now += TimeSpan.FromMinutes(11);
        (await signIn.Token(Home).Should().Within(TestTimeouts.Convergence).Emit("the pause is over", ct))
            .Should().Be("mw_token");
        target.Sent.Should().HaveCount(2);
    }

    private static HttpResponseMessage Pause(RetryConditionHeaderValue retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = retryAfter;
        return response;
    }

    private static HttpResponseMessage Issued() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            """{"accessToken":"mw_token","tokenType":"Bearer","expiresIn":3600,"identity":"svc-machine"}""",
            Encoding.UTF8, "application/json"),
    };

    private sealed class Target(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private int count;
        private int open;
        private int mostAtOnce;

        /// <summary>The most requests that were unanswered at the same moment.</summary>
        public int MostAtOnce => Volatile.Read(ref mostAtOnce);

        public ConcurrentQueue<DateTimeOffset> Sent { get; } = new();

        /// <summary>How long an answer takes; long enough for other callers to arrive meanwhile.</summary>
        public TimeSpan Latency { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Enqueue(DateTimeOffset.UtcNow);
            var response = answer(Interlocked.Increment(ref count));
            var now = Interlocked.Increment(ref open);
            for (var seen = MostAtOnce; now > seen; seen = MostAtOnce)
                Interlocked.CompareExchange(ref mostAtOnce, now, seen);
            await Task.Delay(Latency, cancellationToken);
            Interlocked.Decrement(ref open);
            return response;
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
