using System.Reactive.Concurrency;
using System.Reactive.Linq;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace MeshWeaver.Hosting.Orleans;

/// <summary>What one question round concluded about a refused address.</summary>
internal enum UnservedAddressVerdict
{
    /// <summary>Not every member process answered, or the membership moved: nothing may be concluded.</summary>
    Undecided,

    /// <summary>Exactly one member process hosts the address: only its directory entry is lost.</summary>
    Hosted,

    /// <summary>Every member process answered that it does not host the address.</summary>
    Gone,
}

/// <summary>Why a round could not decide about an address. Counted in the one warning about it.</summary>
internal enum UndecidedReason
{
    /// <summary>A member was not reachable, or did not answer within the time it has.</summary>
    NoAnswer,

    /// <summary>A member runs a build without the question, so it was not asked (#10454).</summary>
    QuestionNotKnown,

    /// <summary>A member answered with an error.</summary>
    AnsweredWithError,

    /// <summary>A process is still joining.</summary>
    Joining,

    /// <summary>The membership changed while the question was out.</summary>
    MembershipMoved,

    /// <summary>The membership table could not be read, or named no member.</summary>
    MembershipUnreadable,

    /// <summary>Two processes host the address.</summary>
    HostedTwice,
}

/// <summary>
/// A member did not publish that its build has the question, so nothing was sent to it: during a rolling
/// update the previous build cannot decode it (#10454).
/// </summary>
/// <param name="silo">The member.</param>
internal sealed class QuestionNotKnownException(SiloAddress silo)
    : Exception($"{silo} did not publish that its build has this question, so it was not asked.");

/// <summary>The cluster membership as one question round saw it.</summary>
/// <param name="Version">The membership version. A different version is a different membership.</param>
/// <param name="Members">The processes that may host an address: every member that is not dead.</param>
/// <param name="Joining">Whether a process is still joining, so it may host an address without answering yet.</param>
internal sealed record MembershipView(long Version, IReadOnlyList<SiloAddress> Members, bool Joining);

