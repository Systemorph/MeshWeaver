using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace MeshWeaver.Mesh.Threading;

/// <summary>
/// The copies running in this mesh whose target creates can still be taken back (MeshWeaver#10467).
/// Mesh-scoped, never static. A copy and its creates always run in one process: the creates are issued
/// to a hub of the same mesh (<see cref="MeshExtensions.NodeOperationTarget"/>).
/// </summary>
internal sealed class CopyCreateRegistry
{
    private readonly string _prefix = Guid.NewGuid().ToString("N") + "/";
    private readonly ConcurrentDictionary<string, CopyCreates> _open = new(StringComparer.Ordinal);
    private long _last;

    /// <summary>Opens the group of one copy. The copy closes it when it has answered.</summary>
    public CopyCreates Open()
    {
        var group = new CopyCreates(_prefix + Interlocked.Increment(ref _last));
        _open[group.Id] = group;
        return group;
    }

    /// <summary>Closes a group: a create that arrives for it from now on is not started.</summary>
    /// <param name="group">The copy's group.</param>
    public void Close(CopyCreates group) => _open.TryRemove(group.Id, out _);

    /// <summary>
    /// The turn of one create inside the copy that issued it; <c>null</c> for a create no copy of this
    /// mesh issued. A group that is no longer open belongs to a copy that has answered, so the create
    /// that names it is already withdrawn.
    /// </summary>
    /// <param name="groupId">The group the create names, or <c>null</c>.</param>
    /// <param name="path">The path the create writes.</param>
    /// <param name="storeWrite">Where the create's store write is.</param>
    public CopyCreateTurn? TurnFor(string? groupId, string path, StoreWriteTurn storeWrite)
    {
        if (groupId is null || !groupId.StartsWith(_prefix, StringComparison.Ordinal))
            return null;
        if (_open.TryGetValue(groupId, out var group))
            return group.Enter(path, storeWrite);
        var late = new CopyCreateTurn(storeWrite);
        late.TryWithdraw();
        late.SignalWithdrawn();
        return late;
    }
}

/// <summary>
/// The target creates of ONE copy. When the copy gives up, every create that has not started writing is
/// withdrawn, and the ones that have are named: they finish, and what they write stays.
/// </summary>
/// <param name="id">The group's id, as its creates carry it (<see cref="CreateNodeRequest.CopyGroup"/>).</param>
internal sealed class CopyCreates(string id)
{
    private static readonly AsyncLocal<string?> Ambient = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, CopyCreateTurn> _turns = new(StringComparer.OrdinalIgnoreCase);
    private CopyGivenUp? _givenUp;

    /// <summary>The group's id.</summary>
    public string Id { get; } = id;

    /// <summary>The group a create composed on this flow belongs to, or <c>null</c>.</summary>
    public static string? CurrentId => Ambient.Value;

    /// <summary>Runs <paramref name="compose"/> with this group as the ambient one.</summary>
    /// <typeparam name="T">What is composed.</typeparam>
    /// <param name="compose">Composes the create.</param>
    public T Within<T>(Func<T> compose)
    {
        var previous = Ambient.Value;
        Ambient.Value = Id;
        try
        {
            return compose();
        }
        finally
        {
            Ambient.Value = previous;
        }
    }

    /// <summary>Registers a create that reached its handler.</summary>
    /// <param name="path">The path it writes.</param>
    /// <param name="storeWrite">Where its store write is.</param>
    public CopyCreateTurn Enter(string path, StoreWriteTurn storeWrite)
    {
        var turn = new CopyCreateTurn(storeWrite);
        lock (_gate)
        {
            if (_givenUp is null)
            {
                _turns[path] = turn;
                return turn;
            }
        }
        turn.TryWithdraw();
        turn.SignalWithdrawn();
        return turn;
    }

