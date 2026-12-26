using System.Collections.Immutable;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// Remembers which module-set refusals and hold-backs a landing service has already reported, so a
/// standing refusal is logged ONCE per change and at Debug on every wave after that.
///
/// <para>🚨 <b>Why this exists (MeshWeaver#6192, measured 2026-12-19).</b> A replica held on an older
/// platform cannot load the dependency build a newer package requires, so every landing wave refuses
/// the set: <c>[ModuleSet] NOT proposing the landed module set: '{pkg}' requires …@^…</c>. The refusal
/// is correct and stays until the platform rolls — but it was logged on every wave on every replica,
/// at least 2,700 lines a day on the company instance's three pods, burying everything else in the
/// error stream. The FACT (which package requires what, against which loaded build, on which platform)
/// changes rarely; only a change is news.</para>
///
/// <para><b>The key</b> is the refusal's own sentence (<see cref="UnmetDependencyFloor.Describe"/>
/// names both packages and both versions) plus the platform identity the replica runs. A refusal
/// whose dependent, requirement, loaded build or platform moved is a new key and is reported at the
/// original level again. A pass that judged the dependent and no longer finds the fact retires it,
/// so a refusal that cleared and later returns is reported again too.</para>
///
/// <para>An INSTANCE owned by the landing service (its lifetime is the mesh's; no static state).</para>
/// </summary>
internal sealed class ModuleSetRefusalLogMemo
{
    /// <summary>The family of the whole-set refusal (a running module would be lost).</summary>
    public const string Refusal = "refusal";

    /// <summary>The family of what an unmet requirement holds back, and why.</summary>
    public const string HoldBack = "hold-back";

    private readonly object gate = new();

    /// <summary>Per family: every reported key and the dependent package it speaks about.</summary>
    private ImmutableDictionary<string, ImmutableDictionary<string, string>> reported =
        ImmutableDictionary<string, ImmutableDictionary<string, string>>.Empty;

    /// <summary>
    /// Adds <paramref name="facts"/> to what the family has reported and answers which keys are news.
    /// A key stays reported until a pass that JUDGED its dependent no longer finds it
    /// (<see cref="Retire"/>).
    /// </summary>
    /// <param name="family">The family (<see cref="Refusal"/> or <see cref="HoldBack"/>).</param>
    /// <param name="facts">This pass's facts: the key and the dependent package it speaks about.</param>
    /// <returns>The keys that are news.</returns>
    public ImmutableHashSet<string> Advance(string family, IEnumerable<(string Key, string Dependent)> facts)
    {
        lock (gate)
        {
            var previous = reported.GetValueOrDefault(family) ?? ImmutableDictionary<string, string>.Empty;
            var news = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
            var next = previous;
            foreach (var (key, dependent) in facts)
            {
                if (next.ContainsKey(key))
                    continue;
                news.Add(key);
                next = next.SetItem(key, dependent);
            }
            if (!ReferenceEquals(next, previous))
                reported = reported.SetItem(family, next);
            return news.ToImmutable();
        }
    }

    /// <summary>
    /// Forgets the family's keys about a dependent THIS pass judged (<paramref name="judgedDependents"/>)
    /// that the pass no longer found standing (<paramref name="standing"/>): that refusal cleared, so
    /// its return is news again. 🚨 Only JUDGED dependents retire — two lanes judge slightly different
    /// record sets (with and without the selection about to install; an eventually consistent record
    /// read), and a lane that did not judge a dependent says nothing about whether its refusal still
    /// stands. Clearing the whole family there re-armed the Error on every other wave.
    /// </summary>
    /// <param name="family">The family.</param>
    /// <param name="judgedDependents">The package ids whose records this pass judged.</param>
    /// <param name="standing">The family's keys this pass found standing.</param>
    public void Retire(string family, IReadOnlySet<string> judgedDependents, IReadOnlySet<string> standing)
    {
        lock (gate)
        {
            if (!reported.TryGetValue(family, out var previous))
                return;
            var next = previous.RemoveRange(previous
                .Where(kv => judgedDependents.Contains(kv.Value) && !standing.Contains(kv.Key))
                .Select(kv => kv.Key));
            reported = next.IsEmpty ? reported.Remove(family) : reported.SetItem(family, next);
        }
    }

    /// <summary>The level a line is logged at: <paramref name="first"/> when it is news, Debug when the
    /// same fact was already reported.</summary>
    /// <param name="isNews">Whether the key was in <see cref="Advance"/>'s answer.</param>
    /// <param name="first">The level the first report carries.</param>
    public static LogLevel LevelFor(bool isNews, LogLevel first) => isNews ? first : LogLevel.Debug;

    /// <summary>The key of one fact: its sentence and the platform it was judged on.</summary>
    /// <param name="sentence">The fact's sentence.</param>
    /// <param name="platform">The platform identity, or null when unknown.</param>
    public static string Key(string sentence, string? platform) => $"{platform ?? "(no platform)"}|{sentence}";
}

/// <summary>
/// The fault a module-set proposal answers with when no set can be named without taking
/// away a module that runs (MeshWeaver#9295; before it, whenever a declared dependency floor was unmet). <see cref="Repeat"/> says whether this exact refusal was already reported
/// by an earlier wave, so a caller that logs the fault logs it once per change and at Debug after
/// (<see cref="LevelFor"/>), matching the landing service's own refusal line (MeshWeaver#6192).
/// </summary>
public sealed class ModuleSetRefusedException : InvalidOperationException
{
    /// <summary>Creates the fault.</summary>
    /// <param name="message">The refusal, naming every unmet floor.</param>
    /// <param name="repeat">True when every refusal in it was already reported by an earlier wave.</param>
    public ModuleSetRefusedException(string message, bool repeat) : base(message) => Repeat = repeat;

    /// <summary>True when every refusal in it was already reported by an earlier wave.</summary>
    public bool Repeat { get; }

    /// <summary>The level a caller logs a proposal fault at: Debug for a repeated refusal,
    /// <paramref name="level"/> for anything else (a first refusal, an unreadable record, …).</summary>
    /// <param name="exception">The fault.</param>
    /// <param name="level">The level a fault that is news carries.</param>
    public static LogLevel LevelFor(Exception exception, LogLevel level)
        => exception is ModuleSetRefusedException { Repeat: true } ? LogLevel.Debug : level;
}