/// <summary>The times the audit runs on. Registered in the container only by a test that shortens them.</summary>
internal sealed record UnservedAddressAuditOptions
{
    /// <summary>
    /// How long an address must have been refused before it is asked about. It covers the ordinary gap
    /// of a claim that is still landing (200 to 400 ms measured in #7842).
    /// </summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The shortest time between two question rounds of one router.</summary>
    public TimeSpan RoundInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Each round starts up to this much later, at random, so that routers do not ask together.</summary>
    public TimeSpan MaxOffset { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long one process has to answer before it counts as not having answered.</summary>
    public TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Test seam: hears every verdict, so that a test can tell "asked and left alone" from "never asked".
    /// </summary>
    public Action<string, UnservedAddressVerdict>? OnVerdict { get; init; }
}

/// <summary>
/// 🚨 Decides whether an address whose deliveries keep being refused is GONE, by asking every member
/// process whether it hosts the address (#10443).
///
/// <para><b>Why somebody has to ask.</b> The refusal of an address whose process stopped looks exactly
/// like the refusal of a live hub whose directory entry is lost: the release tombstone is in the memory
/// of one process, and it is lost with that process or after its lifetime. So the refusal was transient
/// for ever, and an owner kept pushing every change to a process that no longer existed. Membership
/// alone cannot decide it, because a pod-hub address does not name its process. A time limit alone
/// cannot either: a live hub was once refused for almost two hours (#8891).</para>
///
/// <para><b>What it concludes.</b> The local route table of a process is the authority for what that
/// process hosts. All members answer "no" on an unchanged membership: the address is gone, and every
/// sender refused since the last round is told so terminally. Exactly one answers "yes": the hub is
/// alive, and its process asserts its claim again. Anything else is undecided, and the refusal stays
/// transient: a process that does not answer, that runs a build without the question, or that is still
/// joining, and a membership that changed while the question was out.</para>
///
/// <para><b>What it costs.</b> One round at a time per router, and at most one per
/// <see cref="UnservedAddressAuditOptions.RoundInterval"/>. A round makes ONE call to each member with
/// up to <see cref="MaxAddressesPerRound"/> addresses, whatever number of deliveries was refused.
/// Nothing runs while nothing is refused.</para>
///
/// <para><b>What an operator sees.</b> A single undecided round is ordinary and is logged at Debug. An
/// address undecided for longer than <see cref="LongUndecided"/> is reported by one Warning per router and
/// <see cref="WarningInterval"/>, with counts and reasons (#10448).</para>
///
/// <para>No verdict is kept. A gone address that is claimed again later is delivered to, and an address
/// that was delivered to while its round was running (<see cref="Served"/>) is not reported gone.</para>
/// </summary>
/// <param name="readMembership">Reads the CURRENT membership, not a cached one.</param>
/// <param name="askHosted">Asks one process which of the addresses it hosts.</param>
/// <param name="reassertClaims">Asks one process to assert its claim on addresses it hosts.</param>
/// <param name="options">The times.</param>
/// <param name="logger">Logger.</param>
/// <param name="scheduler">Clock and timer.</param>
/// <param name="offset">Test seam: a number from 0 up to 1 that places a round inside the offset.</param>
internal sealed class UnservedAddressAudit(
    Func<IObservable<MembershipView>> readMembership,
    Func<SiloAddress, string[], IObservable<string[]>> askHosted,
    Func<SiloAddress, string[], IObservable<System.Reactive.Unit>> reassertClaims,
    UnservedAddressAuditOptions options,
    ILogger logger,
    IScheduler? scheduler = null,
    Func<double>? offset = null)
{
    /// <summary>How many addresses one round asks about. The rest waits for the next round.</summary>
    internal const int MaxAddressesPerRound = 500;

    /// <summary>How many refused senders are remembered per address until the round concludes.</summary>
    internal const int MaxSendersPerAddress = 100;

    /// <summary>Past this many addresses, those not refused for an hour are forgotten.</summary>
    internal const int SweepThreshold = 512;

    /// <summary>
    /// The most addresses ever tracked: ten rounds' worth. Past it a further address is not recorded, so
    /// its refusals stay transient, and it is taken up by a later refusal once there is room.
    /// </summary>
    internal const int MaxAddresses = 10 * MaxAddressesPerRound;

    /// <summary>The most senders remembered over all addresses. A sender not remembered learns the
    /// verdict from a later refusal.</summary>
    internal const int MaxSenders = 20_000;

    /// <summary>
    /// How long an address must have been undecided, without a verdict and without a pause of the same
    /// length, before it is reported. One step of a rollout is shorter, and so is the longest time between
    /// two questions about one address: a full table (<see cref="MaxAddresses"/>) takes ten rounds, under
    /// ten minutes with every offset and timeout used up.
    /// </summary>
    internal static readonly TimeSpan LongUndecided = TimeSpan.FromMinutes(15);

    /// <summary>The shortest time between two warnings about undecided addresses.</summary>
    internal static readonly TimeSpan WarningInterval = TimeSpan.FromHours(1);

    private static readonly TimeSpan ForgetAfter = TimeSpan.FromHours(1);

    private sealed class Entry(DateTimeOffset now)
    {
        public DateTimeOffset FirstRefused { get; } = now;
        public DateTimeOffset LastRefused { get; set; } = now;
        public bool Due { get; set; }
        public DateTimeOffset LastAsked { get; set; } = DateTimeOffset.MinValue;
        public bool ReportedTwice { get; set; }
        public (DateTimeOffset Since, DateTimeOffset Last, UndecidedReason Reason)? Undecided { get; private set; }

        public void StaysUndecided(DateTimeOffset now, UndecidedReason reason) =>
            Undecided = (Undecided is { } u && now - u.Last <= LongUndecided ? u.Since : now, now, reason);

        public void Decided() => Undecided = null;

        public bool IsLongUndecided(DateTimeOffset now) =>
            Undecided is { } u && now - u.Last <= LongUndecided && now - u.Since >= LongUndecided;
        public Dictionary<string, Action> TellGone { get; } = new(StringComparer.Ordinal);
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly IScheduler clock = scheduler ?? Scheduler.Default;
    private readonly Func<double> nextOffset = offset ?? Random.Shared.NextDouble;
    private DateTimeOffset? lastRoundEnded;
    private DateTimeOffset? lastWarned;
    private DateTimeOffset nextSweep = DateTimeOffset.MinValue;
    private int rememberedSenders;
    private bool roundOwed;

    /// <summary>How many addresses are tracked. For tests.</summary>
    internal int Tracked
    {
        get
        {
            lock (gate)
                return entries.Count;
        }
    }

    /// <summary>
    /// Records one transient refusal of <paramref name="address"/>.
    /// </summary>
    /// <param name="address">The refused address.</param>
    /// <param name="sender">Who was refused, or null when that sender may not be answered.</param>
    /// <param name="tellGone">Builds what tells that sender that the address is gone. Called only when the
    /// sender is remembered; what it builds runs only on that verdict.</param>
    /// <returns>
    /// The question round this refusal makes due, for the caller to subscribe to and to own, or null
    /// when none is due or one is already owed.
    /// </returns>
    public IObservable<System.Reactive.Unit>? Refused(string address, string? sender, Func<Action> tellGone)
    {
        lock (gate)
        {
            var now = clock.Now;
            if (!entries.TryGetValue(address, out var entry))
            {
                SweepIfCrowded(now);
                if (entries.Count >= MaxAddresses)
                    return null;
                entries[address] = entry = new Entry(now);
            }
            entry.LastRefused = now;
            if (now - entry.FirstRefused < options.Grace)
                return null;
            entry.Due = true;
            if (sender is not null
                && !entry.TellGone.ContainsKey(sender)
                && entry.TellGone.Count < MaxSendersPerAddress
                && rememberedSenders < MaxSenders)
            {
                entry.TellGone.Add(sender, tellGone());
                rememberedSenders++;
            }
            return OweRound(now);
        }
    }

    /// <summary>The address was delivered to: whatever was held against it no longer counts.</summary>
    /// <param name="address">The delivered address.</param>
    public void Served(string address)
    {
        lock (gate)
            if (entries.Remove(address, out var entry))
                rememberedSenders -= entry.TellGone.Count;
    }

    /// <summary>
    /// The caller cannot run the round it was handed (the process is stopping). Nothing is asked.
    /// </summary>
    public void RoundAbandoned()
    {
        lock (gate)
            roundOwed = false;
    }

    private IObservable<System.Reactive.Unit>? OweRound(DateTimeOffset now)
    {
        if (roundOwed)
            return null;
        roundOwed = true;
        var wait = lastRoundEnded is { } ended ? ended + options.RoundInterval - now : TimeSpan.Zero;
        if (wait < TimeSpan.Zero)
            wait = TimeSpan.Zero;
        wait += options.MaxOffset * nextOffset();
        return Observable.Timer(wait, clock).SelectMany(_ => Round());
    }

    private IObservable<System.Reactive.Unit> Round() => Observable.Defer(() =>
    {
        KeyValuePair<string, Entry>[] asked;
        lock (gate)
        {
            // Longest unasked first: addresses refused again before every round must not keep the others out.
            asked = entries.Where(e => e.Value.Due).OrderBy(e => e.Value.LastAsked)
                .Take(MaxAddressesPerRound).ToArray();
            foreach (var (_, entry) in asked)
                entry.LastAsked = clock.Now;
        }
        var addresses = asked.Select(a => a.Key).ToArray();
        return (asked.Length == 0
                ? Observable.Empty<RoundAnswers>()
                : Ask(addresses))
            .Catch<RoundAnswers, Exception>(ex =>
            {
                logger.LogDebug(ex, "[ROUTE] The question about {Count} refused address(es) could not be asked",
                    addresses.Length);
                return Observable.Return(RoundAnswers.None(UndecidedReason.MembershipUnreadable));
            })
            .SelectMany(answers => Conclude(asked, answers))
            // A fault ends THIS round and nothing else, so exactly one NextRound follows every round and
            // two can never run side by side.
            .Catch<System.Reactive.Unit, Exception>(ex =>
            {
                logger.LogWarning(ex, "[ROUTE] A question round about {Count} refused address(es) failed; the next one "
                                      + "asks again", addresses.Length);
                return Observable.Empty<System.Reactive.Unit>();
            })
            .Concat(Observable.Defer(NextRound));
    });

    /// <summary>
    /// Ends this round and, when addresses are still due (more than one round holds, or refused while
    /// this one ran), waits for the next.
    /// </summary>
    private IObservable<System.Reactive.Unit> NextRound()
    {
        lock (gate)
        {
            var now = clock.Now;
            lastRoundEnded = now;
            roundOwed = false;
            return (entries.Values.Any(e => e.Due) ? OweRound(now) : null)
                   ?? Observable.Empty<System.Reactive.Unit>();
        }
    }

    /// <summary>The answers of one round.</summary>
    /// <param name="Gap">Why the answers are not complete, or null when every member answered and the
    /// membership did not move meanwhile.</param>
    /// <param name="Hosts">Which processes host which address.</param>
    private sealed record RoundAnswers(UndecidedReason? Gap, ILookup<string, SiloAddress> Hosts)
    {
        public static RoundAnswers None(UndecidedReason gap) =>
            new(gap, Array.Empty<(string Address, SiloAddress Silo)>().ToLookup(h => h.Address, h => h.Silo));
    }

    /// <summary>One process's answer: the addresses it hosts, or why it gave none.</summary>
    private sealed record MemberAnswer(SiloAddress Silo, string[] Hosted, UndecidedReason? Gap);

    private IObservable<RoundAnswers> Ask(string[] addresses) =>
        readMembership().Take(1).SelectMany(before =>
            before.Joining || before.Members.Count == 0
                ? Observable.Return(RoundAnswers.None(
                    before.Joining ? UndecidedReason.Joining : UndecidedReason.MembershipUnreadable))
                : before.Members.ToObservable()
                    .SelectMany(silo => AskOne(silo, addresses))
                    .ToArray()
                    .SelectMany(answers => readMembership().Take(1).Select(after => new RoundAnswers(
                        GapOf(before, after, answers),
                        answers.SelectMany(a => a.Hosted.Select(address => (Address: address, a.Silo)))
                            .ToLookup(h => h.Address, h => h.Silo)))));

    /// <summary>
    /// What keeps these answers from being complete. A member's own failure comes first: a membership
    /// that moves explains one round, a member that never answers explains all of them.
    /// </summary>
    private static UndecidedReason? GapOf(MembershipView before, MembershipView after, MemberAnswer[] answers) =>
        answers.Any(a => a.Gap == UndecidedReason.QuestionNotKnown) ? UndecidedReason.QuestionNotKnown
        : answers.Any(a => a.Gap == UndecidedReason.AnsweredWithError) ? UndecidedReason.AnsweredWithError
        : answers.Any(a => a.Gap is not null) || answers.Length != before.Members.Count ? UndecidedReason.NoAnswer
        : after.Joining ? UndecidedReason.Joining
        : after.Version != before.Version ? UndecidedReason.MembershipMoved
        : null;

    private IObservable<MemberAnswer> AskOne(SiloAddress silo, string[] addresses) =>
        Observable.Defer(() => askHosted(silo, addresses))
            .Take(1)
            .Select(hosted => new MemberAnswer(silo, hosted, null))
            .Timeout(options.AnswerTimeout, clock)
            .Catch<MemberAnswer, Exception>(ex =>
            {
                // Stopped, unreachable, or a build without the question. It may host the address, so the
                // round concludes nothing from its silence.
                logger.LogDebug(ex, "[ROUTE] {Silo} did not say which refused addresses it hosts", silo);
                return Observable.Return(new MemberAnswer(silo, [], ex switch
                {
                    QuestionNotKnownException => UndecidedReason.QuestionNotKnown,
                    TimeoutException or OrleansMessageRejectionException or OperationCanceledException =>
                        UndecidedReason.NoAnswer,
                    _ => UndecidedReason.AnsweredWithError,
                }));
            })
            .DefaultIfEmpty(new MemberAnswer(silo, [], UndecidedReason.NoAnswer));

    private static UnservedAddressVerdict Judge(string address, RoundAnswers answers) =>
        answers.Gap is not null ? UnservedAddressVerdict.Undecided
        : answers.Hosts[address].Count() switch
        {
            0 => UnservedAddressVerdict.Gone,
            1 => UnservedAddressVerdict.Hosted,
            _ => UnservedAddressVerdict.Undecided,
        };

    private IObservable<System.Reactive.Unit> Conclude(KeyValuePair<string, Entry>[] asked, RoundAnswers answers)
    {
        var gone = new List<(string Address, Entry Entry, Action[] Tell)>();
        var hosted = new List<(SiloAddress Silo, string Address)>();
        var twice = new List<string>();
        var verdicts = new List<(string Address, UnservedAddressVerdict Verdict)>();
        string? longUndecided = null;
        var longUndecidedCount = 0;
        lock (gate)
        {
            var now = clock.Now;
            foreach (var (address, entry) in asked)
            {
                // Delivered to while the question was out: it is served, whatever the answers say.
                if (!entries.TryGetValue(address, out var current) || !ReferenceEquals(current, entry))
                    continue;
                entry.Due = false;
                var verdict = Judge(address, answers);
                verdicts.Add((address, verdict));
                switch (verdict)
                {
                    case UnservedAddressVerdict.Gone:
                        entry.Decided();
                        gone.Add((address, entry, entry.TellGone.Values.ToArray()));
                        break;
                    case UnservedAddressVerdict.Hosted:
                        entry.Decided();
                        hosted.Add((answers.Hosts[address].Single(), address));
                        break;
                    default:
                        var hosts = answers.Hosts[address].Count();
                        entry.StaysUndecided(now, hosts > 1 || answers.Gap is not { } gap
                            ? UndecidedReason.HostedTwice
                            : gap);
                        if (hosts > 1 && !entry.ReportedTwice)
                        {
                            entry.ReportedTwice = true;
                            twice.Add(address);
                        }
                        break;
                }
                rememberedSenders -= entry.TellGone.Count;
                entry.TellGone.Clear();
            }
            if ((lastWarned is not { } warned || now - warned >= WarningInterval)
                && asked.Any(a => a.Value.IsLongUndecided(now)))
            {
                lastWarned = now;
                var waiting = entries.Values.Where(e => e.IsLongUndecided(now)).ToArray();
                longUndecidedCount = waiting.Length;
                longUndecided = string.Join("; ", waiting.GroupBy(e => e.Undecided?.Reason)
                    .OrderByDescending(g => g.Count())
                    .Select(g => $"{g.Count()} because {Describe(g.Key)}"));
            }
        }

        if (options.OnVerdict is { } hear)
            foreach (var (address, verdict) in verdicts)
                hear(address, verdict);
        foreach (var address in twice)
            logger.LogWarning(
                "[ROUTE] {Address} is refused although {Silos} BOTH host it. Two processes must never host one "
                + "address, so neither claim is touched and its refusals stay transient (#10443).",
                address, string.Join(" and ", answers.Hosts[address]));
        if (longUndecidedCount > 0)
            logger.LogWarning(
                "[ROUTE] {Count} refused address(es) have stayed undecided for {Minutes} minutes or longer: {Reasons}. "
                + "Their refusals stay transient, so their senders keep sending. Repeated at most once an hour (#10448).",
                longUndecidedCount, (int)LongUndecided.TotalMinutes, longUndecided);
        if (hosted.Count > 0)
            logger.LogInformation(
                "[ROUTE] {Count} refused address(es) are hosted by a running process that lost their directory "
                + "entries: {Addresses}. Their subscriptions stay, and the process asserts its claims again (#10443).",
                hosted.Count, Name(hosted.Select(h => h.Address).ToList()));

        // The repair of a live process comes first. Both go through the routing pool, and a full round of
        // refusals queued ahead of it would use up the time the repair has.
        return hosted.GroupBy(h => h.Silo, h => h.Address).ToObservable()
            .SelectMany(bySilo => Observable.Defer(() => reassertClaims(bySilo.Key, bySilo.ToArray()))
                .Timeout(options.AnswerTimeout, clock)
                .Catch<System.Reactive.Unit, Exception>(ex =>
                {
                    logger.LogDebug(ex, "[ROUTE] {Silo} could not be asked to assert its claims; the next round asks again",
                        bySilo.Key);
                    return Observable.Empty<System.Reactive.Unit>();
                }))
            .Concat(Observable.Defer(() =>
            {
                TellGone(gone);
                return Observable.Empty<System.Reactive.Unit>();
            }));
    }

    /// <summary>
    /// Tells the senders of gone addresses. In one go: each call only builds the failure and hands it to
    /// the routing pool, which resolves and sends it on its own threads, a bounded number at a time.
    /// </summary>
    private void TellGone(IReadOnlyList<(string Address, Entry Entry, Action[] Tell)> gone)
    {
        // Delivered to while a live process was being repaired: it is served after all.
        lock (gate)
            gone = gone.Where(g => entries.TryGetValue(g.Address, out var current) && ReferenceEquals(current, g.Entry))
                .ToArray();
        if (gone.Count == 0)
            return;
        var tell = gone.SelectMany(g => g.Tell).ToArray();
        logger.LogInformation(
            "[ROUTE] No member process hosts {Count} refused address(es): {Addresses}. Their process is gone, so "
            + "{Senders} sender(s) are told terminally and end their subscriptions (#10443).",
            gone.Count, Name(gone.Select(g => g.Address).ToArray()), tell.Length);
        foreach (var action in tell)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                // One sender that cannot be told must not cost the others their verdict. It learns it
                // with its next refused delivery.
                logger.LogDebug(ex, "[ROUTE] A sender could not be told that its subscriber is gone");
            }
        }
    }

