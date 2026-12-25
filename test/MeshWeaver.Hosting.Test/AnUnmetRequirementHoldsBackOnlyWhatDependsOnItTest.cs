using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// 🚨 Systemorph/MeshWeaver#9295 — a package whose requirement is not met holds back itself and what
/// depends on it; the unrelated part of the wave is proposed. Before, ONE installed package without a module
/// of its own refused the set for every module that had landed.
///
/// <para>The proposed set stays consistent in itself, a boot never loses a module it had, and replicas that
/// read the same records name the same set. The scenarios run the real <see cref="ModuleLandingService"/> on a
/// throwaway module root; the last test checks the same promises of <see cref="ModuleSetPlan"/> over generated
/// package graphs.</para>
/// </summary>
public class AnUnmetRequirementHoldsBackOnlyWhatDependsOnItTest : IDisposable
{
    private const string Ai = "MeshWeaver.Probe.AI";
    private const string OpenAi = "MeshWeaver.Probe.OpenAI";
    private const string Chat = "MeshWeaver.Probe.Chat";
    private const string Mail = "MeshWeaver.Probe.Mail";

    private readonly string root = Path.Combine(Path.GetTempPath(), "mw-9295-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Recorder log = new();

    public AnUnmetRequirementHoldsBackOnlyWhatDependsOnItTest() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { /* a temp directory that outlives the test is harmless */ }
        catch (UnauthorizedAccessException) { /* likewise */ }
        GC.SuppressFinalize(this);
    }

    private static PackageManifest Record(string id, string? module, params string[] requires) => new()
    {
        Id = id, Name = id, Kind = PackageKind.NodeRepo, TargetPartition = id, SourceFolder = id,
        Version = "1.0.0", ReleasedVersion = "1.0.0", Module = module, Requires = [.. requires],
    };

    private ModuleLandingService Service(string? at = null) => new(log, at ?? root);

    private static async Task Land(ModuleLandingService landing, string module, string version)
    {
        await landing.LandModule(module,
                [(module + ".dll", File.ReadAllBytes(typeof(BundleReader).Assembly.Location))],
                frameworkMvid: null, packagePath: "Plugins/" + module.Split('.')[^1], version: version, minMeshVersion: null,
                staticAssets: [("wwwroot/version.txt", Encoding.UTF8.GetBytes(module + version))])
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
    }

    private static Task<ModuleSet?> Propose(ModuleLandingService landing, params PackageManifest[] records) =>
        landing.ProposeCheckedModuleSet(records)
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

    private static async Task<ModuleSet> Proposed(ModuleLandingService landing, params PackageManifest[] records) =>
        await Propose(landing, records) ?? throw new InvalidOperationException("the wave proposed nothing");

    private ImmutableSortedDictionary<string, string> Landed(string? at = null) =>
        ModuleSetStore.GenerationsOf(ModuleActivationSidecar.Read(at ?? root));

    private static T Required<T>(T? value) where T : class =>
        value ?? throw new InvalidOperationException($"the {typeof(T).Name} this test needs is missing");

    // ── the unrelated part moves ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task APackageWithoutAModule_HoldsBackWhatRequiresIt_AndTheRestOfTheWaveIsProposed()
    {
        using var landing = Service();
        foreach (var module in new[] { Ai, Chat, Mail })
            await Land(landing, module, "4.0.0");
        var before = await Proposed(landing);

        foreach (var module in new[] { Ai, Chat, Mail })
            await Land(landing, module, "4.0.1");
        // Notes has no module and needs an AI nobody has landed; Chat requires Notes; Mail has nothing to do with either.
        var records = new[]
        {
            Record("AI", Ai), Record("Notes", null, "AI@^4.1.0"), Record("Chat", Chat, "Notes@^1.0.0"), Record("Mail", Mail),
        };
        var set = await Proposed(landing, records);

        set.Generations[Mail].Should().Be(Landed()[Mail], "Mail is unrelated and moves");
        set.Generations[Ai].Should().Be(Landed()[Ai], "AI meets Notes' requirement neither before nor after: moving it breaks nothing");
        set.Generations[Chat].Should().Be(before.Generations[Chat], "Chat requires the package that is held");

        await Land(landing, Ai, "4.1.0");
        var converged = await Proposed(landing, records);
        converged.Generations.ToArray().Should().Equal(Landed().ToArray(), "the requirement is met, so nothing is held any more");
    }

