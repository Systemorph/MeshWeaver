using System;
using System.Reactive.Subjects;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// What a fake repository client was asked to fetch, as it happens: hot, never replayed.
/// Several Spaces fetch at the same time, each on its own thread, and an Rx observer must never be called by two
/// threads at once: an assertion on a bare <see cref="Subject{T}"/> then ends without its value (MeshWeaver#10144).
/// </summary>
internal sealed class FetchRecord : IObservable<string>
{
    private readonly ISubject<string> fetched = Subject.Synchronize(new Subject<string>());

    /// <summary>Records one fetch. Safe from any thread.</summary>
    public void Add(string commitish) => fetched.OnNext(commitish);

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<string> observer) => fetched.Subscribe(observer);
}
