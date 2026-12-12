---
Name: File Actions
Category: Documentation
Description: How a package offers an action on content files of the kinds it handles — an image editor's "Edit picture" on every photo — as a UiContribution with context File, gated by extension, permission and access to the package.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M14 3H6a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V9z"/><path d="M14 3v6h6"/><path d="M9 15l2-2 4 4"/></svg>
---

A **file action** is a button the platform draws next to a content file. It leads to a package that works on files of that kind. The first one is the Image Editor's **Edit picture**, shown on every photo. The platform does not name the package. The package **declares** the action as data, and the platform offers it wherever it shows a matching file to a viewer who may use it.

## Where the actions appear

| Surface | What is shown |
|---|---|
| A file's own page (`/{node}/{collection}/{path}`, and the `$Content` area) | The actions above the file, for every kind (picture, PDF, document, text). |
| The profile page (`/{user}/EditProfile`) | The actions for the current profile picture, under the upload control. The `PictureActions` area on the user node follows the node's icon live. |

Each surface asks `IFileActionSource.For(host, nodePath, collection, filePath)` and draws the answer with `FileActionControls.Row`. The answer is live: acquiring the package, or losing a grant, redraws the row.

## Declaring an action

An action is a `UiContribution` node with `context: "File"`, in the package's own partition:

```json
{
  "id": "EditPicture",
  "namespace": "ImageEditor/FileActions",
  "nodeType": "UiContribution",
  "name": "Edit picture",
  "content": {
    "$type": "UiContribution",
    "context": "File",
    "label": "Edit picture",
    "labelKey": "content.editPicture",
    "icon": "✏️",
    "href": "/ImageEditor/Home/Open/{file}",
    "address": "ImageEditor",
    "requiredPermission": "Update",
    "gates": { "fileExtensions": [".jpg", ".jpeg", ".png", ".webp"], "requireAddressAccess": true }
  }
}
```

- **`href`** is required. `{file}` is replaced by the file's reference `{node}/{collection}/{path}`, URL-escaped into one path segment, and `{node}` by the node that holds the collection. The result must be portal-internal (`/…`), like every contributed href. `area` is not used.
- **`gates.fileExtensions`** limits the action to those extensions (with the dot, case-insensitive). If it is absent, the action is offered on every file.
- **`requiredPermission`** is checked against the viewer's live permissions on the node that holds the file, and is never lower than Read. An editor declares `Update`, because a viewer who cannot change the picture gets no Edit button.
- **`gates.requireAddressAccess`** with **`address`** shows the action only once the viewer can read the package at that address. A gated Store package therefore offers its action only to people who acquired it. The address must lie inside the contribution's own partition. A pending probe hides the action. An undetermined probe also hides it and is logged as a degraded dependency.
- `AdminOnly` and `ExcludeViewerHome` apply against the holding node's path. A gate that needs the holding node's **shape** (`ExcludePartitionRoot`, `SyncedOnly`, `NodeTypes`) hides the action: this lane does not read that node, so missing evidence narrows.

`UiContributionSeedValidation` reports a File action without an `href`, an address outside the contribution's partition, and `fileExtensions` on any other context, where nothing reads it.

## The receiving side

The href leads to the package's own page. That page reads the reference, decodes it once, and resolves it through `ContentFileResolver`. The resolver returns the node that **declares** the collection, which matters when the collection is inherited. The page then runs under the viewer's own rights. The action is only a link: every check the target page makes still applies.

Code: `src/MeshWeaver.ContentCollections/FileActions.cs` (the contract, the row) and `src/MeshWeaver.Graph/Configuration/UiContributionFileActions.cs` (the live source). The pure projection is `UiContributionProjection.ProjectFileActions` / `FilterFileActions`. The tests are in `test/MeshWeaver.Graph.Test/FileActionContributionTest.cs`.
