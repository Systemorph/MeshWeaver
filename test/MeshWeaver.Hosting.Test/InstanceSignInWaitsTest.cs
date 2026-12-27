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

        public ConcurrentQueue<DateTimeOffset> Sent { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Enqueue(DateTimeOffset.UtcNow);
            return Task.FromResult(answer(Interlocked.Increment(ref count)));
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
