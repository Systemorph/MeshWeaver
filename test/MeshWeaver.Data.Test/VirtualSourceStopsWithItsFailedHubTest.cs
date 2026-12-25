using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Messaging;
using Microsoft.Reactive.Testing;
using Xunit;

namespace MeshWeaver.Data.Test;

/// <summary>
/// MeshWeaver#8551 — a hub whose virtual data source is refused at the start stays FAILED for the life
/// of that activation. The source went on rebuilding its provider all the same, once a minute, and each
/// rebuild repeated the refused request, although no answer could have repaired the hub.
/// </summary>
public class VirtualSourceStopsWithItsFailedHubTest(ITestOutputHelper output) : HubTestBase(output)
{
    private sealed record Row(string Id);

    /// <summary>Runs the rebuild delays; nothing in these tests waits on a clock.</summary>
    private readonly TestScheduler clock = new();

    private readonly ConcurrentQueue<Subject<IEnumerable<Row>>> healthy = new();

    private bool refuse;
    private int builds;

    /// <inheritdoc />
    protected override MessageHubConfiguration ConfigureHost(MessageHubConfiguration configuration)
        => base.ConfigureHost(configuration)
            .AddData(data => data.WithVirtualDataSource("rows", source =>
            {
                source.ProviderRetryScheduler = clock;
                return source.WithVirtualType<Row>(_ => Provide());
            }));

    private IObservable<IEnumerable<Row>> Provide()
    {
        Interlocked.Increment(ref builds);
        if (refuse)
            return Observable.Throw<IEnumerable<Row>>(new UnauthorizedAccessException("no identity, no delivery"));
        var rows = new Subject<IEnumerable<Row>>();
        healthy.Enqueue(rows);
        return rows.StartWith([new Row("one")]);
    }

    /// <summary>A provider that is refused while the hub starts is not asked again.</summary>
    [Fact(Timeout = 60_000)]
    public async Task ARefusedStart_LeavesTheHubFailed_AndTheProviderIsNotAskedAgain()
    {
        refuse = true;
        var hub = GetHost();
        await Observable.Interval(TimeSpan.FromMilliseconds(20)).StartWith(0L)
            .Select(_ => hub.GetWorkspace().DataContext.InitializationError)
            .Should().Within(TestTimeouts.Convergence).Match(e => e is not null,
                "the refused provider leaves the hub FAILED", TestContext.Current.CancellationToken);
        var atTheStart = builds;
        atTheStart.Should().BeGreaterThan(0, "the premise: the provider was asked while the hub started");

        clock.AdvanceBy(TimeSpan.FromMinutes(10).Ticks);

        builds.Should().Be(atTheStart, "nothing the provider answers can repair a hub that stays FAILED");
    }

    /// <summary>A provider that faults on a hub that started is rebuilt as before.</summary>
    [Fact(Timeout = 60_000)]
    public async Task AFaultOnAStartedHub_IsStillRetried()
    {
        var hub = GetHost();
        await hub.GetWorkspace().GetStream(typeof(Row))
            .Should().Within(TestTimeouts.Convergence).Match(x => x is not null,
                "the hub starts and serves its row", TestContext.Current.CancellationToken);
        hub.GetWorkspace().DataContext.InitializationError.Should().BeNull();
        var atTheStart = builds;

        foreach (var rows in healthy.ToArray())
            rows.OnError(new TimeoutException("no response received within 00:01:00"));
        clock.AdvanceBy(TimeSpan.FromMinutes(1).Ticks);

        builds.Should().BeGreaterThan(atTheStart, "a passing fault of a healthy hub's source may recover");
    }
}