    // ── a long hold is visible ──────────────────────────────────────────────────────────────────

    /// <summary>What is held, by which package, since when, and what ends it, on the activation report that
    /// the package card, the settings and the health line read. Each kind of hold, over two waves.</summary>
    [Fact]
    public async Task EveryHeldModule_IsReportedWithThePackageThatHoldsIt_UntilTheHoldEnds()
    {
        using var landing = Service();
        foreach (var module in new[] { Ai, OpenAi, Chat, Mail })
            await Land(landing, module, "4.0.0");
        var notes = Record("Notes", null, "AI@^4.0.0");
        PackageManifest[] records = [Record("AI", Ai), notes, Record("OpenAI", OpenAi, "AI@>=4.0.0"),
            Record("Chat", Chat, "Mail@^5.0.0"), Record("Mail", Mail)];
        await Propose(landing, [.. records.Where(r => r.Id != "Chat")]);
        foreach (var module in new[] { Ai, OpenAi, Chat })
            await Land(landing, module, "5.0.0");
        (await Propose(landing, records)).Should().BeNull("everything that landed is held, and the holds are recorded all the same");

        ModuleActivationReport Report() => new PendingModuleActivations(root).Read(ImmutableHashSet<string>.Empty);
        var held = Report().Held;
        held.Select(h => (h.Name, h.Kind, h.HeldBy, h.Requirement, h.Version, h.RunningVersion)).Should().Equal(
            (Ai, ModuleHoldKind.NeededByRunningPackage, "Notes", "AI@^4.0.0", "5.0.0", "4.0.0"),
            (Chat, ModuleHoldKind.Requirement, "Mail", "Mail@^5.0.0", "5.0.0", "4.0.0"),
            (OpenAi, ModuleHoldKind.RequiresHeldPackage, "AI", null, "5.0.0", "4.0.0"));
        Required(Report().HoldForPackage("Plugins/AI")).Name.Should().Be(Ai);
        Report().Describe().Should().Contain("'Notes' stays on the build that runs now, which requires AI@^4.0.0");

        await Task.Delay(20, TestContext.Current.CancellationToken);
        await Propose(landing, records);
        Report().Held.Should().Equal(held, "the same builds are held, so each hold keeps its start");

        var record = Path.Combine(ModuleSetStore.SetsDirectory(root), "held.json");
        var text = await File.ReadAllTextAsync(record, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(record, "{ not json", TestContext.Current.CancellationToken);
        Report().MeshModuleSet.Should().Contain("held modules could not be read", "a broken record is not a mesh without holds");
        await File.WriteAllTextAsync(record, text, TestContext.Current.CancellationToken);

        // Notes moves to AI 5 and Mail 5 lands: nothing is held any more, and no row is left behind.
        await Land(landing, Mail, "5.0.0");
        await Proposed(landing, [.. records.Where(r => r.Id != "Notes"), notes with { Requires = ["AI@^5.0.0"] }]);
        Report().Held.Should().BeEmpty();
        Report().HasHeld.Should().BeFalse();
    }

    // ── a module the default install could not clear ─────────────────────────────────────────────

    [Fact]
    public async Task AModuleThePassCouldNotClear_StaysWithWhatRequiresIt_AndTheRestIsProposed()
    {
        using var landing = Service();
        PackageManifest[] records = [Record("AI", Ai), Record("Chat", Chat, "AI@>=4.0.0"), Record("Mail", Mail)];
        foreach (var module in new[] { Ai, Chat, Mail })
            await Land(landing, module, "4.0.0");
        var before = await Proposed(landing, records);
        foreach (var module in new[] { Ai, Chat, Mail })
            await Land(landing, module, "5.0.0");

        var (set, held) = await Holding(landing, records, Ai);

        held.Should().Equal(Ai, Chat);
        Assert.NotNull(set);
        set.Generations[Mail].Should().Be(Landed()[Mail], "Mail is cleared and has nothing to do with AI");
        set.Generations[Ai].Should().Be(before.Generations[Ai], "nobody cleared the new AI, and the running one stays");
        set.Generations[Chat].Should().Be(before.Generations[Chat], "Chat requires the package that is held");
        new PendingModuleActivations(root).Read(ImmutableHashSet<string>.Empty).Held
            .Select(h => (h.Name, h.Kind, h.HeldBy)).Should().Equal(
                (Ai, ModuleHoldKind.NotCleared, "AI"), (Chat, ModuleHoldKind.RequiresHeldPackage, "AI"));

        // The case every boot of a synced partition meets: the uncleared module already runs the landed build.
        await Proposed(landing, records);
        await Land(landing, Chat, "5.0.1");
        var (moved, nothing) = await Holding(landing, records, Ai);
        nothing.Should().BeEmpty("no unapproved build of AI would be activated");
        Assert.NotNull(moved);
        moved.Generations[Chat].Should().Be(Landed()[Chat]);
    }

    [Fact]
    public async Task AModuleThatIsNotHereAtAll_KeepsWhatRequiresItOutOfTheSet()
    {
        using var landing = Service();
        await Land(landing, Chat, "4.0.0");
        await Land(landing, Mail, "4.0.0");

        var (set, held) = await Holding(landing,
            [Record("AI", Ai), Record("Chat", Chat, "AI@>=4.0.0"), Record("Mail", Mail)], Ai);

        held.Should().Equal(Chat);
        Assert.NotNull(set);
        set.Generations.Keys.Should().Equal(Mail);
    }

    private static Task<(ModuleSet? Set, ImmutableSortedSet<string> Held)> Holding(
        ModuleLandingService landing, PackageManifest[] records, params string[] uncleared) =>
        landing.ProposeHoldingBack(records, uncleared.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase))
            .Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);

    // ── what keeps running works with what moves ────────────────────────────────────────────────

    [Fact]
    public async Task APackageWithoutAModule_KeepsTheDependencyItRunsWith_WhenTheNewOneDoesNotFit()
    {
        using var landing = Service();
        await Land(landing, Ai, "4.0.0");
        await Land(landing, OpenAi, "4.0.0");
        await Land(landing, Mail, "4.0.0");
        var records = new[]
        {
            Record("AI", Ai), Record("Notes", null, "AI@^4.0.0"), Record("OpenAI", OpenAi, "AI@>=4.0.0"), Record("Mail", Mail),
        };
        var before = await Proposed(landing, records);

        await Land(landing, Ai, "5.0.0");
        await Land(landing, OpenAi, "5.0.0");
        await Land(landing, Mail, "5.0.0");
        var set = await Proposed(landing, records);

        set.Generations[Mail].Should().Be(Landed()[Mail]);
        set.Generations[Ai].Should().Be(before.Generations[Ai], "Notes is live and works with AI 4 only");
        set.Generations[OpenAi].Should().Be(before.Generations[OpenAi], "OpenAI requires the AI that is held");
        log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Warning
            && l.Message.Contains($"HOLDING BACK module '{Ai}' 5.0.0 — 'Notes' stays on the build that runs now"));
    }

    [Fact]
    public async Task AHeldModuleWhoseRunningBuildDoesNotWorkWithTheWave_KeepsThatPartOfTheWaveBack()
    {
        using var landing = Service();
        await Land(landing, Ai, "4.0.0");
        await Land(landing, OpenAi, "4.0.0");
        await Land(landing, Chat, "4.0.0");
        await Land(landing, Mail, "4.0.0");
        var before = await Proposed(landing,
            Record("AI", Ai), Record("OpenAI", OpenAi, "AI@~4.0.0"), Record("Chat", Chat, "AI@^4.0.0"), Record("Mail", Mail));

        await Land(landing, Ai, "4.1.0");
        await Land(landing, OpenAi, "4.2.0");
        await Land(landing, Chat, "4.1.0");
        await Land(landing, Mail, "4.1.0");
        // The record now describes OpenAI 4.2.0. What RUNS is 4.0.0, and that build stated AI@~4.0.0.
        var set = await Proposed(landing,
            Record("AI", Ai), Record("OpenAI", OpenAi, "AI@^4.2.0"), Record("Chat", Chat, "AI@^4.0.0"), Record("Mail", Mail));

        set.Generations[OpenAi].Should().Be(before.Generations[OpenAi]);
        set.Generations[Ai].Should().Be(before.Generations[Ai], "the OpenAI that keeps running does not work with AI 4.1.0");
        set.Generations[Chat].Should().Be(before.Generations[Chat], "Chat requires the AI that is held");
        set.Generations[Mail].Should().Be(Landed()[Mail], "nothing holds Mail");
        // A reload of a held module must not claim that a restart loads what landed.
        foreach (var (module, held) in new[] { (OpenAi, true), (Ai, true), (Mail, false) })
            (await landing.IsHeldBack(module).Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken))
                .Should().Be(held, module);
        Required(set.Requirements)[OpenAi].Should().Equal(["AI@~4.0.0"], "the next wave has to judge the same running build");
    }

    /// <summary>A set written before requirements were recorded: the pair that runs together is known to work, and a
    /// later build of the same major serves it; another major does not.</summary>
    [Theory]
    [InlineData("4.1.0", true)]
    [InlineData("5.0.0", false)]
    public async Task ARunningBuildWithoutRecordedRequirements_IsServedByTheSameMajorOnly(string newAi, bool moves)
    {
        using var landing = Service();
        await Land(landing, Ai, "4.0.0");
        await Land(landing, OpenAi, "4.0.0");
        var before = await Proposed(landing);
        await Land(landing, Ai, newAi);
        await Land(landing, OpenAi, "6.0.0");

        await Propose(landing, Record("AI", Ai), Record("OpenAI", OpenAi, "AI@^6.0.0"));

        var set = Required(ModuleSetStore.Read(root).Proposed);
        set.Generations[OpenAi].Should().Be(before.Generations[OpenAi]);
        set.Generations[Ai].Should().Be(moves ? Landed()[Ai] : before.Generations[Ai]);
    }

    // ── a boot never loses a module ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ABootKeepsEveryModuleItHad()
    {
        using var landing = Service();
        foreach (var module in new[] { Ai, OpenAi, Mail })
            await Land(landing, module, "4.0.0");
        var before = await Proposed(landing);
        foreach (var module in new[] { Ai, OpenAi, Mail })
            await Land(landing, module, "5.0.0");
        var set = await Proposed(landing,
            Record("AI", Ai), Record("Notes", null, "AI@^4.0.0"), Record("OpenAI", OpenAi, "AI@^6.0.0"), Record("Mail", Mail));

        var booted = ModuleActivationBoot.ProjectOntoMeshSet(ModuleActivationSidecar.Read(root), set,
            onDeferred: (module, why) => throw new InvalidOperationException($"{module} left the boot: {why}"),
            landedDllExists: e => File.Exists(Path.Combine(root, "modules", Required(e.Directory), e.Name + ".dll")),
            onSetGenerationMissing: (module, why) => throw new InvalidOperationException($"{module}: {why}"));
        booted.Entries.Select(e => e.Name).Order(StringComparer.Ordinal).ToArray()
            .Should().Equal(before.Generations.Keys.Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>However long a module stays held, the clean-up keeps the generation it runs and its version stays
    /// known, although the landing records that stated it are retired; the hold still ends by itself.</summary>
    [Fact]
    public async Task AGenerationTheNewestSetNames_OutlivesEveryCleanUp()
    {
        using var landing = Service();
        foreach (var module in new[] { Ai, Chat, Mail })
            await Land(landing, module, "4.0.0");
        var held = (await Proposed(landing)).Generations[Chat];
        PackageManifest[] records = [Record("AI", Ai), Record("Chat", Chat, "AI@^4.9.0"), Record("Mail", Mail)];
        string Bytes(string generation) => Path.Combine(root, "modules", generation, Chat + ".dll");

        for (var wave = 1; wave <= 4; wave++)
        {
            await Land(landing, Chat, $"4.{wave}.0");
            await Land(landing, Mail, $"4.{wave}.0");
            var set = await Proposed(landing, records);
            set.Generations[Chat].Should().Be(held);
            ModuleSetStore.RecordAdoption(root, set, "replica");
            ModuleLandingService.CollectGarbage(root, log, TimeSpan.Zero, DateTime.UtcNow.AddYears(wave));
            File.Exists(Bytes(held)).Should().BeTrue($"the set names it after {wave} year(s) too");
            Required(Required(ModuleSetStore.Read(root).Proposed).Versions)[Chat.ToUpperInvariant()].Should().Be("4.0.0",
                "read back, a module's name is not case-sensitive");
        }
        Directory.GetDirectories(Path.Combine(root, "modules"), Mail + "@*").Length.Should().BeLessThan(5, "control: the clean-up does collect");
        ModuleActivationSidecar.ReadLandings(root, Chat).Should().NotContain(r => r.Directory == held, "control: its landing record is gone");
        var activation = await landing.GetActivation().Timeout(TestTimeouts.Convergence).Await(TestContext.Current.CancellationToken);
        ModuleActivationStatus.RunningVersion(Chat, activation, new Dictionary<string, string> { [Chat] = held }).Should().Be("4.0.0");

        await Land(landing, Ai, "4.9.0");
        (await Proposed(landing, records)).Generations.ToArray().Should().Equal(Landed().ToArray());
    }

    [Fact]
    public async Task WithoutAnyProposal_AHeldModuleKeepsTheGenerationItsLandingDisplaced()
    {
        // No set was ever proposed: boots load the activation record itself, so 4.0.0 is what runs.
        using var landing = Service();
        await Land(landing, Ai, "4.0.0");
        await Land(landing, OpenAi, "4.0.0");
        var running = Landed()[OpenAi];
        await Land(landing, OpenAi, "4.1.0");

        var set = await Proposed(landing, Record("AI", Ai), Record("OpenAI", OpenAi, "AI@^4.1.0"));
        set.Generations[OpenAi].Should().Be(running);
    }

    [Fact]
    public async Task WithoutAnyProposal_AHeldModuleThatRunsHere_IsNeverProposedAway()
    {
        using var landing = new ModuleLandingService(log, root)
        {
            LoadedGenerations = () => new Dictionary<string, string> { [OpenAi] = OpenAi + "@running" },
        };
        await Land(landing, Ai, "4.0.0");
        await Land(landing, OpenAi, "4.0.0");
        var records = new[] { Record("AI", Ai), Record("OpenAI", OpenAi, "AI@^4.1.0") };

        for (var wave = 0; wave < 3; wave++)
        {
            var act = () => Propose(landing, records);
            var fault = (await act.Should().ThrowAsync<ModuleSetRefusedException>()).Which;
            fault.Message.Should().Contain(OpenAi).And.Contain("would remove them");
            fault.Repeat.Should().Be(wave > 0, "a standing refusal is news once");
        }
        ModuleSetStore.Read(root).Proposed.Should().BeNull("the mesh stays on what it runs");
        log.Lines.Count(l => l.Level == LogLevel.Error).Should().Be(1);

        await Land(landing, Ai, "4.1.0");
        (await Proposed(landing, records)).Generations.ToArray().Should().Equal(Landed().ToArray());
    }

    [Fact]
    public async Task ASetThatCannotBeRead_IsNeverReplacedByOneThatHoldsAnythingBack()
    {
        using var landing = Service();
        await Land(landing, Ai, "4.0.0");
        await Land(landing, OpenAi, "4.0.0");
        await Proposed(landing);
        await Land(landing, OpenAi, "4.1.0");
        var file = Directory.GetFiles(ModuleSetStore.SetsDirectory(root), "*.proposed.json").Should().ContainSingle().Which;
        var intact = File.ReadAllText(file);
        File.WriteAllText(file, "{ not a set");
        var records = new[] { Record("AI", Ai), Record("OpenAI", OpenAi, "AI@^4.1.0") };

        var act = () => Propose(landing, records);
        (await act.Should().ThrowAsync<ModuleSetRefusedException>()).WithMessage("*could not be read*");

        File.WriteAllText(file, intact);
        await Propose(landing, records);
        Required(ModuleSetStore.Read(root).Proposed).Generations.Keys.Should().Contain(OpenAi);
    }

    // ── replicas agree ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ReplicasOnOneVolume_NameTheSameSet_WhateverOrderTheyReadTheRecordsIn()
    {
        using var first = Service();
        foreach (var module in new[] { Ai, OpenAi, Chat, Mail })
            await Land(first, module, "4.0.0");
        await Proposed(first);
        foreach (var module in new[] { Ai, OpenAi, Chat, Mail })
            await Land(first, module, "5.0.0");
        var records = new[]
        {
            Record("AI", Ai), Record("Notes", null, "AI@^4.0.0"), Record("OpenAI", OpenAi, "AI@^6.0.0"),
            Record("Chat", Chat, "OpenAI@>=4.0.0"), Record("Mail", Mail),
        };
        await Proposed(first, records);

        using var second = Service();
        (await Propose(second, [.. records.Reverse()])).Should().BeNull("a second replica derives the set that is proposed already");
        (await Propose(first, records)).Should().BeNull("and so does the first one, planning on its own result");
    }

    /// <summary>The promises over generated package graphs and versions, from fixed seeds.</summary>
    [Fact]
    public void OverGeneratedGraphs_EverySetIsConsistent_LosesNothing_AndIsStable()
    {
        var movedBesideAHold = 0;
        for (var seed = 0; seed < 4000; seed++)
        {
            var random = new Random(seed);
            var count = random.Next(3, 8);
            string Version() => $"{random.Next(1, 3)}.{random.Next(0, 3)}.0";
            string[] Requires(int self) =>
            [
                .. Enumerable.Range(0, count).Where(i => i != self && random.Next(3) == 0)
                    .Select(i => $"P{i}@{(random.Next(2) == 0 ? "^" : "~")}{Version()}"),
            ];
            var modules = Enumerable.Range(0, count).Where(_ => random.Next(4) != 0).ToHashSet();
            var versions = new Dictionary<string, string>();
            string Generation(int i, string at, string version)
            {
                versions[$"M{i}@{at}"] = version;
                return $"M{i}@{at}";
            }
            var ran = modules.Where(_ => random.Next(6) != 0)
                .ToImmutableSortedDictionary(i => $"M{i}", i => Generation(i, "old", Version()), StringComparer.OrdinalIgnoreCase);
            var newest = new ModuleSet(1, "x", ran, DateTime.UnixEpoch)
            {
                Requirements = ran.Keys.Where(_ => random.Next(4) != 0).ToImmutableSortedDictionary(
                    m => m, m => Requires(int.Parse(m[1..])).ToImmutableList(), StringComparer.OrdinalIgnoreCase),
            };
            var landed = new ModuleActivationList
            {
                Entries =
                [
                    .. modules.Order().Select(i =>
                    {
                        var generation = ran.TryGetValue($"M{i}", out var old) && random.Next(3) == 0
                            ? old : Generation(i, "new", Version());
                        return new ModuleActivationEntry
                        {
                            Name = $"M{i}", Directory = generation, Version = versions[generation], PackagePath = $"Plugins/P{i}",
                        };
                    }),
                ],
            };
            PackageManifest[] records =
                [.. Enumerable.Range(0, count).Select(i => Record($"P{i}", modules.Contains(i) ? $"M{i}" : null, Requires(i)))];

            ModuleSetPlan Plan(ModuleSet on, IReadOnlyList<PackageManifest> read) => ModuleSetPlan.Of(read, landed,
                ModuleDependencyFloor.UnmetOnLine(read, landed, null).AddRange(ModuleDependencyFloor.MissingOnLine(read, landed, null, _ => false)),
                on, null, (_, generation) => versions.GetValueOrDefault(generation), _ => false);

            var plan = Plan(newest, records);
            var set = plan.Generations;
            var because = $"seed {seed}";
            var wave = ModuleSetStore.GenerationsOf(landed);

            set.Keys.Should().Contain(ran.Keys, because + ": a boot keeps every module it had");
            foreach (var record in records)
            {
                var module = record.Module;
                var moves = module is not null && set.TryGetValue(module, out var next) && next != ran.GetValueOrDefault(module);
                var held = module is not null && plan.Held.Contains(module);
                if (moves)
                    foreach (var requirement in record.Requires)
                    {
                        var needed = "M" + PackageDependencyGraph.DependencyId(requirement)[1..];
                        if (!wave.ContainsKey(needed))
                            continue;
                        plan.Held.Should().NotContain(needed, $"{because}: {record.Id} moves and requires it");
                        ModuleDependencyFloor.Satisfies(PackageRequirement.RangeOf(requirement), versions[set[needed]])
                            .Should().BeTrue($"{because}: {record.Id} moves and requires {requirement}");
                    }
                // What stays: every requirement of the running build that the running set met is still met.
                var running = module is null ? record.Requires
                    : held && ran.ContainsKey(module)
                        ? wave[module] == ran[module] ? record.Requires : Required(newest.Requirements).GetValueOrDefault(module) ?? []
                        : [];
                foreach (var requirement in running)
                {
                    var needed = "M" + PackageDependencyGraph.DependencyId(requirement)[1..];
                    var range = PackageRequirement.RangeOf(requirement);
                    if (ran.TryGetValue(needed, out var old) && ModuleDependencyFloor.Satisfies(range, versions[old]) == true)
                        ModuleDependencyFloor.Satisfies(range, versions[set[needed]])
                            .Should().BeTrue($"{because}: {record.Id} keeps running and requires {requirement}");
                }
            }
            if (!plan.Held.IsEmpty && set.Any(g => ran.GetValueOrDefault(g.Key) != g.Value))
                movedBesideAHold++;

            Plan(newest, [.. records.Reverse()]).Generations.ToArray().Should().Equal(set.ToArray(), because + ": the order read decides nothing");
            Plan(newest with { Generations = set, Requirements = plan.RequirementsOf(records, landed, newest) }, records)
                .Generations.ToArray().Should().Equal(set.ToArray(), because + ": planning on its own result answers the same set");
        }
        movedBesideAHold.Should().BeGreaterThan(500, "the graphs must exercise a hold beside something that moves");
    }

    private sealed class Recorder : ILogger<ModuleLandingService>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> lines = new();
        public (LogLevel Level, string Message)[] Lines => [.. lines];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.Enqueue((logLevel, formatter(state, exception)));
    }
}
