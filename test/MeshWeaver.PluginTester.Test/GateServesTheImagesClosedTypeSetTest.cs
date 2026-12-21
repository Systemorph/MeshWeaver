using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh;
using Xunit;

namespace MeshWeaver.PluginTester.Test;

/// <summary>
/// 🚨 <b>A closed image is gated as the closed mesh it serves</b> (MeshWeaver#9313).
///
/// <para>The control image sets <c>Mesh__ClosedTypeSet=true</c> in its container environment. The
/// tester ignored it, so the control slot of combo-verify gated an OPEN mesh: it refused seven
/// package installs as static/durable collisions with the image's code-registered types (the live
/// instance withholds those rows instead), and it compiled, rendered and tested in-mesh types the
/// instance never serves. Every control-slot verdict read Red for causes that were the
/// instrument's.</para>
///
/// <para>Three halves, each two-sided: the environment read (absent and unparsable stay OPEN, the
/// platform's own rule), the per-type verdict (skipped, never failed and never passed), and a REAL
/// gate run on a closed mesh, which must install the package and answer its in-mesh type at once.
/// The negative control for the last half: without the closed-set answer in the type sweep, the run
/// waits for a NodeType row the installer withheld and reports the type Inconclusive after its
/// compile budget, so the run goes red.</para>
/// </summary>
public class GateServesTheImagesClosedTypeSetTest(ITestOutputHelper output)
{
    private static KeyValuePair<string, string?> Env(string name, string? value) => new(name, value);

    [Fact]
    public void TheImagesVariable_ClosesTheSet_InEitherCase()
    {
        GateClosedTypeSet.FromEnvironment([Env("PATH", "/usr/bin"), Env("Mesh__ClosedTypeSet", "true")])
            .Should().BeTrue();
        GateClosedTypeSet.FromEnvironment([Env("MESH__CLOSEDTYPESET", "True")]).Should().BeTrue(
            "configuration names compare case-insensitively");
    }

    [Fact]
    public void AnAbsentFalseOrUnparsableValue_LeavesTheSetOpen()
    {
        GateClosedTypeSet.FromEnvironment([Env("PATH", "/usr/bin")]).Should().BeFalse(
            "every node repo's own gate image declares nothing and must stay open");
        GateClosedTypeSet.FromEnvironment([Env("Mesh__ClosedTypeSet", "false")]).Should().BeFalse();
        GateClosedTypeSet.FromEnvironment([Env("Mesh__ClosedTypeSet", "yes")]).Should().BeFalse(
            "closing the set withdraws types, so it is never inferred from a value nobody meant");
        GateClosedTypeSet.FromEnvironment([Env("Mesh__ClosedTypeSet", null)]).Should().BeFalse();
        GateClosedTypeSet.FromEnvironment([Env("Mesh__ClosedTypeSet", "1")]).Should().BeFalse(
            "the platform's IsClosedTypeSet reads '1' as unparsable, so the gate must too");
    }

    [Fact]
    public void ANameSetTwiceModuloCase_ResolvesLastWins()
    {
        GateClosedTypeSet.FromEnvironment(
            [Env("Mesh__ClosedTypeSet", "true"), Env("mesh__closedtypeset", "false")]).Should().BeFalse();
        GateClosedTypeSet.FromEnvironment(
            [Env("mesh__closedtypeset", "false"), Env("Mesh__ClosedTypeSet", "true")]).Should().BeTrue();
    }

    [Fact]
    public void ATypeOnAClosedSet_IsSkippedWithTheReason_NeitherFailedNorPassed()
    {
        var inMesh = GateClosedTypeSet.NotServed(new NodeTypeResult("Chess/Game", "Chess"), registeredInCode: false);
        inMesh.Compile.Should().Be(CheckOutcome.Skipped);
        inMesh.Render.Should().Be(CheckOutcome.Skipped);
        inMesh.Tests.Should().Be(CheckOutcome.Skipped);
        inMesh.Success.Should().BeTrue("a type the image never serves is not a defect of the combo");
        inMesh.CompileDetail.Should().Contain(ClosedTypeSet.RefusalMarker).And.Contain("Chess/Game");

        var inCode = GateClosedTypeSet.NotServed(new NodeTypeResult("Store/Plugin", "Store"), registeredInCode: true);
        inCode.Compile.Should().Be(CheckOutcome.Skipped);
        inCode.CompileDetail.Should().Contain("registered in code by the image")
            .And.NotContain(ClosedTypeSet.RefusalMarker);
    }

    // ── a real gate run ──────────────────────────────────────────────────────────────────────────

    private const string WidgetIndexJson =
        """{"$type":"MeshNode","id":"Widget","namespace":"","path":"Widget","mainNode":"Widget","name":"Widget Plugin","nodeType":"Space","state":"Active","content":{"$type":"PluginManifest","description":"A widget plugin."}}""";

    private const string ThingNodeTypeJson =
        """{"$type":"MeshNode","id":"Thing","namespace":"Widget","path":"Widget/Thing","mainNode":"Widget/Thing","name":"Thing","nodeType":"NodeType","state":"Active","content":{"$type":"NodeTypeDefinition","description":"A thing.","configuration":"config => config.WithContentType<Thing>().AddDefaultLayoutAreas()","includeGlobalTypes":true}}""";

    private const string ThingSource =
        """
        public record Thing
        {
            public string Name { get; init; } = string.Empty;
        }
        """;