    private static string Describe(UndecidedReason? reason) => reason switch
    {
        UndecidedReason.NoAnswer => "a member process did not answer in time or was not reachable",
        UndecidedReason.QuestionNotKnown =>
            "a member process runs a build without the question, or has not published its build yet",
        UndecidedReason.AnsweredWithError => "a member process answered with an error",
        UndecidedReason.Joining => "a process was still joining",
        UndecidedReason.MembershipMoved => "the membership changed while the question was out",
        UndecidedReason.HostedTwice => "two processes host it",
        UndecidedReason.MembershipUnreadable => "the membership table could not be read",
        _ => $"of {reason}",
    };

    private static string Name(IReadOnlyList<string> addresses) =>
        string.Join(", ", addresses.Take(5)) + (addresses.Count > 5 ? $" and {addresses.Count - 5} more" : "");

    private void SweepIfCrowded(DateTimeOffset now)
    {
        // At most one pass per grace: a storm of new addresses must not walk the table for each of them.
        if (entries.Count < SweepThreshold || now < nextSweep)
            return;
        nextSweep = now + options.Grace;
        // A full table forgets sooner: whatever was not refused during the last grace makes room.
        var forgetAfter = entries.Count >= MaxAddresses ? options.Grace : ForgetAfter;
        foreach (var idle in entries.Where(e => !e.Value.Due && now - e.Value.LastRefused > forgetAfter)
                     .Select(e => e.Key).ToArray())
            entries.Remove(idle);
    }
}
