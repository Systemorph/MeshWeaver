using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;

namespace MeshWeaver.Hosting.Persistence.Query;

/// <summary>
/// A provider's query that can say how far its first answer has got. The fan-in asks only when its
/// stall terminal runs (<c>MeshQuery.InitialStallProbe</c>), so a query that is answered is never
/// described (Doc/Architecture/QueryFanInStallTerminal → "The stall names the stage").
///
/// <para>🚨 <b>Two answers, because they have two readers.</b> <see cref="StageForCaller"/> goes into
/// the exception, which reaches whoever asked: it must be the same whether or not a row they may not
/// read exists. <see cref="DescribeForLog"/> goes into the operator's log, and there it names node
/// types and permission inputs, but never a path or an identity.</para>
///
/// <para><b>For a provider in another assembly.</b> Implement it on the very object
/// <c>IMeshQueryProvider.Query</c> returns: the fan-in looks at that object, so an operator chained
/// around it hides the report. Both members are read from the fan-in's timer thread while the query
/// still runs, so they must neither block nor wait.</para>
/// </summary>
public interface IReportsInitialStage
{
    /// <summary>The stage in words that say nothing about which rows exist.</summary>
    string StageForCaller { get; }

    /// <summary>The stage and what it is still waiting for, for the log.</summary>
    string DescribeForLog();
}