    [Fact(Timeout = 600_000)]
    public async Task OnAClosedSet_TheGateInstallsThePackage_AndAnswersItsInMeshTypeAtOnce()
    {
        var repo = Path.Combine(Path.GetTempPath(), "mw-9313-closed-" + Guid.NewGuid().ToString("N"));
        try
        {
            Write(repo, "Widget/index.json", WidgetIndexJson);
            Write(repo, "Widget/Thing.json", ThingNodeTypeJson);
            Write(repo, "Widget/Thing/Source/Thing.cs", ThingSource);

            var log = new StringWriter();
            var report = await PluginGateRunner.Run(new GateOptions
            {
                RepoRoot = repo,
                Output = log,
                ClosedTypeSet = true,
                // Short on purpose: the negative control (no closed-set answer in the sweep) waits
                // this long for the withheld row and then reports the type Inconclusive.
                CompileTimeout = TimeSpan.FromSeconds(45),
                RenderTimeout = TimeSpan.FromMinutes(2),
            }).FirstAsync().Await(TestContext.Current.CancellationToken);
            var text = log.ToString();
            output.WriteLine(text);

            text.Should().Contain("closed type set: ON", "the run log must say which type set it gated");
            report.FatalError.Should().BeNull(text);
            var widget = report.Packages.Single(p => p.Id == "Widget");
            widget.InstallError.Should().BeNull($"a closed mesh installs the package's content; log:\n{text}");
            var thing = widget.NodeTypes.Single(t => t.Path == "Widget/Thing");
            thing.Compile.Should().Be(CheckOutcome.Skipped, thing.CompileDetail ?? "");
            thing.CompileDetail.Should().Contain(ClosedTypeSet.RefusalMarker);
            report.ExitCode.Should().Be(0, $"nothing the closed image serves is broken; log:\n{text}");
        }
        finally
        {
            try { if (Directory.Exists(repo)) Directory.Delete(repo, recursive: true); }
            catch { /* best effort */ }
        }
    }

    // ── MeshWeaver#4413: what the first closed-set control run hit ──────────────────────────────

    [Fact]
    public void OnAClosedSet_BakeConsumption_IsNotApplicable_AndSaysSo()
    {
        PluginGateRunner.BakeConsumptionNotApplicable(closedTypeSet: true).Should()
            .Contain("not applicable").And.Contain("closed type set",
                "a closed image adopts no baked assembly, so the shortfall would be fatal on every run");
        PluginGateRunner.BakeConsumptionNotApplicable(closedTypeSet: false).Should().BeNull(
            "on an open mesh the consumption postcondition still applies");
    }

    private const string GadgetIndexJson =
        """{"$type":"MeshNode","id":"Gadget","namespace":"","path":"Gadget","mainNode":"Gadget","name":"Gadget Plugin","nodeType":"Space","state":"Active","content":{"$type":"PluginManifest","description":"Uses Widget's type.","requires":["Widget"]}}""";

    // An instance of ANOTHER package's in-mesh type — LearningRoadmap's plan (Edu/LearningJourney)
    // is the measured case.
    private const string GadgetItemJson =
        """{"$type":"MeshNode","id":"Item","namespace":"Gadget","path":"Gadget/Item","mainNode":"Gadget/Item","name":"Item","nodeType":"Widget/Thing","state":"Active","content":{"name":"item"}}""";

    [Fact(Timeout = 600_000)]
    public async Task OnAClosedSet_APackageTypedByAnotherPackagesInMeshType_IsHeld_NotFailed()
    {
        var repo = Path.Combine(Path.GetTempPath(), "mw-4413-held-" + Guid.NewGuid().ToString("N"));
        try
        {
            Write(repo, "Widget/index.json", WidgetIndexJson);
            Write(repo, "Widget/Thing.json", ThingNodeTypeJson);
            Write(repo, "Widget/Thing/Source/Thing.cs", ThingSource);
            Write(repo, "Gadget/index.json", GadgetIndexJson);
            Write(repo, "Gadget/Item.json", GadgetItemJson);

            var log = new StringWriter();
            var report = await PluginGateRunner.Run(new GateOptions
            {
                RepoRoot = repo,
                Output = log,
                ClosedTypeSet = true,
                CompileTimeout = TimeSpan.FromSeconds(45),
                RenderTimeout = TimeSpan.FromMinutes(2),
            }).FirstAsync().Await(TestContext.Current.CancellationToken);
            var text = log.ToString();
            output.WriteLine(text);

            report.FatalError.Should().BeNull(text);
            var gadget = report.Packages.Single(p => p.Id == "Gadget");
            gadget.InstallError.Should().BeNull(
                $"the closed instance HOLDS a package whose type it does not serve; log:\n{text}");
            gadget.HeldReason.Should().NotBeNull(text).And.Contain("Widget/Thing")
                .And.Contain("closed type set");
            var summary = new StringWriter();
            report.WriteSummary(summary);
            summary.ToString().Should().Contain("[HELD] Gadget").And.Contain("held on this closed image, not judged");
            var wire = report.ToRunReport().Packages.Single(p => p.Id == "Gadget");
            wire.HeldReason.Should().Be(gadget.HeldReason, "the verifier reads the hold off the wire");
            wire.Success.Should().BeTrue();
            report.ExitCode.Should().Be(0, $"a hold is the instance's behaviour, not a defect; log:\n{text}");
        }
        finally
        {
            try { if (Directory.Exists(repo)) Directory.Delete(repo, recursive: true); }
            catch { /* best effort */ }
        }
    }

    private static void Write(string root, string relative, string content)
    {
        var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        var directory = Path.GetDirectoryName(full)
            ?? throw new ArgumentException($"'{relative}' names no directory", nameof(relative));
        Directory.CreateDirectory(directory);
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
