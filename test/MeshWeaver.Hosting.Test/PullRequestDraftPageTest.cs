using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.GitSync;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The pull-request DRAFT node's own page (<c>{space}/_PullRequest/{id}</c>) — what a person sees when they open
/// a drafted pull request from a link, a notification or the node's parent (#8928: the "Open pull request" button
/// was missing there; it existed only inside the GitHub Sync settings tab's editor until #8639 gave the node type
/// a default page).
///
/// <para>Read end to end, the way the portal reads it: the draft is CREATED through the mesh as the Space's Admin
/// (the path <see cref="PullRequestService.CreateDraft"/> takes), then its <c>Overview</c> area is opened through
/// the layout client as that Admin, and the frame is searched for the Submit button.</para>
/// </summary>
public abstract class PullRequestDraftPageTestBase(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    protected const string Person = "pr-draft-page-person";
    protected const string SpaceId = "PrDraftPageSpace";
    protected const string DraftId = "pr-initial-publish";

    protected static TimeSpan Budget => TestTimeouts.Convergence;

    protected static string DraftPath => PullRequestService.PullRequestPath(SpaceId, DraftId);

    protected static string SubmitText => LocalizationCatalog.Get("ui.submitPr", (string?)null);

    /// <summary>Registers the <c>PullRequest</c> node type — with or without its page.</summary>
    protected abstract void RegisterPullRequestNodeType(MeshBuilder builder);

    /// <inheritdoc />
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder)
    {
        var configured = ConfigureMeshBase(builder);
        RegisterPullRequestNodeType(configured);
        return configured
            .ConfigureServices(services => services.AddGitHubSyncServices())
            .AddMeshNodes(
                new MeshNode(Person)
                {
                    NodeType = UserNodeType.NodeType,
                    Name = "PR Draft Page Person",
                    State = MeshNodeState.Active,
                    Content = new User { FullName = "PR Draft Page Person", Email = $"{Person}@meshweaver.io" },
                },
                new MeshNode(SpaceId) { Name = "PR Draft Page Space", NodeType = "Space", Content = new Space() },
                AssignmentNodeFactory.UserRole(Person, "Admin", SpaceId));
    }

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration).AddLayoutClient();

    protected void SignIn()
        => TestUsers.DevLogin(Mesh, new AccessContext
            { ObjectId = Person, Name = "PR Draft Page Person", Email = $"{Person}@meshweaver.io" });

    /// <summary>Creates the draft node through the mesh, as the Space's Admin.</summary>
    protected async Task CreateDraft(CancellationToken ct)
    {
        SignIn();
        var content = new GitHubPullRequest
        {
            Title = "Add plugin (initial publish)",
            Body = "Drafted, never submitted.",
            HeadBranch = "plugin/meshweaver-ai-sharepoint",
            BaseBranch = "main",
        };
        var node = new MeshNode(DraftId, PullRequestService.PullRequestNamespace(SpaceId))
        {
            NodeType = PullRequestService.NodeType,
            Name = content.Title,
            State = MeshNodeState.Active,
            MainNode = SpaceId,
            Content = content,
        };
        await Mesh.ServiceProvider.GetRequiredService<IMeshService>()
            .CreateNode(node).Take(1).Timeout(Budget)
            .ObserveCompletion(ex => FileOutput.WriteLine($"draft create late fault: {ex}"), ct);
    }

    /// <summary>Opens the draft node's <c>Overview</c> area as the Space's Admin.</summary>
    protected ISynchronizationStream<JsonElement> OpenOverview()
    {
        SignIn();
        return GetClient().GetWorkspace()
            .GetRemoteStream<JsonElement, LayoutAreaReference>(new Address(DraftPath),
                new LayoutAreaReference(PullRequestLayoutAreas.OverviewArea));
    }

    protected static IEnumerable<(string Id, JsonElement Control)> Areas(JsonElement frame)
        => frame.ValueKind == JsonValueKind.Object
           && frame.TryGetProperty("areas", out var areas) && areas.ValueKind == JsonValueKind.Object
            ? areas.EnumerateObject()
                .Where(a => a.Value.ValueKind == JsonValueKind.Object)
                .Select(a => (JsonSerializer.Deserialize<string>(a.Name) ?? a.Name, a.Value))
            : [];

    protected static string? TypeOf(JsonElement control)
        => control.TryGetProperty("$type", out var t) ? t.GetString() : null;

    protected static string? Text(JsonElement control, string property = "data")
        => control.TryGetProperty(property, out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;

    protected static string? ButtonArea(JsonElement frame, string title)
        => Areas(frame).FirstOrDefault(a => TypeOf(a.Control) == nameof(ButtonControl) && Text(a.Control) == title).Id;
}

