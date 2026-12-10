using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using MeshWeaver.Data;
using MeshWeaver.Fixture;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Layout.DataBinding;
using MeshWeaver.Markdown;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// 🚨 <b>WHAT MAY BE CREATED UNDER A NODE IS <see cref="ICreatableTypesProvider"/>'S ANSWER, AND
/// THE CREATE FORM ASKS IT</b> (issue #4040).
///
/// <para><b>The defect.</b> <c>CreateLayoutArea</c> built the type picker from two query literals
/// of its own — <c>namespace: nodeType:NodeType context:create</c> and the
/// <c>scope:selfAndAncestors</c> leg — so a type was offered iff it sat at the root namespace or in
/// the target's own ancestor chain. <see cref="ICreatableTypesProvider.GetCreatableTypes"/> was
/// registered as a singleton and called by NOTHING, which made
/// <see cref="NodeTypeDefinition.CreatableTypes"/>, <see cref="NodeTypeDefinition.IncludeGlobalTypes"/>
/// and <c>MeshConfiguration.GlobalCreatableTypes</c> documented, populated and never read. Measured
/// on memex.systemorph.com on 2026-09-11: <c>Crm/Offer</c> declares
/// <c>"creatableTypes": ["Crm/Question"]</c>, <c>Fabrikam/Commercials</c> is a
/// <c>Crm/Offer</c>, and its Create area offered ~90 types, none of them <c>Crm/*</c>
/// (the CRM's change shipped green through every gate on that basis).</para>
///
/// <para><b>The shape reconstructed here</b> is exactly that one: the declaring type and the
/// declared type live in partition <c>Ct…</c>, the INSTANCE lives in partition <c>Ho…</c>, so the
/// declared type is outside the instance's ancestor chain and no namespace-scoped query can reach
/// it. <see cref="TheOldQueryLiteralsCannotReachADeclaredType"/> is the negative control that keeps
/// this honest — it runs the two literals the form used to run and asserts they return nothing of
/// the sort.</para>
///
/// <para>🚨 <b>And the opposite risk, which is the one that would ship silently.</b> Pointing the
/// form at a NARROWER source would shrink every Create menu in the fleet with no error and no empty
/// state — the same invisible failure, aimed the other way.
/// <see cref="AParentDeclaringNothingLosesNothing"/> pins that: for a parent type that declares no
/// <c>CreatableTypes</c>, the offered set must still CONTAIN everything the two literals returned
/// AND every static registration the form used to hand the picker as fixed items. A parent that
/// DOES declare restricts; a parent that declares nothing does not.</para>
/// </summary>
public class CreateMenuHonoursTheParentTypeTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureClient(MessageHubConfiguration configuration)
        => base.ConfigureClient(configuration)
            .AddLayoutClient()
            .WithTypes(typeof(MeshNodePickerControl), typeof(MeshNode));

    /// <summary>
    /// The two query literals <c>CreateLayoutArea</c> ran before this change, verbatim. They are
    /// the BASELINE the new source may never fall below, and the negative control that the
    /// cross-partition declaration was genuinely unreachable through them.
    /// </summary>
    private static string[] RetiredQueryLiterals(string parentPath) =>
    [
        "namespace: nodeType:NodeType context:create",
        $"namespace:{parentPath} nodeType:NodeType scope:selfAndAncestors context:create",
    ];

    /// <summary>
    /// 🚨 THE NO-SHRINK PIN. A parent type declaring no <c>CreatableTypes</c> restricts nothing, so
    /// the provider-fed menu must be a SUPERSET of what the retired literals returned and of the
    /// static items the form used to pass as <c>WithItems</c>.
    ///
    /// <para>Asserted non-vacuously: the baseline itself must be non-empty and must contain the
    /// RUNTIME NodeType sitting in the instance's own partition, so "both sets are empty" cannot
    /// pass. Measured here: baseline 4 + 42 static items, all present in the provider's 45.</para>
    /// </summary>
    [Fact(Timeout = 240000)] // literal: an attribute argument must be a constant (TestTimeouts.TestMilliseconds is not).
    public async Task AParentDeclaringNothingLosesNothing()
    {
        var (types, host, _) = await Fixture(TestContext.Current.CancellationToken);
        var parentPath = $"{host}/Thing";

        var baseline = await LiteralQueryResults(parentPath);
        Output.WriteLine($"retired literals returned {baseline.Count}: {string.Join(", ", baseline.OrderBy(x => x))}");
        baseline.Should().NotBeEmpty("a baseline of nothing cannot detect a shrink");
        baseline.Should().Contain($"{host}/Local",
            "the runtime NodeType in the instance's own partition is what the ancestor-scoped leg is FOR — "
            + "without it in the baseline this comparison is not measuring the query legs at all");

        // The static registrations, under the SAME create-context rule every query backend applies
        // — the type-level map plus the node's own opt-out. The retired form applied only the
        // second half to its fixed Items, so it also offered 25 INSTANCES whose type had opted out
        // (every `*/_Access/Public_Access`, the `Admin/Partition/*` records, the `*/_Policy`
        // nodes, the `Templates/Import/*` code templates). Not one of them is a type declaration,
        // and dropping them is the menu and its own query legs finally agreeing; the named
        // assertion below is what makes sure no TYPE went with them.
        //
        // 🚨 …and minus the static INSTANCES that never opted out because their type is creatable
        // (`Role/Editor`, `Admin/UiContribution/About`): offering one is how a person created a
        // node typed as a Role and stranded it on the activation error overlay (#8814). They are
        // listed so a dropped TYPE could not hide among them.
        var config = Mesh.ServiceProvider.GetRequiredService<MeshConfiguration>();
        var createVisible = Mesh.ServiceProvider.EnumerateStaticNodes()
            .Where(n => !config.IsExcludedFromContext(n.NodeType, MeshContexts.Create)
                        && !n.IsExcludedFromContext(MeshContexts.Create))
            .ToArray();
        var staticInstances = createVisible
            .Where(n => NodeTypeDeclarationProbe.IsStaticInstance(n, Mesh.JsonSerializerOptions))
            .Select(n => n.Path)
            .ToArray();
        Output.WriteLine($"static instances not offered: {string.Join(", ", staticInstances.Order())}");
        var staticItems = createVisible
            .Select(n => n.Path)
            .Except(staticInstances, StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        staticItems.Should().NotBeEmpty("the form passed these as the picker's fixed Items");

        var offered = await Offered(parentPath);
        Output.WriteLine($"provider offered {offered.Count}: {string.Join(", ", offered.OrderBy(x => x))}");

        baseline.Except(offered).OrderBy(x => x).Should().BeEmpty(
            "a parent type that declares no CreatableTypes restricts NOTHING — a type the retired "
            + "query literals offered and the provider does not is a Create menu entry that "
            + "silently disappeared, which is #4040 pointed the other way");
        staticItems.Except(offered).OrderBy(x => x).Should().BeEmpty(
            "the static registrations the form handed the picker as fixed Items are the bulk of the "
            + "menu");

        // 🚨 NAMED, so the assertion above cannot pass by moving with the implementation. These
        // are platform TYPE REGISTRATIONS and every one of them carries NO NodeType stamp at all —
        // `AddMeshNodes(new MeshNode("Group") { HubConfiguration = … })` — which is why filtering
        // the static bucket on `NodeType == "NodeType"` kept 7 of 42 and silently dropped them.
        string[] platformTypes =
            ["Markdown", "Group", "Role", "Redirect", "UiContribution", "HomeTab", "License", "WhatsNew"];
        platformTypes.Except(offered).OrderBy(x => x).Should().BeEmpty(
            "these are types a person creates from this menu, and none of them is discoverable by "
            + "any query — they reach it only through the static bucket");
        offered.Should().Contain($"{types}/Widget/Part",
            "the second discovery leg — the child NodeTypes the PARENT'S TYPE defines, so a "
            + "{0}/Widget instance offers {0}/Widget/Part. The retired literals could not reach it "
            + "either: it is in the type's partition, not the instance's ancestor chain", types);
    }

    /// <summary>
    /// 🚨 THE NEGATIVE CONTROL. The retired literals cannot reach a type declared outside the
    /// instance's ancestor chain — which is precisely why the CRM's declaration was inert. If
    /// the literals ever DID reach it, the acceptance test below would be passing for a reason that
    /// has nothing to do with the declaration, and would keep passing after a revert.
    /// </summary>
    [Fact(Timeout = 240000)] // literal: an attribute argument must be a constant.
    public async Task TheOldQueryLiteralsCannotReachADeclaredType()
    {
        var (types, host, _) = await Fixture(TestContext.Current.CancellationToken);

        var baseline = await LiteralQueryResults($"{host}/Deal");
        Output.WriteLine($"retired literals for {host}/Deal returned {baseline.Count}: "
            + string.Join(", ", baseline.OrderBy(x => x)));

        baseline.Should().NotBeEmpty("a control that measured nothing controls nothing");
        baseline.Should().NotContain($"{types}/Question",
            "the declared type lives in ANOTHER partition, so no namespace-scoped query from the "
            + "instance reaches it — this is the CRM measurement, reconstructed");
    }

    /// <summary>
    /// 🚨 THE ACCEPTANCE CRITERION, asserted on the RENDERED Create area rather than on the
    /// provider: the type picker a person is actually shown offers <c>{types}/Question</c> because
    /// the parent's NodeType declares it — and the same form rendered on a sibling instance whose
    /// type declares nothing does NOT, so the declaration is demonstrably what put it there.
    ///
    /// <para>The picker also carries NO <see cref="MeshNodePickerControl.Queries"/>: a query leg
    /// would re-admit by discovery exactly what a restricting parent excluded.</para>
    /// </summary>
    [Fact(Timeout = 240000)] // literal: an attribute argument must be a constant.
    public async Task TheRenderedCreateFormOffersATypeTheParentDeclaresInAnotherPartition()
    {
        var (types, host, _) = await Fixture(TestContext.Current.CancellationToken);

        var declaring = await RenderedTypePicker($"{host}/Deal");
        var offered = PickerPaths(declaring);
        Output.WriteLine($"rendered picker on {host}/Deal offers {offered.Count}: "
            + string.Join(", ", offered.OrderBy(x => x)));

        declaring.Queries.Should().BeNull(
            "the picker is fed by ICreatableTypesProvider alone; a query leg alongside it would "
            + "re-admit every discovered type and defeat the parent's restriction");
        offered.Should().Contain($"{types}/Question",
            "the parent's NodeType declares CreatableTypes: [\"{0}/Question\"] — that is the whole "
            + "point of the setting, and it is what the CRM asked for", types);

        var control = PickerPaths(await RenderedTypePicker($"{host}/Thing"));
        control.Should().NotContain($"{types}/Question",
            "the sibling instance's type declares nothing, so nothing ambient offers the type — "
            + "the declaration is what put it in the other menu, not discovery");
    }

    /// <summary>
    /// The RESTRICTING half of the same setting, and the two knobs that ride with it: an explicit
    /// <c>CreatableTypes</c> filters auto-discovery down to the declared set, while
    /// <see cref="NodeTypeDefinition.IncludeGlobalTypes"/> decides whether the global set still
    /// rides along. A type that opted out of <c>context:create</c> is offered by neither.
    /// </summary>
    [Fact(Timeout = 240000)] // literal: an attribute argument must be a constant.
    public async Task ADeclarationRestrictsDiscovery_AndIncludeGlobalTypesDecidesTheGlobals()
    {
        var (types, host, _) = await Fixture(TestContext.Current.CancellationToken);
        var globals = Mesh.ServiceProvider.GetRequiredService<MeshConfiguration>().GlobalCreatableTypes;
        globals.Should().NotBeEmpty("the global set is the thing IncludeGlobalTypes switches off");

        var declaring = await Offered($"{host}/Deal");
        Output.WriteLine($"declaring parent offers {declaring.Count}: {string.Join(", ", declaring.OrderBy(x => x))}");
        declaring.Should().NotContain($"{host}/Local",
            "a declared CreatableTypes list is a WHITELIST: discovery is filtered down to it, so a "
            + "type the ancestor-scoped query found but the parent did not declare is withheld");
        globals.Except(declaring).OrderBy(x => x).Should().BeEmpty(
            "IncludeGlobalTypes defaults to true, so the global set rides along with the whitelist");

        var sealedOff = await Offered($"{host}/Sealed");
        Output.WriteLine($"IncludeGlobalTypes=false offers {sealedOff.Count}: {string.Join(", ", sealedOff.OrderBy(x => x))}");
        sealedOff.Should().Contain($"{types}/Question", "the declared type is still offered");
        sealedOff.Intersect(globals).OrderBy(x => x).Should().BeEmpty(
            "IncludeGlobalTypes=false is the opt-out, and it is the reason the property carries "
            + "JsonIgnoreCondition.Never — an explicit false must survive the round trip");
    }

    /// <summary>
    /// A NodeType that opted out of the create context (<c>ExcludeFromContext: ["create"]</c> —
    /// Release, Build, ModuleBuild, Partition) is never offered — not by discovery, and not when a
    /// parent's <c>CreatableTypes</c> NAMES it. The retired form filtered these out of both its
    /// Items and its queries; the provider did not, and would have started offering four
    /// uncreatable types the moment it was wired up.
    ///
    /// <para>🚨 The whitelist half is the one that reads as a judgement call and is not: the type's
    /// own opt-out is the platform saying instances of it are made by the platform, so a module
    /// author naming it cannot resurrect it. Both config sources — the parent's
    /// <c>CreatableTypes</c> and the host's <c>GlobalCreatableTypes</c> — resolve through the same
    /// exclusion-aware lookup.</para>
    /// </summary>
    [Fact(Timeout = 240000)] // literal: an attribute argument must be a constant.
    public async Task ATypeThatOptedOutOfTheCreateContextIsNeverOffered()
    {
        var (types, host, declaredButOptedOut) = await Fixture(TestContext.Current.CancellationToken);

        var optedOut = Mesh.ServiceProvider.EnumerateStaticNodes()
            .Where(n => n.IsExcludedFromContext(MeshContexts.Create))
            .Select(n => n.Path)
            .ToArray();
        Output.WriteLine($"opted out of create: {string.Join(", ", optedOut.OrderBy(x => x))}");
        optedOut.Should().NotBeEmpty("a platform with no opt-out cannot show that the opt-out is honoured");

        var offered = await Offered($"{host}/Thing");
        offered.Intersect(optedOut).OrderBy(x => x).Should().BeEmpty(
            "ExcludeFromContext: [\"create\"] is how a type says it is not creatable — the Create "
            + "menu is the one surface that must honour it");

        // The declaring parent NAMES it in CreatableTypes, and it is still withheld.
        var declaring = await Offered($"{host}/Deal");
        declaring.Should().NotContain(declaredButOptedOut,
            "the parent's CreatableTypes names {0}, which opted out of context:create — a "
            + "whitelist ADDS types the queries could not reach, it does not overrule a type's own "
            + "statement that it is not created by hand", declaredButOptedOut);

        // 🚨 And the same for a RUNTIME type, whose opt-out is on the persisted node rather than
        // in the static registry — so it is invisible without a read. The create-filtered queries
        // omit it correctly; the declaration would otherwise synthesise it straight back in.
        declaring.Should().NotContain($"{types}/Internal",
            "a runtime NodeType carries ExcludeFromContext: [\"create\"] exactly as a platform one "
            + "does — an opt-out the provider can only see by resolving the declared path, which "
            + "is the whole reason it does");
        declaring.Should().Contain($"{types}/Question",
            "the declared type that did NOT opt out is still offered — this is the control that "
            + "keeps the assertion above from passing because declarations stopped working");
    }

    /// <summary>
    /// 🚨 THE PICKER IS NOT THE ENFORCEMENT POINT — the form's <c>type</c> VALUE is, and it must
    /// agree with what the parent allows.
    ///
    /// <para>The value is seeded several sections before <see cref="ICreatableTypesProvider"/> has
    /// answered (from <c>?type=</c>, the current node, or <c>"Markdown"</c>) — it cannot be
    /// otherwise, the answer is reactive — and the Create button reads THAT, never the picker's
    /// items. So a parent declaring <c>CreatableTypes</c> with <c>IncludeGlobalTypes = false</c>
    /// would render a picker holding only its declared types and still create <c>Markdown</c> for
    /// anyone who submitted without touching the field: the menu would honour the declaration and
    /// the write would not.</para>
    ///
    /// <para>Non-vacuous by construction: the seed for this node IS <c>Markdown</c> (its type is
    /// not a NodeType and no <c>?type=</c> is given) and the parent excludes the globals, so before
    /// the alignment the submitted value was a type the picker does not offer.</para>
    /// </summary>
    [Fact(Timeout = 240000)] // literal: an attribute argument must be a constant.
    public async Task TheFormNeverSubmitsATypeThePickerWithholds()
    {
        var (types, host, _) = await Fixture(TestContext.Current.CancellationToken);

        var (stream, picker) = await RenderedCreateForm($"{host}/Sealed");
        var offered = PickerPaths(picker);
        var submitted = await SubmittedType(stream, picker);
        Output.WriteLine($"offered: {string.Join(", ", offered.OrderBy(x => x))} | submitted: '{submitted}'");

        offered.Should().NotContain("Markdown",
            "the parent declares CreatableTypes and IncludeGlobalTypes=false, so the seeded default "
            + "is NOT among the offered types — which is what makes this a measurement");
        offered.Should().Contain(submitted,
            "the value the Create button reads must be one the parent allows; a picker that "
            + "withholds a type while the form still submits it enforces nothing");
        submitted.Should().Be($"{types}/Question",
            "with one allowed type it is the one selected — the person sees what will be created");
    }

    /// <summary>
    /// 🚨 THE SINGLE-TYPE URL SHAPE IS GOVERNED TOO. <c>?types=X</c> (the MeshSearch "+" button)
    /// and <c>?type=X</c> pin one type, and that shape used to render a read-only label without
    /// asking <see cref="ICreatableTypesProvider"/> at all — so a URL naming a type the parent
    /// forbids seeded it, showed it as a fait accompli, and submitted it. Both shapes of the field
    /// now come out of the same resolved set.
    ///
    /// <para>Non-vacuous: the same URL against the sibling instance whose type declares nothing
    /// DOES pin the type, so "the field offers nothing" is not simply what this URL always does.</para>
    /// </summary>
    [Fact(Timeout = 240000)] // literal: an attribute argument must be a constant.
    public async Task APinnedTypeTheParentForbidsIsNotSubmittableThroughTheUrl()
    {
        var (_, host, _) = await Fixture(TestContext.Current.CancellationToken);

        // The control: a parent that declares nothing allows Markdown, so the pinned URL is
        // honoured — the field renders as the read-only label and the value stands. Without this
        // half, the measurement below would pass for a type this URL simply never pins.
        var (openStream, openContext) = await RenderedFormContext($"{host}/Thing?types=Markdown");
        (await SubmittedType(openStream, openContext)).Should().Be("Markdown",
            "the parent declares nothing, so it restricts nothing and the pinned type stands");

        // The measurement: the sealed parent declares CreatableTypes and switches the globals off,
        // so Markdown is not creatable under it however the URL asks.
        var (stream, picker) = await RenderedCreateForm($"{host}/Sealed?types=Markdown");
        var offered = PickerPaths(picker);
        var submitted = await SubmittedType(stream, picker);
        Output.WriteLine($"pinned-URL offered: [{string.Join(", ", offered)}] submitted: '{submitted}'");

        offered.Should().NotContain("Markdown",
            "the parent excludes it, and a URL parameter is not a permission");
        submitted.Should().NotBe("Markdown",
            "the field is what the Create button reads — pinning a forbidden type in the URL must "
            + "not be a route around the parent's declaration");
    }

    /// <summary>
    /// 🚨 <b>AN OFFERED TYPE THAT OWNS ITS PARTITION IS PLACED AT THE ROOT — ALSO WHEN IT IS DECLARED
    /// IN MESH CONTENT</b> (#4449). The form used to force the namespace to root only when
    /// <c>FindStaticNode</c> answered, so it authored a nested instance of an in-mesh owning type
    /// (<c>Crm/Client</c>) itself, under whatever namespace the field held. The provider already
    /// materialises each offered definition, so <see cref="CreatableTypeInfo.OwnsPartition"/> carries
    /// the declaration at no extra read and the namespace field locks to root.
    ///
    /// <para>A convenience, never the rule: the boundary refusal is
    /// <c>OwnsPartitionProvisioningValidator</c> (<c>InMeshPartitionOwnerNestedCreateTest</c>).</para>
    ///
    /// <para>Non-vacuous twice over: the owning type is proved NOT static (so only the provider's
    /// answer can lock the field), and the same form with a non-owning in-mesh type selected renders
    /// the ordinary namespace picker (so "the field is locked" is not what this form always does).</para>
    /// </summary>
    [Fact(Timeout = 240000)] // literal: an attribute argument must be a constant.
    public async Task AnOfferedInMeshTypeThatOwnsItsPartition_IsCarriedAsSuch_AndTheFormPlacesItAtTheRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        var types = "Co" + Guid.NewGuid().ToString("N")[..8];
        var host = "Hc" + Guid.NewGuid().ToString("N")[..8];
        var owning = $"{types}/Client";
        var ordinary = $"{types}/Note";

        await Import(new FakeRepoSource(types)
        {
            Root = Space(types),
            Nodes =
            [
                TypeNode(types, "Client", new NodeTypeDefinition
                {
                    Configuration = "config => config",
                    OwnsPartition = true,
                    DefaultNamespace = "",
                }),
                TypeNode(types, "Note", new NodeTypeDefinition { Configuration = "config => config" }),
                TypeNode(types, "Book", new NodeTypeDefinition
                {
                    Configuration = "config => config",
                    CreatableTypes = [owning, ordinary],
                }),
            ],
        }, ct);
        await Import(new FakeRepoSource(host)
        {
            Root = Space(host),
            Nodes = [Instance(host, "Ledger", $"{types}/Book")],
        }, ct);
        var parentPath = $"{host}/Ledger";

        Mesh.ServiceProvider.FindStaticNode(owning).Should().BeNull(
            "the premise: the owning type is declared in mesh content. A static one would lock the "
            + "field through FindStaticNode, and this test would not measure the provider's answer");

        var parent = await Mesh.GetWorkspace().GetMeshNodeStream(parentPath)
            .Where(n => n is not null).FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        var offered = await Mesh.ServiceProvider.GetRequiredService<ICreatableTypesProvider>()
            .GetCreatableTypes(parentPath, parent)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(ct);
        Output.WriteLine($"offered under {parentPath}: "
            + string.Join(", ", offered.Select(t => $"{t.NodeTypePath}(owns={t.OwnsPartition})")));
        offered.Single(t => t.NodeTypePath == owning).OwnsPartition.Should().BeTrue(
            "the provider materialised the definition to build the entry, and the definition "
            + "declares ownsPartition — so the entry says so");
        offered.Single(t => t.NodeTypePath == ordinary).OwnsPartition.Should().BeFalse(
            "a definition that declares nothing owns nothing");

        (await NamespaceFieldTakesShape($"{parentPath}?type={owning}", lockedToRoot: true)).Should().BeTrue(
            "an instance of a type that owns its partition can only be created at the top level, so "
            + "the form must show the namespace as the read-only root — and the Create button places "
            + "it there. A false here means the field stayed a namespace picker, i.e. the form never "
            + "learned the declaration");
        (await NamespaceFieldTakesShape($"{parentPath}?type={ordinary}", lockedToRoot: false)).Should().BeTrue(
            "control: an ordinary in-mesh type keeps the namespace picker, so the lock above is the "
            + "declaration's doing and not this form's default");
    }

    /// <summary>
    /// Whether the rendered Create form's namespace field takes the asked shape within the budget:
    /// the read-only ROOT label (<paramref name="lockedToRoot"/>) or the namespace PICKER. Waits for
    /// the shape rather than taking the first render, because the field re-renders when the
    /// provider's answer arrives — and answers <c>false</c> on the bound rather than throwing a bare
    /// <c>TimeoutException</c>, so a caller's `because` is what a failure reads.
    /// </summary>
    private async Task<bool> NamespaceFieldTakesShape(string nodePath, bool lockedToRoot)
    {
        var (stream, areas) = await RenderedAreas(nodePath);
        return await Observable.Merge(areas.Select(area => area
                .Select(control => control switch
                {
                    MeshNodePickerControl picker when IsNamespacePicker(picker) => Observable.Return(!lockedToRoot),
                    StackControl stack when lockedToRoot => Observable.Merge(stack.Areas
                            .Select(a => a.Area?.ToString())
                            .Where(a => !string.IsNullOrEmpty(a))
                            .Select(a => stream.GetControlStream(a!)))
                        .OfType<LabelControl>()
                        .Where(label => string.Equals(label.Data?.ToString(), "Root (top-level)", StringComparison.Ordinal))
                        .Select(_ => true),
                    _ => Observable.Empty<bool>(),
                })
                .Switch()))
            .Where(matched => matched)
            .Take(1)
            .Timeout(TestTimeouts.Convergence, Observable.Return(false))
            .FirstAsync()
            .Await(TestContext.Current.CancellationToken);
    }

    private static bool IsNamespacePicker(MeshNodePickerControl picker) =>
        picker.Data is JsonPointerReference { Pointer: var p }
        && p.TrimStart('/').Equals("namespace", StringComparison.OrdinalIgnoreCase);

    // ── fixture ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Two partitions, mirroring <c>Crm</c> + <c>Fabrikam</c>: the TYPES live in one and the
    /// INSTANCES in the other, so a declared type is provably outside the instance's ancestor chain.
    /// </summary>
    private async Task<(string Types, string Host, string OptedOut)> Fixture(CancellationToken cancellationToken)
    {
        var types = "Ct" + Guid.NewGuid().ToString("N")[..8];
        var host = "Ho" + Guid.NewGuid().ToString("N")[..8];

        // A platform type that declares `ExcludeFromContext: ["create"]` — Release, Build,
        // ModuleBuild, Partition. Taken from the running mesh rather than written as a literal, so
        // the test follows the platform if the set changes; the assertion that it is non-empty is
        // in ATypeThatOptedOutOfTheCreateContextIsNeverOffered.
        var optedOut = Mesh.ServiceProvider.EnumerateStaticNodes()
            .Where(n => n.IsExcludedFromContext(MeshContexts.Create))
            .Select(n => n.Path)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .First();

        await Import(new FakeRepoSource(types)
        {
            Root = Space(types),
            Nodes =
            [
                // Declares nothing — the no-shrink case.
                TypeNode(types, "Widget", new NodeTypeDefinition { Configuration = "config => config" }),
                // A child type of Widget: what an instance of Widget may create by hierarchy.
                TypeNode($"{types}/Widget", "Part", new NodeTypeDefinition { Configuration = "config => config" }),
                // The Crm/Offer shape: declares a type in its own partition, which is NOT in the
                // ancestor chain of the instances that carry this type.
                // It also names a type that opted OUT of being created, which the type's own
                // opt-out must beat — a whitelist cannot resurrect an uncreatable type.
                TypeNode(types, "Offer", new NodeTypeDefinition
                {
                    Configuration = "config => config",
                    CreatableTypes = [$"{types}/Question", optedOut, $"{types}/Internal"],
                }),
                // Same, with the globals switched off.
                TypeNode(types, "SealedOffer", new NodeTypeDefinition
                {
                    Configuration = "config => config",
                    CreatableTypes = [$"{types}/Question"],
                    IncludeGlobalTypes = false,
                }),
                TypeNode(types, "Question", new NodeTypeDefinition { Configuration = "config => config" }),
                // A RUNTIME NodeType that opts out of being created, declared by Offer below. Its
                // opt-out lives on the persisted node, not in the static registry, so it is only
                // visible to a read.
                TypeNode(types, "Internal", new NodeTypeDefinition { Configuration = "config => config" })
                    with { ExcludeFromContext = ImmutableHashSet.Create(MeshContexts.Create) },
            ],
        }, cancellationToken);

        await Import(new FakeRepoSource(host)
        {
            Root = Space(host),
            Nodes =
            [
                // A runtime NodeType in the INSTANCE's partition — what the ancestor-scoped query
                // leg is for, and what makes the baseline non-vacuous.
                TypeNode(host, "Local", new NodeTypeDefinition { Configuration = "config => config" }),
                Instance(host, "Thing", $"{types}/Widget"),
                Instance(host, "Deal", $"{types}/Offer"),
                Instance(host, "Sealed", $"{types}/SealedOffer"),
            ],
        }, cancellationToken);

        return (types, host, optedOut);
    }

    private async Task Import(FakeRepoSource source, CancellationToken cancellationToken)
    {
        // 🚨 .Await(), never a bare `await source`: Rx's own awaiter resumes the continuation
        // INLINE on the signalling thread, and every later await in the method inherits that
        // scheduler.
        var result = await StaticRepoImporter.ImportSource(Mesh, source)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(cancellationToken);
        Output.WriteLine($"{source.Partition} import: {result.Outcome} count={result.Count} "
            + $"failed={result.Failed} blocked=[{string.Join(", ", result.BlockedCreatePaths)}]");
        result.Failed.Should().Be(0, "a fixture that did not land cannot measure anything");
    }

    /// <summary>What <see cref="ICreatableTypesProvider"/> offers at <paramref name="parentPath"/>.</summary>
    private async Task<HashSet<string>> Offered(string parentPath)
    {
        var parent = await Mesh.GetWorkspace().GetMeshNodeStream(parentPath)
            .Where(n => n is not null).FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        var types = await Mesh.ServiceProvider.GetRequiredService<ICreatableTypesProvider>()
            .GetCreatableTypes(parentPath, parent)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        return types.Select(t => t.NodeTypePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>What the two retired query literals return — run against the same query core.</summary>
    private async Task<HashSet<string>> LiteralQueryResults(string parentPath)
    {
        var core = Mesh.ServiceProvider.GetRequiredService<IMeshQueryCore>();
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in RetiredQueryLiterals(parentPath))
        {
            var change = await core
                .Query<MeshNode>(MeshQueryRequest.FromQuery(query), Mesh.JsonSerializerOptions)
                .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
            foreach (var item in change.Items)
                result.Add(item.Path);
        }
        return result;
    }

    /// <summary>
    /// The type picker of the RENDERED Create area, read through the layout client exactly as the
    /// portal reads it — the assertion is on what a person is offered, not on what a service
    /// returned. Every child area is subscribed at once so a sibling that has not rendered yet
    /// cannot hold the read.
    /// </summary>
    private async Task<(ISynchronizationStream<JsonElement> Stream, MeshNodePickerControl Picker)>
        RenderedCreateForm(string nodePath)
    {
        var (stream, areas) = await RenderedAreas(nodePath);
        var picker = await Observable.Merge(areas)
            .OfType<MeshNodePickerControl>()
            .Where(IsTypePicker)
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        return (stream, picker);
    }

    private async Task<MeshNodePickerControl> RenderedTypePicker(string nodePath)
        => (await RenderedCreateForm(nodePath)).Picker;

    /// <summary>
    /// The rendered form's data pointer, taken from the first form-bound control that arrives —
    /// used where the type field renders as a read-only LABEL and there is no picker to read it
    /// off. Every field on this form shares the one <c>DataContext</c>.
    /// </summary>
    private async Task<(ISynchronizationStream<JsonElement> Stream, string DataContext)>
        RenderedFormContext(string nodePath)
    {
        var (stream, areas) = await RenderedAreas(nodePath);
        var dataContext = await Observable.Merge(areas)
            .Select(c => (c as UiControl)?.DataContext?.ToString())
            .Where(d => !string.IsNullOrEmpty(d) && d!.StartsWith("/data/", StringComparison.Ordinal))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        return (stream, dataContext!);
    }

    /// <summary>
    /// The value the Create button would SUBMIT — the form's own <c>type</c> field, read off the
    /// rendered area's data at the pointer the picker is bound to. This is the value
    /// <c>CreateLayoutArea</c>'s click handler reads; the picker's item list is only what a person
    /// is shown.
    /// </summary>
    private static Task<string> SubmittedType(
        ISynchronizationStream<JsonElement> stream, MeshNodePickerControl picker)
        => SubmittedType(stream, picker.DataContext?.ToString() ?? "");

    private static async Task<string> SubmittedType(
        ISynchronizationStream<JsonElement> stream, string dataContext)
        => await stream.GetDataStream<string>(new JsonPointerReference($"{dataContext}/type"))
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken) ?? "";

    /// <summary>
    /// Subscribes to every child area of the rendered Create form at once, so a sibling that has
    /// not rendered yet can never hold the read.
    /// </summary>
    private async Task<(ISynchronizationStream<JsonElement> Stream, IObservable<object?>[] Areas)>
        RenderedAreas(string nodePath)
    {
        var parts = nodePath.Split('?', 2);
        var reference = new LayoutAreaReference(MeshNodeLayoutAreas.CreateNodeArea)
        {
            Id = parts.Length == 2 ? parts[1] : null,
        };
        var stream = GetClient().GetWorkspace()
            .GetRemoteStream<JsonElement, LayoutAreaReference>(new Address(parts[0]), reference);

        var root = await stream.GetControlStream(reference.Area!)
            .Where(c => c is StackControl { Areas.Count: > 0 })
            .FirstAsync().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

        var areas = ((StackControl)root!).Areas
            .Select(a => a.Area?.ToString())
            .Where(a => !string.IsNullOrEmpty(a))
            .Select(a => stream.GetControlStream(a!))
            .ToArray();
        return (stream, areas);
    }

    private static bool IsTypePicker(MeshNodePickerControl picker) =>
        picker.Data is JsonPointerReference { Pointer: var p }
        && p.TrimStart('/').Equals("type", StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> PickerPaths(MeshNodePickerControl picker) =>
        (picker.Items ?? [])
        .OfType<MeshNode>()
        .Select(n => n.Path)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static MeshNode Space(string partition) => new(partition)
    {
        Name = partition, NodeType = "Space", State = MeshNodeState.Active,
        Content = new MarkdownContent { Content = $"# {partition}" }
    };

    private static MeshNode Instance(string partition, string id, string typePath) => new(id, partition)
    {
        NodeType = typePath, Name = id, State = MeshNodeState.Active,
        Content = new MarkdownContent { Content = $"# {id}" }
    };

    private static MeshNode TypeNode(string nameSpace, string id, NodeTypeDefinition definition) =>
        new(id, nameSpace)
        {
            NodeType = MeshNode.NodeTypePath, Name = id, State = MeshNodeState.Active,
            Content = definition
        };

    private sealed class FakeRepoSource(string partition) : IStaticRepoSource
    {
        public string Partition => partition;
        public bool Versioned => false;
        public ImmutableList<MeshNode> Nodes { get; init; } = [];
        public MeshNode? Root { get; set; }
        public IReadOnlyList<MeshNode> EnumerateSourceNodes() => Nodes;
        public MeshNode? PartitionRoot => Root;
    }
}