    /// <summary>
    /// The copy gives up: withdraws every create that has not started writing, those still on their way
    /// to their handler included. Decided once; a second call answers the same.
    /// </summary>
    /// <returns>What had started, and where the withdrawn creates were waiting.</returns>
    public CopyGivenUp GiveUp()
    {
        List<CopyCreateTurn> withdrawn = [];
        CopyGivenUp answer;
        lock (_gate)
        {
            if (_givenUp is not null)
                return _givenUp;
            var started = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
            var waiting = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, turn) in _turns)
            {
                if (turn.TryWithdraw())
                {
                    withdrawn.Add(turn);
                    waiting[path] = turn.Stage;
                }
                else
                    started.Add(path);
            }
            _givenUp = answer = new CopyGivenUp(started.ToImmutable(), waiting.ToImmutable());
            _turns.Clear();
        }
        // Outside the lock: ending a create runs its chain's teardown and posts its answer.
        foreach (var turn in withdrawn)
            turn.SignalWithdrawn();
        return answer;
    }
}

/// <summary>The creates of a copy at the moment it gave up.</summary>
/// <param name="Started">The paths whose write had started, whether it is finished or not.</param>
/// <param name="Withdrawn">The paths that were withdrawn, each with the stage it was waiting at.</param>
internal sealed record CopyGivenUp(ImmutableHashSet<string> Started, ImmutableDictionary<string, string> Withdrawn);

/// <summary>
/// Whether ONE create of a copy may still be taken back. Starting to write and being withdrawn are
/// decided under one lock, so a create is never both.
/// </summary>
/// <param name="storeWrite">
/// Where its store write is: a write that only waits in the store's lane can still be withdrawn there.
/// </param>
internal sealed class CopyCreateTurn(StoreWriteTurn storeWrite)
{
    private readonly object _gate = new();
    private readonly AsyncSubject<Unit> _signal = new();
    private bool _started;
    private bool _withdrawn;
    private string _stage = "not begun";

    /// <summary>
    /// The stage the create is at: a withdrawn create logs no line of its own, so the copy's verdict is
    /// what says where it was waiting.
    /// </summary>
    public string Stage
    {
        get => Volatile.Read(ref _stage);
        set => Volatile.Write(ref _stage, value);
    }

    /// <summary>The create is about to write.</summary>
    /// <returns><c>false</c> when it was withdrawn: it must not write.</returns>
    public bool TryStart()
    {
        lock (_gate)
        {
            if (_withdrawn)
                return false;
            _started = true;
            return true;
        }
    }

    /// <summary>Takes the create back unless its write is running or done.</summary>
    /// <returns><c>true</c> when nothing of it was or will be written.</returns>
    public bool TryWithdraw()
    {
        lock (_gate)
        {
            if (!_withdrawn && (!_started || storeWrite.TryWithdraw()))
                _withdrawn = true;
            return _withdrawn;
        }
    }

    /// <summary>Tells the create's chain that it was withdrawn.</summary>
    public void SignalWithdrawn()
    {
        _signal.OnNext(Unit.Default);
        _signal.OnCompleted();
    }

    /// <summary>Emits once, when the create is withdrawn; replayed to a later subscriber.</summary>
    public IObservable<Unit> Withdrawn => _signal.AsObservable();
}

/// <summary>Ending a create's chain when its copy withdraws it.</summary>
internal static class CopyCreateTurnExtensions
{
    /// <summary>
    /// The create's chain, ended with <see cref="CopyCreateWithdrawnException"/> once
    /// <paramref name="turn"/> is withdrawn; the chain itself for a create that belongs to no copy.
    /// </summary>
    /// <typeparam name="T">What the chain emits.</typeparam>
    /// <param name="chain">The create's chain.</param>
    /// <param name="turn">The create's turn in its copy, or <c>null</c>.</param>
    /// <param name="path">The path it writes.</param>
    public static IObservable<T> EndWhenWithdrawn<T>(this IObservable<T> chain, CopyCreateTurn? turn, string path)
        => turn is null
            ? chain
            : chain.TakeUntil(turn.Withdrawn.SelectMany(_ => Observable.Throw<Unit>(new CopyCreateWithdrawnException(path))));
}

/// <summary>The copy that issued this create gave up before the create started to write: nothing was written.</summary>
/// <param name="path">The path that was not written.</param>
internal sealed class CopyCreateWithdrawnException(string path)
    : Exception($"The copy that was to write '{path}' gave up before this write started, so nothing was written.");