/// <summary>
/// How far one subscription's first answer has got. Written with plain field writes while the query
/// runs; read once, from another thread, if it stalls.
/// </summary>
/// <param name="secured">Whether this query checks each row before it is shown.</param>
/// <param name="unansweredInputs">Names the KINDS of permission input that readers of rows in the given
/// partitions wait for, or <c>null</c> when that cannot be looked up here. Called only for a stall.</param>
internal sealed class InitialProgress(
    bool secured, Func<IReadOnlySet<string>, IReadOnlyCollection<string>?> unansweredInputs)
    : IReportsInitialStage
{
    private const int OpeningFeeds = 0;
    private const int Reading = 1;
    private const int Answered = 2;

    // At most this many node types are named, so a wide query cannot fill the log line.
    private const int MaxNamed = 5;

    private int stage;
    private RowCheck? newest;

    /// <summary>The feeds are open and the read starts.</summary>
    public void ReadStarts() => Volatile.Write(ref stage, Reading);

    /// <summary>The first answer is out: nothing here can be reported any more, so nothing is held.</summary>
    public void InitialReached()
    {
        Volatile.Write(ref stage, Answered);
        Volatile.Write(ref newest, null);
    }

    /// <summary>A row has been read and its access check starts.</summary>
    public RowCheck CheckStarts(MeshNode node)
    {
        var check = new RowCheck(node.NodeType, node.Path);
        RowCheck? head;
        do
        {
            head = Volatile.Read(ref newest);
            check.Previous = head;
        }
        while (Interlocked.CompareExchange(ref newest, check, head) != head);
        return check;
    }

    /// <inheritdoc />
    public string StageForCaller => Volatile.Read(ref stage) switch
    {
        OpeningFeeds => "opening its change feeds, before any read",
        Reading => secured
            // One sentence for both halves: "checking a row" would tell the caller that a row they may
            // not read is there.
            ? "reading rows and deciding which of them may be shown"
            : "reading rows",
        _ => "handing over its first answer",
    };

    /// <inheritdoc />
    public string DescribeForLog()
    {
        if (Volatile.Read(ref stage) != Reading)
            return StageForCaller;

        var started = 0;
        var open = new List<RowCheck>();
        for (var check = Volatile.Read(ref newest); check is not null; check = check.Previous)
        {
            started++;
            if (!check.IsDone)
                open.Add(check);
        }

        if (open.Count == 0)
            return started == 0
                ? "reading rows; none has been read yet"
                : $"reading rows; all {started} access check(s) started so far have answered";

        var rows = open
            .GroupBy(check => (Type: TypeName(check.NodeType), Validator: check.WaitingFor))
            .OrderByDescending(group => group.Count())
            .ToList();
        var named = string.Join(", ", rows.Take(MaxNamed)
            .Select(group => $"{group.Count()} of node type '{group.Key.Type}' in {group.Key.Validator}"));
        if (rows.Count > MaxNamed)
            named += $", and {rows.Count - MaxNamed} more kind(s)";

        // Every partition is asked about, never the first few: "none is waiting" is a statement about all of
        // them. The kinds are a small closed set, so the line stays short without a cap.
        var inputs = unansweredInputs(open
            .Select(check => PartitionOf(check.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase));
        return $"checking access to rows; {open.Count} of {started} check(s) have not answered: {named}. "
            + inputs switch
            {
                null => "Which permission inputs are still without an answer could not be looked up",
                { Count: > 0 } => $"Permission inputs still without an answer: {string.Join(", ", inputs.Order(StringComparer.Ordinal))}",
                _ => "No permission input shared by the whole mesh, by platform administration or by these rows' "
                    + "partitions is waiting for its first answer; look at the validator itself",
            };
    }

    /// <summary>A NodeType's own path can lie in a person's home, so only its last segment is named.</summary>
    private static string TypeName(string? nodeType)
    {
        if (string.IsNullOrEmpty(nodeType))
            return "(none)";
        var slash = nodeType.LastIndexOf('/');
        return slash < 0 ? nodeType : "…" + nodeType[slash..];
    }

    private static string PartitionOf(string? path)
    {
        var trimmed = (path ?? "").TrimStart('/');
        var slash = trimmed.IndexOf('/');
        return slash < 0 ? trimmed : trimmed[..slash];
    }

    /// <summary>One row's access check. The validators run one after the other, so the count of verdicts
    /// given is the index of the one still being waited for.</summary>
    internal sealed class RowCheck(string? nodeType, string? path)
    {
        private IReadOnlyList<INodeValidator>? validators;
        private int verdicts;
        private bool done;

        public string? NodeType => nodeType;

        public string? Path => path;

        public RowCheck? Previous { get; set; }

        public bool IsDone => Volatile.Read(ref done);

        /// <summary>The type of the validator whose verdict is outstanding.</summary>
        public string WaitingFor
        {
            get
            {
                var all = Volatile.Read(ref validators);
                var next = Volatile.Read(ref verdicts);
                return all is not null && next < all.Count ? all[next].GetType().Name : "the hand-over of the verdict";
            }
        }

        public void Runs(IReadOnlyList<INodeValidator> relevant) => Volatile.Write(ref validators, relevant);

        public void VerdictGiven() => Interlocked.Increment(ref verdicts);

        public void Done() => Volatile.Write(ref done, true);
    }
}

/// <summary>
/// A cold query that reports the stage of its latest subscription. The fan-in subscribes each provider
/// query once, and its bounded connect retry subscribes again only after the attempt before has ended, so
/// the attempts never overlap. Overlapping subscriptions would report whichever was noted last.
/// </summary>
internal sealed class StagedQuery<T>(
    Func<InitialProgress> newProgress, Func<IObserver<T>, InitialProgress, IDisposable> subscribe)
    : IObservable<T>, IReportsInitialStage
{
    private InitialProgress? latest;

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<T> observer)
    {
        var progress = newProgress();
        Volatile.Write(ref latest, progress);
        return System.Reactive.Linq.Observable.Create<T>(o => subscribe(o, progress)).Subscribe(observer);
    }

    private const string NotSubscribed = "not subscribed yet";

    /// <inheritdoc />
    public string StageForCaller => Volatile.Read(ref latest)?.StageForCaller ?? NotSubscribed;

    /// <inheritdoc />
    public string DescribeForLog() => Volatile.Read(ref latest)?.DescribeForLog() ?? NotSubscribed;
}
