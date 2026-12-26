using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// An instance's report is ONE delivery, however often the HTTP pipeline re-sends it (MeshWeaver#10177). The
/// control instance stored a report and answered after the sender's attempt had timed out; the re-send was a
/// new inbox node, so the sender logged a failure for a report that had landed and every retry added a write
/// to a stage that was already saturated. The real reporter, the real inbox; only the wire is a fake handler,
/// which hands every request to <see cref="WebhookInbox.Deliver"/> and loses the first answer.
/// </summary>
public class ARetriedDeploymentReportIsOneDeliveryTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string Target = "Hosting/Modules";
    private const string Secret = "unit-report-secret";
    private readonly Wire wire = new();

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddPluginCatalog()
            .AddWebhookInbox()
            .ConfigureServices(services => services
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [DeploymentReportService.DeploymentKey] = "unit-dep",
                    [DeploymentReportService.ReportToKey] = "https://control.example.test",
                    [DeploymentReportService.SecretKey] = Secret,
                }).Build())
                .AddSingleton(new PluginCatalogOptions { InstallPreInstalledPackages = false })
                .AddSingleton<IHttpClientFactory>(new Factory(wire)));

    [Fact(Timeout = 120_000)]
    public async Task AnAnswerLostAfterTheStore_IsMetByTheRetry_AndStoredOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await AsSystem(() => MeshService.CreateOrUpdateNode(new MeshNode("Modules", "Hosting") { Name = "Modules", NodeType = "Markdown" }), ct);
        wire.Inbox = (headers, body) => WebhookInbox.Deliver(
            Mesh, [new WebhookInbox.WebhookTarget(Target, DeploymentReportService.SecretKey)], Target, "application/json", headers, body);

        var outcome = await Reporter.Report()
            .Should().Within(TestTimeouts.Convergence).Emit("the report is delivered", ct);

        outcome.Delivery.Should().Be(DeploymentReportDelivery.Sent);
        wire.Answers.Should().NotBeEmpty();
        // The boot report may run beside the explicit one, so the claim is per request: two answers, one node.
        foreach (var report in wire.Answers.GroupBy(a => a.Request))
        {
            report.Should().HaveCount(2, "the premise: the first answer was lost and the request sent again");
            report.Should().OnlyContain(a => a.Result.Status == WebhookInbox.DeliveryStatus.Accepted);
            report.Select(a => a.Result.NodePath).Distinct().Should().ContainSingle("a re-sent report is the same delivery");
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task TwoReports_AreTwoDeliveries()
    {
        var ct = TestContext.Current.CancellationToken;
        await AsSystem(() => MeshService.CreateOrUpdateNode(new MeshNode("Modules", "Hosting") { Name = "Modules", NodeType = "Markdown" }), ct);
        wire.Inbox = (headers, body) => WebhookInbox.Deliver(
            Mesh, [new WebhookInbox.WebhookTarget(Target, DeploymentReportService.SecretKey)], Target, "application/json", headers, body);

        await Reporter.Report().Should().Within(TestTimeouts.Convergence).Emit("the first report is delivered", ct);
        await Reporter.Report().Should().Within(TestTimeouts.Convergence).Emit("the second report is delivered", ct);

        wire.Answers.Select(a => a.Result.NodePath).Distinct().Count()
            .Should().BeGreaterThanOrEqualTo(2, "an id shared by two reports would drop the newer one as already stored");
    }

    private DeploymentReportService Reporter => Mesh.ServiceProvider.GetRequiredService<DeploymentReportService>();
    private IMeshService MeshService => Mesh.ServiceProvider.GetRequiredService<IMeshService>();

    private Task AsSystem(Func<IObservable<MeshNode>> write, CancellationToken ct) =>
        Mesh.ServiceProvider.GetRequiredService<AccessService>().RunAsSystem(write).FirstAsync().Await(ct);

    /// <summary>The control instance and the pipeline in front of it: every request reaches the inbox, the first
    /// answer of each request is lost, and the SAME request is then sent again — what a retry does.</summary>
    private sealed class Wire : HttpMessageHandler
    {
        private ImmutableList<(HttpRequestMessage Request, WebhookInbox.DeliveryResult Result)> answers = [];

        public Func<IReadOnlyList<KeyValuePair<string, string>>, string, IObservable<WebhookInbox.DeliveryResult>>? Inbox { get; set; }

        public ImmutableList<(HttpRequestMessage Request, WebhookInbox.DeliveryResult Result)> Answers => Volatile.Read(ref answers);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Inbox is not { } inbox || request.Content is not { } content)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            await Attempt();
            return new HttpResponseMessage(await Attempt() == WebhookInbox.DeliveryStatus.Accepted
                ? HttpStatusCode.OK
                : HttpStatusCode.ServiceUnavailable);

            async Task<WebhookInbox.DeliveryStatus> Attempt()
            {
                var body = await content.ReadAsStringAsync(cancellationToken);
                var headers = request.Headers.Select(h => new KeyValuePair<string, string>(h.Key, string.Join(",", h.Value))).ToList();
                var result = await inbox(headers, body).FirstAsync().Await(cancellationToken);
                ImmutableInterlocked.Update(ref answers, all => all.Add((request, result)));
                return result.Status;
            }
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
