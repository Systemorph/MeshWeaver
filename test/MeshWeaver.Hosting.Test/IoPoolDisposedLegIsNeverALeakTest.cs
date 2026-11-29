using System;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading;
using MeshWeaver.Mesh.Threading;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>A one-way signal read by spinning (never a parked wait).</summary>
internal sealed class Flag
{
    private int _set;
    public void Set() => Volatile.Write(ref _set, 1);
    public bool Wait(TimeSpan budget) => SpinWait.SpinUntil(() => Volatile.Read(ref _set) == 1, budget);
}

/// <summary>
/// #8510 / #8430 — at a silo stop a pool named legs as unowned although their owner HAD released them
/// (a layout area's init render, 17 navigation probes). A leg its subscriber disposed is owned; the pool's
/// cancel must never report it, whatever the dispose met on the way:
/// <list type="bullet">
/// <item>the source chain's own teardown THROWS (a shared connection already released by its owner raises
/// <see cref="ObjectDisposedException"/>) — the dispose used to abandon its remaining steps, so the drain
/// registration stayed armed over a leg nobody held;</item>
/// <item>the dispose is STILL WALKING the source chain on another thread when the cancel lands.</item>
/// </list>
/// A leg nobody disposes is still a leak (the control), so the silence above is not an instrument that
/// cannot see.
/// </summary>
public class IoPoolDisposedLegIsNeverALeakTest
{
    private static readonly TimeSpan Timeout10 = TimeSpan.FromSeconds(10);

    private static (IoPoolRegistry Registry, IoPool Pool) NewPool()
    {
        var registry = new IoPoolRegistry(new IoPoolOptions { DrainTimeout = TimeSpan.FromMilliseconds(250) });
        return (registry, (IoPool)registry.Get(IoPoolNames.Query));
    }

    private static IObservable<int> OpenSource(Action teardown, Flag opened)
        => Observable.Create<int>(_ =>
        {
            opened.Set();
            return Disposable.Create(teardown);
        });

    private static void AwaitAttached(IoPool pool, Flag opened)
    {
        Assert.True(opened.Wait(Timeout10), "precondition: the pooled source was opened");
        Assert.True(SpinWait.SpinUntil(() => pool.CurrentInFlight == 0, Timeout10),
            "precondition: the setup leaf released its permit, so the leg is past its subscribe");
    }

    [Fact]
    public void ADisposeWhoseSourceTeardownThrows_LeavesNoDrainRegistration_SoTheCancelReportsNoLeak()
    {
        var (registry, pool) = NewPool();
        using var _ = registry;
        var opened = new Flag();
        var sub = pool.SubscribeThroughPool(OpenSource(
                () => throw new ObjectDisposedException("shared connection released by its owner"), opened))
            .Subscribe(_ => { }, _ => { });
        AwaitAttached(pool, opened);

        // The owner disposes the leg; the source chain's own teardown throws. The exception reaches the
        // owner (as it always did) — what must NOT happen is the rest of the leg's teardown being skipped.
        Assert.Throws<ObjectDisposedException>(() => sub.Dispose());

        Assert.Equal(0, pool.Drain());
        Assert.Equal(0, pool.UnownedLeaks);
    }

    [Fact]
    public void ADisposeStillWalkingTheSourceChain_WhenTheCancelLands_IsOwnedNotALeak()
    {
        var (registry, pool) = NewPool();
        using var _ = registry;
        var opened = new Flag();
        var walking = new Flag();
        var proceed = new Flag();
        var sub = pool.SubscribeThroughPool(OpenSource(() =>
            {
                walking.Set();
                proceed.Wait(Timeout10); // a hang is failed by the Join assertion on the test thread
            }, opened))
            .Subscribe(_ => { }, _ => { });
        AwaitAttached(pool, opened);

        var disposer = new Thread(sub.Dispose) { IsBackground = true };
        disposer.Start();
        try
        {
            Assert.True(walking.Wait(Timeout10), "precondition: the owner's dispose is inside the source chain");

            // The silo's cancel lands while the owner is still disposing.
            Assert.Equal(0, pool.Drain());
            Assert.Equal(0, pool.UnownedLeaks);
        }
        finally
        {
            proceed.Set();
            Assert.True(disposer.Join(Timeout10));
        }
    }

    [Fact]
    public void ALegNobodyDisposes_IsStillReportedAsALeak_SoTheSilenceAboveMeansSomething()
    {
        var (registry, pool) = NewPool();
        using var _ = registry;
        var opened = new Flag();
        using var sub = pool.SubscribeThroughPool(OpenSource(() => { }, opened))
            .Subscribe(_ => { }, _ => { });
        AwaitAttached(pool, opened);

        Assert.Equal(0, pool.Drain());
        Assert.Equal(1, pool.UnownedLeaks);
    }

    [Fact]
    public void ADisposeWhoseSourceTeardownThrows_StillReleasesTheGateRegion_SoDisposalOfThePoolCompletes()
    {
        var (registry, pool) = NewPool();
        var opened = new Flag();
        var sub = pool.SubscribeThroughPool(OpenSource(
                () => throw new InvalidOperationException("teardown fault"), opened))
            .Subscribe(_ => { }, _ => { });
        AwaitAttached(pool, opened);
        Assert.Throws<InvalidOperationException>(() => sub.Dispose());

        var disposed = new Flag();
        registry.Disposed.Subscribe(_ => disposed.Set());
        registry.Dispose();
        Assert.True(disposed.Wait(Timeout10), "the pool's disposal completed — no region was left held by the thrown dispose");
        Assert.Equal(0, pool.UnownedLeaks);
    }
}
