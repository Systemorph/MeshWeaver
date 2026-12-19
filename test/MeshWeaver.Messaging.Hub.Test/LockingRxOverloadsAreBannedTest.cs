using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Reflection;
using System.Threading;
using MeshWeaver.Fixture;
using Xunit;

namespace MeshWeaver.Messaging.Hub.Test;

/// <summary>
/// 🚨 <b>The Rx overloads that take the process-wide <c>SystemClock</c> lock cannot be called from <c>src/</c>.</b>
/// MeshWeaver#9589, the follow-up to #5799 / #5388.
///
/// <para><b>The defect.</b> <c>StartWith(values)</c> and the <c>Merge</c> overloads over a pair or a list of
/// sources build on <c>ImmediateScheduler</c>'s recursive <c>Schedule</c>, which constructs an
/// <c>AsyncLockScheduler</c> per SUBSCRIPTION. Its <c>LocalScheduler</c> constructor registers under one static
/// <c>Monitor</c> (<c>System.Reactive.PlatformServices.SystemClock.Register</c>), so every subscription on every
/// thread of the process queues on the same lock. #5799 moved the hub's own paths to
/// <see cref="InlineRxOperators"/>; 242 calls elsewhere in <c>src/</c> (layout areas, the query and delete paths
/// of Mesh.Contract, Hosting, Graph, PluginCatalog, GitSync) still took it.</para>
///
/// <para><b>The fix.</b> Every one of those calls now uses <see cref="InlineRxOperators"/>, and
/// <c>Microsoft.CodeAnalysis.BannedApiAnalyzers</c> enforces <c>BannedSymbols.RxProcessWideLock.txt</c> over every
/// <c>src/</c> project (root <c>Directory.Build.props</c>). Under <c>TreatWarningsAsErrors</c> a new call is a
/// build error (RS0030), so the population cannot grow back.</para>
///
/// <para><b>What this class pins.</b> The ban is only as good as its LIST, and the list fails silently in two
/// ways: a mistyped documentation id bans nothing, and an overload missing from it stays callable. So
/// <see cref="TheBannedList_IsExactlyTheSchedulerFreeOverloadsThatTakeTheLock"/> MEASURES every scheduler-free
/// <c>StartWith</c>/<c>Merge</c> overload while another thread holds the lock, and requires the banned set to
/// equal the set that blocked — the overloads that do not block (the <c>Merge</c> of an observable of
/// observables) are the negative control, and they must stay callable. The analyzer also only reads a file
/// whose name has the <c>BannedSymbols.*.txt</c> shape; a differently named file is loaded as an additional file
/// and enforces nothing, which <see cref="TheBanIsWiredForEverySrcProject"/> checks.</para>
/// </summary>
[Collection(nameof(RxSystemClockLockHolders))]
public class LockingRxOverloadsAreBannedTest(ITestOutputHelper output)
{
    private const string BannedFile = "BannedSymbols.RxProcessWideLock.txt";

    private static readonly IObservable<int> A = Observable.Return(1);
    private static readonly IObservable<int> B = Observable.Return(2);

