namespace MeshWeaver.Mesh.Threading;

/// <summary>What one I/O pool was doing at one moment, for the line about a ThreadPool pause (MeshWeaver#5388).</summary>
/// <param name="Name">The name the pool is registered under.</param>
/// <param name="Running">The work it is running.</param>
/// <param name="Waiting">The work accepted and not yet running.</param>
/// <param name="OnPoolThreads">How much of the running work is holding a ThreadPool thread.</param>
/// <param name="Longest">The work held longest, work on a ThreadPool thread before any other; null when none runs.</param>
internal readonly record struct IoPoolHolders(string Name, int Running, int Waiting, int OnPoolThreads, IoPoolHolder? Longest);

/// <summary>One piece of running work.</summary>
/// <param name="Work">The delegate that runs, or the source that is being subscribed.</param>
/// <param name="Thread">Whose thread it holds.</param>
/// <param name="Held">For how long it has been running.</param>
internal sealed record IoPoolHolder(object Work, IoPoolHolderThread Thread, TimeSpan Held);

/// <summary>Whose thread a piece of work holds.</summary>
internal enum IoPoolHolderThread
{
    /// <summary>It started on a ThreadPool thread and gives it back whenever it awaits.</summary>
    Async,

    /// <summary>It blocks a thread the I/O pool started itself, never one of the ThreadPool's.</summary>
    Own,

    /// <summary>It holds a ThreadPool thread until it ends.</summary>
    Pool,
}
