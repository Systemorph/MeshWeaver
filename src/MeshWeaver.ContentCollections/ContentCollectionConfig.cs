using MeshWeaver.Messaging;

namespace MeshWeaver.ContentCollections;


/// <summary>
/// Declarative configuration for a content collection: which backing store supplies its files,
/// how it is named and ordered, and which capabilities (editing, static serving, child exposure)
/// it offers.
/// </summary>
public record ContentCollectionConfig
{
    /// <summary>The backing store kind (e.g. <c>"FileSystem"</c>, <c>"EmbeddedResource"</c>, <c>"Hub"</c>, <c>"Mapped"</c>) used to select the stream-provider factory.</summary>
    public required string SourceType { get; set; }
    /// <summary>The collection's unique key within its hub.</summary>
    public required string Name { get; set; }
    /// <summary>Optional human-friendly name; when <c>null</c> a word-split of <see cref="Name"/> is used.</summary>
    public string? DisplayName { get; set; }
    /// <summary>Optional base path/prefix into the backing store that scopes this collection's files.</summary>
    public string? BasePath { get; set; }
    /// <summary>Sort order used when listing collections; lower values come first.</summary>
    public int Order { get; set; }

    /// <summary>
    /// If specified, this collection should be loaded from the specified address.
    /// This allows referencing collections from other hubs (e.g., Documentation, Northwind).
    /// </summary>
    public Address? Address { get; set; }

    /// <summary>
    /// Whether this collection supports editing (file upload, delete, etc.).
    /// <para>🚨 Default is <c>false</c> — must be set <c>true</c> explicitly at every
    /// writable callsite. Reason: the hub serializer uses
    /// <see cref="System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault"/>,
    /// which drops any value that matches the type-default (<c>false</c> for <c>bool</c>).
    /// If the C# initializer were <c>= true</c>, a sender-side <c>IsEditable = false</c>
    /// would be dropped from the wire and the receiver would deserialize back to the C#
    /// initializer <c>= true</c> — silently flipping a read-only collection to writable.
    /// Aligning the C# default with the type-default keeps the wire safe; the cost is
    /// explicit <c>IsEditable = true</c> at every editable callsite.</para>
    /// </summary>
    public bool IsEditable { get; set; }

    /// <summary>
    /// 🚨 PUBLISHES the collection on the portal's access-controlled content route
    /// (<see cref="ContentCollectionsExtensions.ContentFileRoutePrefix"/>). Default <c>false</c> —
    /// NOT publishable, and the route answers 404 for it, identically for every caller.
    ///
    /// <para>The flag existed before issue #587 but was read NOWHERE — set at two sites, consulted
    /// at zero — so every collection registered anywhere on the mesh was fetchable by URL merely by
    /// existing. It is now the mount check: registering a collection makes it available to layout
    /// areas, autocomplete and the file browser; declaring it here is the separate, deliberate act
    /// of publishing its bytes over HTTP.</para>
    ///
    /// <para>A published collection is still fully ACCESS-CONTROLLED: the route resolves the owning
    /// node and asks that node's hub for the collection with a <c>GetDataRequest</c>, which carries
    /// <c>[RequiresPermission(Read)]</c>. Publishing decides <i>reachable</i>, never
    /// <i>readable</i>. Nothing is served on the public <c>/static</c> route any more — that carries
    /// build assets only (<see cref="StaticAssetMount"/>).</para>
    ///
    /// <para>The <c>bool</c> type-default is <c>false</c>, which is also the safe value, so the
    /// wire-default suppression noted on <see cref="IsEditable"/> can only ever drop a
    /// <c>false</c> — a dropped value fails CLOSED.</para>
    /// </summary>
    public bool IsStatic { get; set; }

    /// <summary>
    /// Whether this collection should be visible to child nodes in the hierarchy.
    /// When false, only the node that owns the collection can see it.
    /// <para>Default <c>false</c> for the same wire-default reason as <see cref="IsEditable"/>:
    /// keep the C# initializer matching <c>bool</c>'s type-default so <c>false</c> isn't
    /// silently flipped to <c>true</c> across the hub boundary. Set <c>= true</c>
    /// explicitly at callsites that want the collection inherited by children.</para>
    /// </summary>
    public bool ExposeInChildren { get; set; }

    /// <summary>
    /// Additional provider-specific settings. <see cref="IReadOnlyDictionary{TKey,TValue}"/>
    /// so callers can pass either a <c>Dictionary&lt;,&gt;</c> literal or an
    /// <c>ImmutableDictionary&lt;,&gt;</c> without converting.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Settings { get; set; }

    /// <summary>
    /// This config as a BORROWED registration: another node's collection that a hub registers in
    /// its own content service under a qualified name (<c>{node}/{collection}</c>) only so that it
    /// can move bytes through it — an upload, a listing, an export, a staging transfer.
    ///
    /// <para>🚨 A borrowed registration is never child-visible. The hub that borrows is very often
    /// the ROOT hub (an MCP session, a kernel script, the mail assistant), and every node hub
    /// inherits the root's child-visible collections: a qualified copy that kept the owner's
    /// <c>ExposeInChildren = true</c> put every partition anyone had uploaded to on every node's
    /// Files page, one file browser per borrowed partition. The named lookup the borrower uses
    /// (<c>GetCollectionConfig</c>) does not filter on the flag, so hiding it costs the borrower
    /// nothing.</para>
    /// </summary>
    public ContentCollectionConfig Borrowed(string qualifiedName, Address owner) =>
        this with { Name = qualifiedName, Address = owner, ExposeInChildren = false };
}