    /// <summary>
    /// Every scheduler-free <c>StartWith</c> and <c>Merge</c> overload of <see cref="Observable"/>, by documentation
    /// id, with a subscription of it. <see cref="EveryUnscheduledStartWithAndMergeOverload_IsCoveredHere"/> keeps
    /// this table complete against the Rx assembly the tests run on.
    /// </summary>
    private static readonly ImmutableArray<(string DocId, Func<IDisposable> Subscribe)> RxOverloads =
    [
        ("M:System.Reactive.Linq.Observable.StartWith``1(System.IObservable{``0},``0[])",
            () => A.StartWith(0).Subscribe()),
        ("M:System.Reactive.Linq.Observable.StartWith``1(System.IObservable{``0},System.Collections.Generic.IEnumerable{``0})",
            () => A.StartWith((IEnumerable<int>)[0]).Subscribe()),
        ("M:System.Reactive.Linq.Observable.Merge``1(System.IObservable{``0},System.IObservable{``0})",
            () => A.Merge(B).Subscribe()),
        ("M:System.Reactive.Linq.Observable.Merge``1(System.IObservable{``0}[])",
            () => Observable.Merge(A, B).Subscribe()),
        ("M:System.Reactive.Linq.Observable.Merge``1(System.Collections.Generic.IEnumerable{System.IObservable{``0}})",
            () => new List<IObservable<int>> { A, B }.Merge().Subscribe()),
        ("M:System.Reactive.Linq.Observable.Merge``1(System.Collections.Generic.IEnumerable{System.IObservable{``0}},System.Int32)",
            () => new List<IObservable<int>> { A, B }.Merge(1).Subscribe()),
        // The negative control: the Merge of an observable of observables does not schedule, so it must NOT
        // be banned — InlineRxOperators is built from it.
        ("M:System.Reactive.Linq.Observable.Merge``1(System.IObservable{System.IObservable{``0}})",
            () => Observable.Return(A).Merge().Subscribe()),
        ("M:System.Reactive.Linq.Observable.Merge``1(System.IObservable{System.IObservable{``0}},System.Int32)",
            () => Observable.Return(A).Merge(1).Subscribe()),
        ("M:System.Reactive.Linq.Observable.Merge``1(System.IObservable{System.Threading.Tasks.Task{``0}})",
            () => Observable.Return(System.Threading.Tasks.Task.FromResult(1)).Merge().Subscribe()),
    ];

    /// <summary>What the migrated call sites use instead — each must complete while the lock is held.</summary>
    private static readonly ImmutableArray<(string Name, Func<IDisposable> Subscribe)> Replacements =
    [
        ("StartWithInline(v)", () => A.StartWithInline(0).Subscribe()),
        ("a.MergeInline(b)", () => A.MergeInline(B).Subscribe()),
        ("InlineRxOperators.MergeInline(a, b, c)", () => InlineRxOperators.MergeInline(A, B, A).Subscribe()),
        ("sources.MergeInline()", () => new List<IObservable<int>> { A, B }.MergeInline().Subscribe()),
        ("sources.MergeBounded(maxConcurrent)", () => new List<IObservable<int>> { A, B }.MergeBounded(1).Subscribe()),
        ("Prepend(v)", () => A.Prepend(0).Subscribe()),
    ];

    [Fact]
    public void TheBannedList_IsExactlyTheSchedulerFreeOverloadsThatTakeTheLock()
    {
        var completed = CompletedWhileTheLockWasHeld(RxOverloads.Select(o => (o.DocId, o.Subscribe)).ToImmutableArray());
        var locking = RxOverloads.Select(o => o.DocId).Where(id => !completed.Contains(id)).ToImmutableSortedSet();
        var free = RxOverloads.Select(o => o.DocId).Where(completed.Contains).ToImmutableSortedSet();
        output.WriteLine($"locking: {string.Join(" | ", locking)}");
        output.WriteLine($"free:    {string.Join(" | ", free)}");

        free.Should().NotBeEmpty(
            "the Merge of an observable of observables does not schedule; if it blocked too, the hold measured nothing");
        locking.Should().NotBeEmpty("StartWith is the measured offender (#5799); if nothing blocked, the hold did not take effect");
        string.Join("\n", BannedIds()).Should().Be(string.Join("\n", locking),
            "the ban must cover every overload that takes Rx's process-wide lock, and only those");
    }

    [Fact]
    public void EveryReplacement_CompletesWhileTheLockIsHeld()
    {
        // The control rides in the SAME hold: the operator the replacements stand in for must block.
        const string control = "control: Rx StartWith(v)";
        var completed = CompletedWhileTheLockWasHeld(
            Replacements.Add((control, () => A.StartWith(0).Subscribe())));
        completed.Should().NotContain(control, "Rx's StartWith needs the held lock; if it completed, the hold proves nothing");
        foreach (var (name, _) in Replacements)
            completed.Should().Contain(name, $"{name} replaces a banned overload and must not need Rx's process-wide lock");
    }

