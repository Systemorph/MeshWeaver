using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// MeshWeaver#9506: a signed <c>workflow_run</c> delivery of a green run that records no build was
/// answered <c>{"ok":true,"updated":0}</c>, and the trigger and branch refusals were logged at Debug —
/// an instance logging at Warning could not tell which guard said no. Every refusal now carries its
/// guard in <see cref="WebhookOutcome.Reason"/>, and the two shapes that are never routine — the
/// repository's own content CI, green on its default branch, refused; and a payload whose branch
/// cannot be read — log at Warning. The routine refusals (another workflow, another branch, a red run)
/// stay below Warning, which is asserted beside each positive arm so the Warning discriminates.
/// </summary>
public class AGreenContentCiThatRecordsNothingSaysWhyTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private const string Repo = "test/says-why";
    private const string ContentCi = ".github/workflows/ci.yml";
    private const string OtherWorkflow = ".github/workflows/auto-update-green-prs.yml";

    private readonly ConcurrentQueue<(string Category, LogLevel Level, string Message)> logs = new();

    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
        => base.ConfigureMesh(builder)
            .AddGitHubSyncTypes()
            .ConfigureServices(services =>
            {
                services.AddGitHubSyncServices();
                services.AddLogging(logging =>
                    logging.Services.AddSingleton<ILoggerProvider>(new QueueLoggerProvider(logs)));
                return services;
            });

    private GitHubWebhookProcessor Webhooks =>
        Mesh.ServiceProvider.GetRequiredService<GitHubWebhookProcessor>();

    [Fact(Timeout = 120_000)]
    public async Task ContentCiOnTheDefaultBranch_RefusedByTheTrigger_IsAWarning_AndTheAnswerNamesTheGuard()
    {
        var outcome = await Deliver(Payload(ContentCi, trigger: "dynamic", headBranch: "main", defaultBranch: "main"), TestContext.Current.CancellationToken);

        outcome.Updated.Should().Be(0);
        outcome.Reason.Should().StartWith("trigger:", "the answer must name the guard that refused (#9506)");
        outcome.Reason.Should().Contain("dynamic");
        WarningsFor(Repo).Should().ContainSingle(
            "the repository's own content CI, green on its default branch, recorded no build — an "
            + "instance logging at Warning must see why")
            .Which.Should().Contain("trigger guard");
    }

    [Fact(Timeout = 120_000)]
    public async Task AnotherWorkflowRefusedByTheTrigger_NamesTheGuard_ButIsNoWarning()
    {
        var outcome = await Deliver(Payload(OtherWorkflow, trigger: "dynamic", headBranch: "main", defaultBranch: "main"), TestContext.Current.CancellationToken);

        outcome.Reason.Should().StartWith("trigger:");
        Warnings().Should().BeEmpty("another workflow finishing green is routine — hundreds a day");
    }

    [Fact(Timeout = 120_000)]
    public async Task AFeatureBranchBuild_NamesTheBranchGuard_ButIsNoWarning()
    {
        var outcome = await Deliver(Payload(ContentCi, trigger: "push", headBranch: "feature/x", defaultBranch: "main"), TestContext.Current.CancellationToken);

        outcome.Updated.Should().Be(0);
        outcome.Reason.Should().StartWith("branch:").And.Contain("feature/x");
        Warnings().Should().BeEmpty("a green build of another branch is routine");
    }

    [Fact(Timeout = 120_000)]
    public async Task APayloadWithoutTheDefaultBranch_IsAWarning_AndTheAnswerNamesTheBranchGuard()
    {
        var outcome = await Deliver(Payload(ContentCi, trigger: "push", headBranch: "main", defaultBranch: null), TestContext.Current.CancellationToken);

        outcome.Updated.Should().Be(0);
        outcome.Reason.Should().StartWith("branch:").And.Contain("repository.default_branch is missing from the payload",
            "the answer names the missing field, never a branch mismatch against an empty name");
        WarningsFor(Repo).Should().ContainSingle(
            "a payload whose default branch cannot be read is the absence of evidence, never routine");
    }

    [Fact(Timeout = 120_000)]
    public async Task APayloadWithoutEitherBranch_NamesBothFields_InTheAnswerAndTheWarning()
    {
        // #9689: with BOTH fields absent the answer used to name only head_branch.
        var outcome = await Deliver(Payload(ContentCi, trigger: "push", headBranch: null, defaultBranch: null), TestContext.Current.CancellationToken);

        outcome.Updated.Should().Be(0);
        outcome.Reason.Should().StartWith("branch:")
            .And.Contain("head_branch and repository.default_branch are missing from the payload");
        WarningsFor(Repo).Should().ContainSingle()
            .Which.Should().Contain("head_branch and repository.default_branch are missing");
    }

    [Fact(Timeout = 120_000)]
    public async Task APayloadWithoutTheHeadBranch_NamesOnlyThatField()
    {
        var outcome = await Deliver(Payload(ContentCi, trigger: "push", headBranch: null, defaultBranch: "main"), TestContext.Current.CancellationToken);

        outcome.Reason.Should().StartWith("branch:").And.Contain("head_branch is missing from the payload")
            .And.NotContain("default_branch is missing");
    }

    [Fact(Timeout = 120_000)]
    public async Task ARedRun_NamesTheConclusion_ButIsNoWarning_AndProcessStillAnswersACount()
    {
        var payload = Payload(ContentCi, trigger: "push", headBranch: "main", defaultBranch: "main", conclusion: "failure");
        var outcome = await Deliver(payload, TestContext.Current.CancellationToken);

        outcome.Reason.Should().StartWith("conclusion:").And.Contain("failure");
        Warnings().Should().BeEmpty("a red run recording nothing is the gate working");
        (await Webhooks.Process("workflow_run", payload)
                .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken))
            .Should().Be(0, "Process keeps its count-only contract for existing callers");
    }

    private async Task<WebhookOutcome> Deliver(JsonElement payload, System.Threading.CancellationToken ct)
    {
        var accessService = Mesh.ServiceProvider.GetRequiredService<AccessService>();
        accessService.ClearHostIdentity();
        accessService.SetHostIdentity(null);
        accessService.SetContext(null);
        try
        {
            var outcome = await Webhooks.ProcessWithOutcome("workflow_run", payload)
                .Timeout(TestTimeouts.Convergence).Await(ct);
            Output.WriteLine($"updated={outcome.Updated} reason={outcome.Reason}");
            return outcome;
        }
        finally
        {
            accessService.SetHostIdentity(
                new AccessContext { ObjectId = TestUsers.Admin.ObjectId!, Name = TestUsers.Admin.Name });
        }
    }

    private static JsonElement Payload(
        string workflowPath, string trigger, string? headBranch, string? defaultBranch, string conclusion = "success")
    {
        var head = headBranch is null ? "" : $"\"head_branch\": \"{headBranch}\",";
        var repository = defaultBranch is null
            ? $$"""{ "full_name": "{{Repo}}" }"""
            : $$"""{ "full_name": "{{Repo}}", "default_branch": "{{defaultBranch}}" }""";
        return JsonDocument.Parse($$"""
        {
          "action": "completed",
          "repository": {{repository}},
          "workflow_run": {
            "conclusion": "{{conclusion}}", {{head}}
            "head_sha": "eeee5555eeee5555eeee5555eeee5555eeee5555",
            "id": 1, "run_number": 1, "name": "CI", "event": "{{trigger}}",
            "path": "{{workflowPath}}", "updated_at": "2026-12-06T10:47:00Z"
          }
        }
        """).RootElement;
    }

    private System.Collections.Generic.List<string> Warnings() => logs
        .Where(r => r.Level >= LogLevel.Warning
                    && r.Category.Contains(nameof(GitHubWebhookProcessor), StringComparison.Ordinal))
        .Select(r => r.Message)
        .ToList();

    private System.Collections.Generic.List<string> WarningsFor(string repo) => Warnings()
        .Where(line => line.Contains(repo, StringComparison.Ordinal))
        .ToList();

    private sealed class QueueLoggerProvider(
        ConcurrentQueue<(string Category, LogLevel Level, string Message)> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new QueueLogger(categoryName, sink);

        public void Dispose() { }

        private sealed class QueueLogger(
            string category,
            ConcurrentQueue<(string Category, LogLevel Level, string Message)> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => sink.Enqueue((category, logLevel, formatter(state, exception)));
        }
    }
}
