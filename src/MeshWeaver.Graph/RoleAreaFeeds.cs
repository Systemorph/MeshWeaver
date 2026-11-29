using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;

namespace MeshWeaver.Graph;

/// <summary>
/// The DATA half of the role pages (<see cref="RoleAreas"/>): the streams their templates are fed from. Kept apart from
/// the templates so a template never waits on a read — it points at data ids, and these feed them.
/// </summary>
internal static class RoleAreaFeeds
{
    /// <summary>The <see cref="Role"/> the hosting node carries, live; null when it carries none.</summary>
    public static IObservable<Role?> RoleOfNode(LayoutAreaHost host)
        => host.Workspace.GetMeshNodeStream()
            .Select(node => node?.ContentAs<Role>(host.Hub.JsonSerializerOptions))
            .DistinctUntilChanged();
}
