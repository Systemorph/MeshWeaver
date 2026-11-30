using System.Collections.Immutable;
using System.IO;
using System.Linq;
using MeshWeaver.Graph.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using MeshWeaver.Fixture;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🔴 <b>A held build's refusal of a bundle is said ONCE per (type, held bytes, offered bytes)</b>
/// — fb-692a83c7.
///
/// <para>Measured 2026-11-30 on the build instance: ten <c>Hosting/*</c> NodeTypes held a
/// <c>StaleAdopted</c> build, and every bundle pass, boot sweep and compile-watcher wake re-offered
/// them the same fingerprint-less bundle. <c>PrebuiltAssemblySeeder.HeldBuildOutranks</c> refused it
/// correctly every time, at Information — 908 identical lines in 24 h, one type every 2-5 minutes,
/// with the record version climbing (1453 → 1459) while neither set of bytes changed.</para>
/// </summary>
public class AHeldBuildRefusalIsSaidOnceTest
{
    private static NodeTypeAdoptionRefusalLog Ledger()
        => new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(ImmutableDictionary<string, string?>.Empty).Build())
            .AddSingleton<NodeTypeAdoptionRefusalLog>()
            .BuildServiceProvider()
            .GetRequiredService<NodeTypeAdoptionRefusalLog>();

    [Fact]
    public void TheSameBytesOfferedToTheSameHold_AreReportedOnce()
    {
        var ledger = Ledger();
        ledger.FirstHeldBuildRefusal("Hosting/AiApp", "held-mvid", "bundle-4.5.59").Should().BeTrue();
        Enumerable.Range(0, 907)
            .Count(_ => ledger.FirstHeldBuildRefusal("Hosting/AiApp", "held-mvid", "bundle-4.5.59"))
            .Should().Be(0, "the 908th identical offer carries nothing the first did not");
    }

    [Fact]
    public void NewBytesOnEitherSide_OrAnotherType_AreANewFact()
    {
        var ledger = Ledger();
        ledger.FirstHeldBuildRefusal("Hosting/AiApp", "held-mvid", "bundle-4.5.59").Should().BeTrue();
        ledger.FirstHeldBuildRefusal("Hosting/AiApp", "held-mvid", "bundle-4.5.61")
            .Should().BeTrue("a different bundle was offered");
        ledger.FirstHeldBuildRefusal("Hosting/AiApp", "other-held-mvid", "bundle-4.5.59")
            .Should().BeTrue("the record now holds other bytes");
        ledger.FirstHeldBuildRefusal("Hosting/Backup", "held-mvid", "bundle-4.5.59")
            .Should().BeTrue("another NodeType is its own fact");
        ledger.FirstHeldBuildRefusal("Hosting/AiApp", null, null).Should().BeTrue();
        ledger.FirstHeldBuildRefusal("Hosting/AiApp", null, null).Should().BeFalse();
    }

    [Fact]
    public void TheMeshLedger_IsNotStatic_SoTwoMeshesNeverShareWhatWasReported()
    {
        Ledger().FirstHeldBuildRefusal("Hosting/AiApp", "m", "b").Should().BeTrue();
        Ledger().FirstHeldBuildRefusal("Hosting/AiApp", "m", "b").Should().BeTrue();
    }

    /// <summary>The seeder routes its REFUSED line through the ledger — a guard over the source, so
    /// the line cannot regress to an unconditional Information write.</summary>
    [Fact]
    public void TheSeedersRefusedLine_GoesThroughTheLedger()
    {
        var source = File.ReadAllText(Path.Combine(RepoPaths.Root, "src", "MeshWeaver.Compiler.Pipeline", "PrebuiltAssemblySeeder.cs"));
        var at = source.IndexOf("\"Prebuilt assembly for {NodeTypePath} REFUSED: {Reason}", System.StringComparison.Ordinal);
        at.Should().BeGreaterThan(0);
        source[System.Math.Max(0, at - 1200)..at].Should().Contain("FirstHeldBuildRefusal(");
    }
}
