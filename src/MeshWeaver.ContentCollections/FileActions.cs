using MeshWeaver.Domain;
using MeshWeaver.Layout;
using MeshWeaver.Layout.Composition;

namespace MeshWeaver.ContentCollections;

/// <summary>
/// One action a package offers on a content FILE — "Edit picture" on a photo — as the platform
/// draws it next to that file: a label, an optional icon and the portal-internal link it opens.
/// The actions are DECLARED as data by the package that implements them (a <c>UiContribution</c>
/// with context <c>File</c>, see <c>Doc/GUI/FileActions</c>); core names no package.
/// </summary>
/// <param name="Id">A stable id per declaration (its node path, URL-safe) — two packages never share a slot.</param>
/// <param name="Label">The text, already in the viewer's language.</param>
/// <param name="Icon">The icon (emoji or SVG URL), or null.</param>
/// <param name="Href">The resolved, portal-internal link (<c>/…</c>) the action opens.</param>
public sealed record FileAction(string Id, string Label, string? Icon, string Href);

/// <summary>
/// The file actions a viewer may use on one content file — live: the answer follows the declared
/// actions, the viewer's permissions on the node that holds the file, and whether the viewer can
/// reach the package behind each action. Implemented by the graph layer over the
/// <c>UiContribution</c> catalog; when no implementation is registered a file simply has no actions.
/// </summary>
public interface IFileActionSource
{
    /// <summary>
    /// The actions for the file <paramref name="filePath"/> of the collection
    /// <paramref name="collection"/> on the node <paramref name="nodePath"/>, for the viewer of
    /// <paramref name="host"/>. Emits an empty list while nothing applies; never faults for a
    /// missing declaration.
    /// </summary>
    /// <param name="host">The rendering layout area (its viewer is the one asked about).</param>
    /// <param name="nodePath">The node whose collection holds the file.</param>
    /// <param name="collection">The collection name (e.g. <c>content</c>).</param>
    /// <param name="filePath">The file's path inside the collection.</param>
    IObservable<IReadOnlyList<FileAction>> For(LayoutAreaHost host, string nodePath, string collection, string filePath);
}

/// <summary>Draws <see cref="FileAction"/>s with the platform's own controls. Pure.</summary>
public static class FileActionControls
{
    /// <summary>
    /// A row of buttons, one per action, each navigating to its <see cref="FileAction.Href"/>;
    /// null when there are none, so a file without actions shows no empty row.
    /// </summary>
    /// <param name="actions">The actions to draw.</param>
    public static UiControl? Row(IReadOnlyList<FileAction> actions)
    {
        if (actions.Count == 0)
            return null;
        var row = Controls.Stack.WithOrientation(Orientation.Horizontal).WithHorizontalGap(8);
        foreach (var action in actions)
        {
            var button = Controls.Button(action.Label)
                .WithAppearance(Appearance.Neutral)
                .WithNavigateToHref(action.Href);
            if (Icon.Parse(action.Icon) is { } icon)
                button = button.WithIconStart(icon);
            row = row.WithView(button, "FileAction-" + action.Id);
        }
        return row;
    }
}
