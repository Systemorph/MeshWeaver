using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 <b>The boot re-assert leaves a plugin partition its gating reconcile already owns ALONE</b>
/// (<c>Doc/Architecture/PartitionAccessOwnership</c>).
///
/// <para>Measured on the company instance on 2026-12-10: every pod boot re-ran
/// <see cref="PackageInstaller.ReassertDeclaredAccess"/> (the repair pass) over every installed plugin.
/// For a package declaring <c>publicSegments</c> it re-created, create-only, the child
/// <c>Public</c> denies that the Store's gating reconcile had deliberately removed because the
/// instance's plan licenses every signed-in member; for a pre-installed plan-gated package it re-opened
/// the gate's policy with <c>publicRead: true</c>. The reconcile undid both a second later and reported
/// "the gating shape is NOT STAYING" — 136 times in 24 h — and between the two writes licensed members
/// were refused the content.</para>
///
/// <para>The fixture is the shape the reconcile leaves (a plugin ROOT carrying <c>PluginContent</c>, its
/// <c>_Policy</c>, the root grants, the child denies it chose) and the cases call the installer the way
/// the boot passes do. The control case (no <c>_Policy</c> yet — the reconcile has not reached the
/// partition) proves the installer still writes its declared shape there, so the owned-case assertions
/// are about ownership and not about an installer that writes nothing at all.</para>
/// </summary>
public class TheBootReassertLeavesAGatedPluginToItsGateTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    protected override MeshBuilder ConfigureMesh(MeshBuilder builder) => base.ConfigureMesh(builder).AddPluginCatalog();

    private IStorageAdapter Storage => Mesh.ServiceProvider.GetRequiredService<IStorageAdapter>();
    private AccessService Access => Mesh.ServiceProvider.GetRequiredService<AccessService>();

    private static string PublicDeny(string scope) => $"{scope}/_Access/{WellKnownUsers.Public}_Access";
    private static string AnonymousDeny(string scope) => $"{scope}/_Access/{WellKnownUsers.Anonymous}_Access";

    /// <summary>A plugin root as the Store stores it — the content is the Store's in-mesh
    /// <c>PluginContent</c>, which core knows only by its discriminator.</summary>
    private static MeshNode PluginRoot(string id, bool preInstalled) => new(id)
    {
        NodeType = "Store/Plugin",
        Name = id,
        State = MeshNodeState.Active,
        Content = JsonSerializer.SerializeToElement(preInstalled
            ? new { _type = "PluginContent", publicSegments = new[] { "Guide" }, preInstalled = true }
            : (object)new { _type = "PluginContent", publicSegments = new[] { "Guide" } })
            .Rewrite(),
    };

    private async Task Seed(CancellationToken ct, params MeshNode[] nodes)
    {
        foreach (var node in nodes)
            await Storage.Write(node, Mesh.JsonSerializerOptions).Timeout(TestTimeouts.Convergence).Await(ct);
    }

    private Task<MeshNode?> Read(string path, CancellationToken ct) =>
        Storage.Read(path, Mesh.JsonSerializerOptions).Take(1).DefaultIfEmpty(null)
            .Timeout(TestTimeouts.Convergence).Await(ct);

    private Task Reassert(PackageManifest manifest, string partition, CancellationToken ct) =>
        Access.RunAsSystem(() => PackageInstaller.ReassertDeclaredAccess(
                Mesh, manifest, partition, NullLogger.Instance))
            .Timeout(TestTimeouts.Convergence).Await(ct);

    private Task Ensure(PackageManifest manifest, string partition, CancellationToken ct) =>
        Access.RunAsSystem(() => PackageInstaller.EnsureDeclaredAccess(
                Mesh, manifest, partition, NullLogger.Instance))
            .Timeout(TestTimeouts.Convergence).Await(ct);

    private static PackageManifest Manifest(string id, bool preInstalled) => new()
    {
        Id = id,
        Name = id,
        Source = "Plugins",
        Version = "1.0.0",
        TargetPartition = id,
        PreInstalled = preInstalled,
        PublicSegments = ImmutableList.Create("Guide"),
    };

    /// <summary>
    /// A free package with public segments, on an instance whose plan opens it to every signed-in
    /// member: the reconcile removed the child <c>Public</c> deny and kept the <c>Anonymous</c> one.
    /// Neither boot pass (the repair pass's re-assert, the default install's ensure) may put the
    /// <c>Public</c> deny back. Measured before the fix: both re-created it.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task APlanOpenedChild_KeepsItsPublicDenyRemoved()
    {
        var ct = TestContext.Current.CancellationToken;
        const string pkg = "PlanOpenPkg";
        await Seed(ct,
            PluginRoot(pkg, preInstalled: false),
            AssignmentNodeFactory.Policy(pkg, new PartitionAccessPolicy { RedirectOnDenied = $"{pkg}/Subscribe" }),
            AssignmentNodeFactory.UserRole(WellKnownUsers.Public, "Viewer", pkg),
            AssignmentNodeFactory.UserRole(WellKnownUsers.Anonymous, "Viewer", pkg),
            new MeshNode("Work", pkg) { NodeType = "Markdown", Name = "Work" },
            new MeshNode("Guide", pkg) { NodeType = "Markdown", Name = "Guide" },
            AssignmentNodeFactory.UserRole(WellKnownUsers.Anonymous, "Viewer", $"{pkg}/Work", denied: true));

        await Reassert(Manifest(pkg, preInstalled: false), pkg, ct);
        (await Read(PublicDeny($"{pkg}/Work"), ct)).Should().BeNull(
            "the boot repair pass re-asserted the declared scoped shape over a partition the gating "
            + "reconcile owns, and re-created the Public deny the instance's plan had removed");

        await Ensure(Manifest(pkg, preInstalled: false), pkg, ct);
        (await Read(PublicDeny($"{pkg}/Work"), ct)).Should().BeNull(
            "the default-install pass re-asserts too, on every boot, and must leave it the same way");
        (await Read(AnonymousDeny($"{pkg}/Work"), ct)).Should().NotBeNull(
            "the reconcile's own deny stays — nothing here deletes anything");
    }

    /// <summary>
    /// A pre-installed, plan-gated package: the reconcile keeps it gated (policy without publicRead,
    /// child denies). The re-assert's legacy heal must not re-open it — measured before the fix, it
    /// retired the child denies and wrote <c>publicRead: true</c> over the gate's redirect, which is
    /// exactly <c>DataModelling/_Policy</c>'s alternation on the company instance.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task APlanGatedPreInstalledPlugin_IsNotReopenedByTheLegacyHeal()
    {
        var ct = TestContext.Current.CancellationToken;
        const string pkg = "PlanGatedPkg";
        await Seed(ct,
            PluginRoot(pkg, preInstalled: true),
            AssignmentNodeFactory.Policy(pkg, new PartitionAccessPolicy { RedirectOnDenied = $"{pkg}/Subscribe" }),
            AssignmentNodeFactory.UserRole(WellKnownUsers.Public, "Viewer", pkg),
            AssignmentNodeFactory.UserRole(WellKnownUsers.Anonymous, "Viewer", pkg),
            new MeshNode("Work", pkg) { NodeType = "Markdown", Name = "Work" },
            AssignmentNodeFactory.UserRole(WellKnownUsers.Public, "Viewer", $"{pkg}/Work", denied: true),
            AssignmentNodeFactory.UserRole(WellKnownUsers.Anonymous, "Viewer", $"{pkg}/Work", denied: true));

        await Reassert(Manifest(pkg, preInstalled: true), pkg, ct);

        var policy = (await Read($"{pkg}/_Policy", ct))?.ContentAs<PartitionAccessPolicy>(Mesh.JsonSerializerOptions);
        (policy is { PublicRead: false }).Should().BeTrue(
            "the gate's policy withholds public read on purpose; the installer must not heal it open");
        (await Read(PublicDeny($"{pkg}/Work"), ct)).Should().NotBeNull(
            "the gate's child denies are not legacy damage to retire");
        (await Read(AnonymousDeny($"{pkg}/Work"), ct)).Should().NotBeNull();
    }

    /// <summary>
    /// CONTROL: the same plugin root with NO <c>_Policy</c> — the reconcile has not reached it yet. The
    /// installer still writes its declared shape (the child deny pair and the root grants), so a fresh
    /// install is born safe and the two cases above are about ownership, not a mute installer.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task APluginTheGateHasNotReached_StillGetsTheDeclaredShape()
    {
        var ct = TestContext.Current.CancellationToken;
        const string pkg = "FreshPkg";
        await Seed(ct,
            PluginRoot(pkg, preInstalled: false),
            new MeshNode("Work", pkg) { NodeType = "Markdown", Name = "Work" },
            new MeshNode("Guide", pkg) { NodeType = "Markdown", Name = "Guide" });

        await Reassert(Manifest(pkg, preInstalled: false), pkg, ct);

        (await Read(PublicDeny($"{pkg}/Work"), ct)).Should().NotBeNull(
            "with no gating policy yet nobody owns the shape, and the declaration is written");
        (await Read(AnonymousDeny($"{pkg}/Work"), ct)).Should().NotBeNull();
        (await Read(PublicDeny($"{pkg}/Guide"), ct)).Should().BeNull("Guide is a declared public segment");
    }

    /// <summary>
    /// A plugin root whose policy is still the INSTALLER's (<c>publicRead: true</c>) is not the gate's —
    /// the gate strips that grant on its first pass, so its presence says the gate has not run here (it
    /// is off, or has not reached the partition). The installer keeps writing the declared shape there,
    /// so an instance without a running gate is never left without a writer.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task TheInstallersOwnPolicy_IsNotEvidenceOfTheGate()
    {
        var ct = TestContext.Current.CancellationToken;
        const string pkg = "UngatedPkg";
        await Seed(ct,
            PluginRoot(pkg, preInstalled: false),
            AssignmentNodeFactory.Policy(pkg, new PartitionAccessPolicy { PublicRead = true }),
            new MeshNode("Work", pkg) { NodeType = "Markdown", Name = "Work" },
            new MeshNode("Guide", pkg) { NodeType = "Markdown", Name = "Guide" });

        await Reassert(Manifest(pkg, preInstalled: false), pkg, ct);

        (await Read(PublicDeny($"{pkg}/Work"), ct)).Should().NotBeNull(
            "a publicRead:true policy is the installer's, so the declared scoped shape is still written");
    }

    /// <summary>
    /// No root at all (a partition whose content has not landed): the ownership probe answers "not a
    /// plugin root" rather than faulting, and the declared shape is written as before.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task APartitionWithoutARoot_StillGetsTheDeclaredShape()
    {
        var ct = TestContext.Current.CancellationToken;
        const string pkg = "RootlessPkg";
        await Seed(ct, new MeshNode("Work", pkg) { NodeType = "Markdown", Name = "Work" });

        (await Access.RunAsSystem(() => PackageInstaller.GatingReconcileOwns(Mesh, pkg))
                .Timeout(TestTimeouts.Convergence).Await(ct))
            .Should().BeFalse("an absent root is not a plugin root");
        await Reassert(Manifest(pkg, preInstalled: false), pkg, ct);
        (await Read(PublicDeny($"{pkg}/Work"), ct)).Should().NotBeNull();
    }
}

file static class JsonDiscriminator
{
    /// <summary>Renames the anonymous type's <c>_type</c> member to the <c>$type</c> discriminator,
    /// keeping it first. An element without <c>_type</c> is returned unchanged.</summary>
    public static JsonElement Rewrite(this JsonElement element)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(element.GetRawText()) is not System.Text.Json.Nodes.JsonObject node
            || node["_type"] is not System.Text.Json.Nodes.JsonValue typeValue
            || !typeValue.TryGetValue<string>(out var type))
            return element;
        node.Remove("_type");
        var rebuilt = new System.Text.Json.Nodes.JsonObject { ["$type"] = type };
        foreach (var (key, value) in node.ToList())
        {
            node.Remove(key);
            rebuilt[key] = value;
        }
        return JsonSerializer.SerializeToElement(rebuilt);
    }
}
