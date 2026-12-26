using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using MeshWeaver.Fixture;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Hosting.Persistence.Query;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Reactive.Assertions;
using Xunit;
using static MeshWeaver.Hosting.Test.MeshQueryMergeContractTest;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// <see cref="QueryResultChange{T}.OmittedRows"/>: how many rows of a provider's page the merged frame
/// leaves out, which is the only sign that a short frame may still be a cut one.
/// </summary>
public class OmittedRowsAreCountedTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    /// <summary>
    /// A provider fills its limit with rows the merge then folds: the frame is short although the
    /// provider's page was full, and only <see cref="QueryResultChange{T}.OmittedRows"/> says so. A row two
    /// providers both returned is not such a row, because neither page was shortened by it.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task RowsOfOneProviderFoldedByTheMerge_AreCounted_RowsTwoProvidersShareAreNot()
    {
        var folding = new FakeProvider("folding",
            () => Observable.Return(Initial(Node("a/Doc"), Node("a/doc"), Node("a/other"))));
        var overlapping = new FakeProvider("overlapping", () => Observable.Return(Initial(Node("a/other"))));

        var query = new MeshQuery([folding, overlapping], hub: Mesh);

        var change = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 3 }, Mesh.JsonSerializerOptions)
            .FirstAsync()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        change.Items.Should().HaveCount(2, "two paths that differ only in case are one row of the frame");
        change.OmittedRows.Should().Be(1);
    }

    /// <summary>
    /// A provider that sends its Initial again makes the merge emit again. Each frame counts only its own
    /// rows (MeshWeaver#10163), and a page sent twice before the first frame is out counts once.
    /// </summary>
    [Fact(Timeout = 120_000)]
    public async Task AnInitialSentAgain_DoesNotCarryTheEarlierCount()
    {
        var page = Initial(Node("a/Doc"), Node("a/doc"), Node("a/other"));
        using var sentTwice = new System.Reactive.Subjects.ReplaySubject<bool>();
        using var firstFrameOut = new System.Reactive.Subjects.ReplaySubject<bool>();
        var repeating = new FakeProvider("repeating", () => Observable.Return(page).Concat(Observable.Return(page))
            .Concat(Observable.Defer(() =>
            {
                sentTwice.OnNext(true);
                return firstFrameOut.Take(1).Select(_ => Initial(Node("a/late")));
            })));
        var other = new FakeProvider("other", () => sentTwice.Take(1).Select(_ => Initial()));
        var query = new MeshQuery([repeating, other], hub: Mesh);

        var frames = await ((IMeshQueryCore)query)
            .Query<MeshNode>(new MeshQueryRequest { Query = "nodeType:Markdown", Limit = 3 }, Mesh.JsonSerializerOptions)
            .Do(_ => firstFrameOut.OnNext(true))
            .Take(2)
            .ToList()
            .Timeout(TestTimeouts.Convergence)
            .Await(TestContext.Current.CancellationToken);

        frames.Select(frame => frame.OmittedRows).Should().Equal(1, 0);
    }
}