/// <summary>
/// The registration <c>main</c> has (<see cref="GitHubSyncConfiguration.AddGitHubSyncTypes"/>, which wires
/// <c>AddPullRequestViews()</c> onto the <c>PullRequest</c> node type): the draft's default page renders the
/// "Open pull request" Submit button and the live "Check status" button for the Space's Admin.
/// </summary>
public class PullRequestDraftPageTest(ITestOutputHelper output) : PullRequestDraftPageTestBase(output)
{
    protected override void RegisterPullRequestNodeType(MeshBuilder builder) => builder.AddGitHubSyncTypes();

    [Fact(Timeout = 120000)]
    public async Task DraftNode_DefaultPage_RendersTheSubmitButton()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateDraft(ct);

        var frame = await OpenOverview().Select(c => c.Value).Should().Within(Budget)
            .Match(f => ButtonArea(f, SubmitText) is not null,
                "the draft node's Overview page renders the Open pull request button for the Space's Admin", ct);

        ButtonArea(frame, LocalizationCatalog.Get("ui.checkStatusGitHub", (string?)null))
            .Should().NotBeNull("the page carries the live Check status button beside Submit");
    }
}

/// <summary>
/// The NEGATIVE CONTROL: the <c>PullRequest</c> node type registered exactly as it was before #8639 — the data
/// source only, no <c>AddPullRequestViews()</c>. Same draft, same Admin, same area as
/// <see cref="PullRequestDraftPageTest"/>; no Submit button renders, which is the defect #8928 reports.
/// </summary>
public class PullRequestDraftWithoutPageTest(ITestOutputHelper output) : PullRequestDraftPageTestBase(output)
{
    protected override void RegisterPullRequestNodeType(MeshBuilder builder)
    {
        builder.ConfigureHub(c => c.WithType<GitHubPullRequest>(nameof(GitHubPullRequest)));
        builder.ConfigureDefaultNodeHub(c => c.WithType<GitHubPullRequest>(nameof(GitHubPullRequest)));
        builder.AddMeshNodes(new MeshNode(PullRequestService.NodeType)
        {
            Name = "Pull Request",
            IsSatelliteType = true,
            ExcludeFromContext = new HashSet<string> { "search", "create", "content" },
            HubConfiguration = config => config
                .AddMeshDataSource(source => source.WithContentType<GitHubPullRequest>()),
        });
    }

    [Fact(Timeout = 120000)]
    public async Task DraftNode_WithoutThePageRegistration_RendersNoSubmitButton()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateDraft(ct);

        // The control proves ABSENCE, so it must first prove the stream ANSWERED: a stream fault fails the test,
        // and so does a stream that never delivers a frame with a rendered area inside the budget — neither may
        // satisfy "no Submit button" vacuously.
        var firstRenderedFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawSubmit = new ConcurrentQueue<bool>();
        var faults = new ConcurrentQueue<Exception>();
        using var subscription = OpenOverview().Select(c => c.Value)
            .Subscribe(
                f =>
                {
                    sawSubmit.Enqueue(ButtonArea(f, SubmitText) is not null);
                    if (Areas(f).Any())
                        firstRenderedFrame.TrySetResult();
                },
                ex =>
                {
                    faults.Enqueue(ex);
                    firstRenderedFrame.TrySetException(ex);
                });

        await firstRenderedFrame.Task.WaitAsync(Budget, ct);
        // Settle: a Submit button that arrives in a later frame would show up here.
        await Task.Delay(TimeSpan.FromSeconds(5), ct);

        faults.Should().BeEmpty("an erroring stream cannot satisfy a negative control");
        sawSubmit.Should().NotContain(true,
            "a PullRequest node type registered without AddPullRequestViews() has no page, so no Submit button");
    }
}
