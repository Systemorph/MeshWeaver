using System;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Mesh.Threading;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// The end of the <c>[POOLPAUSE]</c> line names what held the pool's threads (MeshWeaver#5388). Each test
/// holds real work and reads the fields; released in a <c>finally</c>, nothing here sleeps to be right.
/// </summary>
public class PoolThreadHoldersTest(ITestOutputHelper output) : IDisposable
{
    private readonly IoPoolRegistry pools = new(new IoPoolOptions { Query = 2 });
    private readonly string threads = Directory.CreateTempSubdirectory("pool-threads").FullName;
    private int released;

    private void Hold() => SpinWait.SpinUntil(() => Volatile.Read(ref released) == 1, TestTimeouts.Convergence);

    private static void Until(Func<bool> condition) =>
        Assert.True(SpinWait.SpinUntil(condition, TestTimeouts.Convergence), "the work never started");

    private string Read(string? directory = null) => new PoolThreadHolders(() => pools, directory ?? threads, TestTimeouts.Convergence).Read();

    /// <summary>
    /// Three kinds of running work, told apart by whose thread they hold. The subscribe is named by the
    /// callback behind its source; its own type is the same for every query in a process.
    /// </summary>
    [Fact]
    public void HeldIoPools_AreNamed_WithTheLongestWorkOnAPoolThreadFirst()
    {
        using var held = new CompositeDisposable();
        try
        {
            // Older than the subscribes, and it holds no pool thread: it must not take their place.
            held.Add(pools.Get(IoPoolNames.Query).Invoke(async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }).Subscribe(_ => { }, _ => { }));
            Until(() => pools.TotalInFlight == 1);
            held.Add(pools.Get(IoPoolNames.Query).SubscribeThroughPool(HeldSource()).Subscribe());
            Until(() => pools.TotalInFlight == 2);
            held.Add(pools.Get(IoPoolNames.Query).SubscribeThroughPool(HeldSource()).Subscribe());
            held.Add(pools.Get(IoPoolNames.FileSystem).InvokeBlocking(_ => { Hold(); return 0; }).Subscribe());
            held.Add(pools.Get("pg:one-store").InvokeBlocking(_ => { Hold(); return 0; }).Subscribe());
            held.Add(pools.Get("pg:another-store").InvokeBlocking(_ => { Hold(); return 0; }).Subscribe());
            Until(() => pools.TotalInFlight == 5 && pools.Snapshot().Sum(pool => pool.Waiting) == 1);

            var line = Read();

            line.Should().MatchRegex(
                @" ioPools=Query running=2 waiting=1 onPoolThreads=1 longest=PoolThreadHoldersTest\.HeldSource/poolThread \d+\.\d\ds; "
                + @"pg running=2 waiting=0 onPoolThreads=0 longest=PoolThreadHoldersTest\.HeldIoPools_\w+/ownThread \d+\.\d\ds; "
                + @"FileSystem running=1 waiting=0 onPoolThreads=0 longest=PoolThreadHoldersTest\.HeldIoPools_\w+/ownThread \d+\.\d\ds$");
            line.Should().NotContain("store", "the name of a store is not the kind of a resource");
        }
        finally
        {
            Volatile.Write(ref released, 1);
        }
    }

    private IObservable<int> HeldSource() => Observable.Create<int>(_ =>
    {
        Hold();
        return Disposable.Empty;
    });

    /// <summary>Work that is not the platform's own, and a pool name that could be a path, are not printed.</summary>
    [Fact]
    public void ForeignWorkAndUnusualPoolNames_ArePrintedAsOther()
    {
        using var held = pools.Get("Someone/Notes").SubscribeThroughPool(Observable.Never<int>().Do(_ => { })).Subscribe();
        PoolThreadHolders.KindOf(new Func<string, string>(Path.GetFullPath)).Should().Be("other");
        PoolThreadHolders.KindOf(Observable.Never<int>()).Should().Be("other");
        try
        {
            using var blocked = pools.Get("Someone/Notes").SubscribeThroughPool(HeldSource()).Subscribe();
            Until(() => pools.Holders().Any(pool => pool.OnPoolThreads == 1));
            Read().Should().Contain(" ioPools=other running=1 ").And.NotContain("Someone").And.NotContain("Notes");
        }
        finally
        {
            Volatile.Write(ref released, 1);
        }
    }

    [Fact]
    public void NoWork_ReadsIdle_AndNoPools_ReadsNotAvailable()
    {
        Read().Should().EndWith(" ioPools=idle");
        new PoolThreadHolders(() => null, threads).Read().Should().EndWith(" ioPools=n/a");
        new PoolThreadHolders(() => throw new ObjectDisposedException("the host"), threads).Read()
            .Should().EndWith(" ioPools=n/a (ObjectDisposedException)", "a fault costs its own field, not the line");
    }

    /// <summary>A worker that waits for a task synchronously, the classic way to run a pool dry.</summary>
    [Fact]
    public void WorkersWaitingForATask_AreCounted_AmongTheBusyOnes()
    {
        const int waiters = 3;
        var never = new TaskCompletionSource();
        var started = 0;
        for (var i = 0; i < waiters; i++)
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                Interlocked.Increment(ref started);
                never.Task.Wait(TestTimeouts.Convergence);
            }, null);
        try
        {
            Until(() => Volatile.Read(ref started) == waiters);
            var fields = Regex.Match("", "");
            Until(() => (fields = Regex.Match(Read(), @"^ poolBusy=(\d+) of \d+ blockedOnTask=(\d+) ")).Success
                        && int.Parse(fields.Groups[2].Value) >= waiters);
            int.Parse(fields.Groups[1].Value).Should().BeGreaterThanOrEqualTo(waiters);
        }
        finally
        {
            never.SetResult();
        }
    }

    /// <summary>The kernel's own files: only pool workers count, and only the function name is taken.</summary>
    [Fact]
    public void TheKernelsWaits_AreGroupedByFunction_ForPoolWorkersOnly()
    {
        void Thread(int id, string name, char state, string? function)
        {
            var directory = Directory.CreateDirectory(Path.Combine(threads, $"{id}")).FullName;
            File.WriteAllText(Path.Combine(directory, "stat"), $"{id} ({name}) {state} 1 1 1 0 -1 4194368\n");
            if (function is not null)
                File.WriteAllText(Path.Combine(directory, "wchan"), function);
        }

        Thread(1, PoolThreadHolders.WorkerName, 'S', "futex_wait_queue");
        Thread(2, PoolThreadHolders.WorkerName, 'S', "futex_wait_queue");
        Thread(3, PoolThreadHolders.WorkerName, 'S', "sk_wait_data\n");
        Thread(4, PoolThreadHolders.WorkerName, 'R', "0");
        Thread(5, PoolThreadHolders.WorkerName, 'S', "0");
        Thread(6, PoolThreadHolders.WorkerName, 'D', "/home/someone");
        Thread(7, ".NET TP Gate) S", 'S', "do_sys_poll");
        Thread(8, PoolThreadHolders.WorkerName, 'S', null);

        Read().Should().Contain(" poolWait=futex_wait_queue x2, unknown x2, running x1, sk_wait_data x1 ioPools=");
    }

    /// <summary>The walk runs during a pause on the heartbeat's thread: out of time, it stops and says so.</summary>
    [Fact]
    public void AWalkOutOfTime_StopsAndSaysItIsPartial()
    {
        var thread = Directory.CreateDirectory(Path.Combine(threads, "1")).FullName;
        File.WriteAllText(Path.Combine(thread, "stat"), $"1 ({PoolThreadHolders.WorkerName}) R 1");

        new PoolThreadHolders(() => pools, threads, TimeSpan.Zero).Read().Should().Contain(" poolWait=partial ioPools=");
        Read().Should().Contain(" poolWait=running x1 ioPools=");
    }

    /// <summary>On Linux the real files answer for the real pool; anywhere else the field says it was not read.</summary>
    [Fact]
    public void TheRealThreadsOfThisProcess_AreRead_WhereTheKernelListsThem()
    {
        var never = new TaskCompletionSource();
        try
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ => never.Task.Wait(TestTimeouts.Convergence), null);
            if (OperatingSystem.IsLinux())
            {
                var line = "";
                Until(() => Regex.IsMatch(line = Read(PoolThreadHolders.OwnThreads), @" poolWait=.*\b(?!running)\w+ x\d+.* ioPools="));
                // The kernel may hide the names (unknown); the result file says what this machine gave.
                output.WriteLine(line);
            }
            else
                Read(PoolThreadHolders.OwnThreads).Should().Contain(" poolWait=n/a ");
        }
        finally
        {
            never.SetResult();
        }
    }

    public void Dispose()
    {
        Volatile.Write(ref released, 1);
        pools.Dispose();
        Directory.Delete(threads, recursive: true);
    }
}