    [Fact]
    public void EveryBannedLine_NamesARealRxOverload()
    {
        // A mistyped documentation id bans nothing, and the analyzer says nothing about it.
        var known = UnscheduledStartWithAndMergeOverloads().Select(DocId).ToImmutableHashSet();
        foreach (var id in BannedIds())
            known.Should().Contain(id, $"'{id}' in {BannedFile} must name a real System.Reactive overload");
    }

    [Fact]
    public void EveryUnscheduledStartWithAndMergeOverload_IsCoveredHere()
    {
        // An Rx upgrade that adds an overload must be measured, not assumed free.
        var covered = RxOverloads.Select(o => o.DocId).ToImmutableHashSet();
        foreach (var id in UnscheduledStartWithAndMergeOverloads().Select(DocId))
            covered.Should().Contain(id, $"{id} must be measured by {nameof(TheBannedList_IsExactlyTheSchedulerFreeOverloadsThatTakeTheLock)}");
    }

    [Fact]
    public void TheBanIsWiredForEverySrcProject()
    {
        // The analyzer reads only files named BannedSymbols.txt or BannedSymbols.*.txt. A file named otherwise is
        // handed to the compiler as an additional file and bans nothing — measured while this change was made.
        BannedFile.Should().StartWith("BannedSymbols.").And.EndWith(".txt");
        File.Exists(RepoPaths.Combine(BannedFile)).Should().BeTrue($"{BannedFile} sits at the repository root");

        var props = File.ReadAllText(RepoPaths.Combine("Directory.Build.props"));
        props.Should().Contain("<PackageReference Include=\"Microsoft.CodeAnalysis.BannedApiAnalyzers\" PrivateAssets=\"all\" />");
        props.Should().Contain($"<AdditionalFiles Include=\"$(MSBuildThisFileDirectory){BannedFile}\"");
        props.Should().Contain("StartsWith('src/')", "the ban is scoped to src/ projects");
        props.Should().Contain("<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", "RS0030 is a warning; only this makes it stop a build");
    }

