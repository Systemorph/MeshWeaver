using System;
using System.Reactive;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Reactive.Assertions;
using Xunit;

namespace MeshWeaver.Hosting.Test;

public class FetchRecordTest
{
    /// <summary>The first delivery stays open for a while for a second one to arrive beside it, which must not happen.</summary>
    [Fact(Timeout = 60_000)]
    public async Task TwoFetchesAtOnceAreToldOneAfterTheOther()
    {
        var record = new FetchRecord();
        var firstIsIn = new AsyncSubject<Unit>();
        int inside = 0, most = 0, delivered = 0;
        using var subscription = record.Subscribe(_ =>
        {
            if (Interlocked.Increment(ref inside) > 1)
                Volatile.Write(ref most, 2);
            firstIsIn.OnNext(Unit.Default);
            firstIsIn.OnCompleted();
            SpinWait.SpinUntil(() => Volatile.Read(ref most) > 1, TimeSpan.FromMilliseconds(500));
            Interlocked.Increment(ref delivered);
            Interlocked.Decrement(ref inside);
        });

        var first = Task.Run(() => record.Add("a"), TestContext.Current.CancellationToken);
        await firstIsIn.Should().Within(TestTimeouts.Convergence).Emit("the first fetch is being told");
        await Task.WhenAll(first, Task.Run(() => record.Add("b"), TestContext.Current.CancellationToken));

        most.Should().Be(0, "an observer is never called by two threads at once");
        delivered.Should().Be(2);
    }
}