    private static ImmutableSortedSet<string> BannedIds() =>
        File.ReadAllLines(RepoPaths.Combine(BannedFile))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal))
            .Select(line => line.Split(';', 2)[0].Trim())
            .ToImmutableSortedSet();

    private static IEnumerable<MethodInfo> UnscheduledStartWithAndMergeOverloads() =>
        typeof(Observable).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name is "StartWith" or "Merge")
            .Where(m => m.GetParameters().All(p => p.ParameterType != typeof(System.Reactive.Concurrency.IScheduler)));

    /// <summary>The documentation id of a method of <see cref="Observable"/>, as BannedSymbols.txt spells it.</summary>
    private static string DocId(MethodInfo method)
    {
        static string Type(Type t)
        {
            if (t.IsGenericMethodParameter)
                return "``" + t.GenericParameterPosition;
            if (t.IsArray)
                return Type(t.GetElementType()!) + "[]";
            if (t.IsGenericType)
            {
                var definition = t.GetGenericTypeDefinition().FullName!;
                return definition[..definition.IndexOf('`')] + "{" + string.Join(",", t.GetGenericArguments().Select(Type)) + "}";
            }
            return t.FullName!;
        }

        return $"M:{method.DeclaringType!.FullName}.{method.Name}``{method.GetGenericArguments().Length}"
               + $"({string.Join(",", method.GetParameters().Select(p => Type(p.ParameterType)))})";
    }

    /// <summary>
    /// Holds Rx's <c>SystemClock</c> registration lock on a dedicated thread, subscribes every case on its own
    /// thread, and returns the names of the cases that completed while the lock was still held. Released in a
    /// <c>finally</c>, so a blocked case finishes once the hold ends.
    /// </summary>
    private ImmutableHashSet<string> CompletedWhileTheLockWasHeld(ImmutableArray<(string Name, Func<IDisposable> Subscribe)> cases)
    {
        // Warm every case first, outside the hold. One-time initialisation is not the subject, and it would
        // confound it: a cold Rx type whose static constructor builds a LocalScheduler singleton (DefaultScheduler)
        // registers under the very lock held below, and every thread touching that type then waits on its
        // class-initialisation lock — measured: a cold run reported the scheduler-free Merge as blocking.
        foreach (var (_, subscribe) in cases)
            subscribe().Dispose();

        var gate = SystemClockRegistrationLock();
        // Volatile flags polled under bounded SpinWaits, released in a `finally` (Doc/Architecture/RemovingHandWovenGates).
        var holding = 0;
        var release = 0;
        var holder = new Thread(() =>
        {
            lock (gate)
            {
                Volatile.Write(ref holding, 1);
                SpinWait.SpinUntil(() => Volatile.Read(ref release) == 1, TimeSpan.FromSeconds(60));
            }
        }) { IsBackground = true, Name = "rx-systemclock-holder" };
        holder.Start();
        var done = new int[cases.Length];
        try
        {
            SpinWait.SpinUntil(() => Volatile.Read(ref holding) == 1, TimeSpan.FromSeconds(20)).Should().BeTrue("the holder took the lock");
            var probes = cases.Select((c, i) => new Thread(() =>
            {
                c.Subscribe().Dispose();
                Volatile.Write(ref done[i], 1);
            }) { IsBackground = true, Name = "rx-overload-probe" }).ToImmutableArray();
            foreach (var probe in probes)
                probe.Start();

            // End the hold as soon as the outcome is KNOWN, not after a fixed wait: every probe has either
            // completed or is parked in WaitSleepJoin (on the held monitor — every case was warmed above, so no
            // class initialiser or JIT is left to wait on), steadily for 100 ms. While the hold lasts, any other
            // code in the process that builds a LocalScheduler stalls, so it must be as short as the answer allows.
            // Five seconds is only the ceiling for a loaded runner.
            var settledSince = (DateTime?)null;
            SpinWait.SpinUntil(() =>
            {
                var settled = probes.Select((thread, i) => Volatile.Read(ref done[i]) == 1
                        || (thread.ThreadState & ThreadState.WaitSleepJoin) != 0)
                    .All(x => x);
                if (!settled)
                {
                    settledSince = null;
                    return false;
                }

                settledSince ??= DateTime.UtcNow;
                return DateTime.UtcNow - settledSince.Value >= TimeSpan.FromMilliseconds(100);
            }, TimeSpan.FromSeconds(5));
            return cases.Where((_, i) => Volatile.Read(ref done[i]) == 1).Select(c => c.Name).ToImmutableHashSet();
        }
        finally
        {
            Volatile.Write(ref release, 1);
            holder.Join(TimeSpan.FromSeconds(20));
            // Worded off what the bounded wait OBSERVED, never assumed (MeshWeaver#9686): the wait can time out
            // with a probe still parked, and the line must then say so rather than report a release that did
            // not happen. Not an assertion — a throw from this finally would mask the test's own failure.
            SpinWait.SpinUntil(() => Enumerable.Range(0, done.Length).All(i => Volatile.Read(ref done[i]) == 1), TimeSpan.FromSeconds(20));
            var unfinished = cases.Where((_, i) => Volatile.Read(ref done[i]) == 0).Select(c => c.Name).ToImmutableArray();
            output.WriteLine(unfinished.IsEmpty
                ? $"{cases.Length} case(s) probed; every blocked one finished after the release"
                : $"{cases.Length} case(s) probed; {unfinished.Length} still unfinished 20 s after the release: {string.Join(" | ", unfinished)}");
        }
    }

    /// <summary>The lock <c>SystemClock.Register</c> takes: its static set of registered schedulers.</summary>
    private static object SystemClockRegistrationLock()
    {
        var systemClock = typeof(Observable).Assembly.GetType("System.Reactive.PlatformServices.SystemClock", throwOnError: true)!;
        var set = systemClock.GetField("SystemClockChanged", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?.GetValue(null);
        set.Should().NotBeNull("System.Reactive's SystemClock keeps its registrations in a static SystemClockChanged set");
        return set!;
    }
}

/// <summary>
/// Tests that HOLD Rx's process-wide <c>SystemClock</c> registration lock. While a hold lasts, every other
/// subscription in the process that builds a <c>LocalScheduler</c> stalls, so these never run beside other tests.
/// </summary>
[CollectionDefinition(nameof(RxSystemClockLockHolders), DisableParallelization = true)]
public sealed class RxSystemClockLockHolders;
