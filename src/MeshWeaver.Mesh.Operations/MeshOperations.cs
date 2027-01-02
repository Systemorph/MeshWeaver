using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using MeshWeaver.ContentCollections;
using MeshWeaver.ContentCollections.Indexing;
using MeshWeaver.Data;
using MeshWeaver.Hosting;
using MeshWeaver.Hosting.Persistence.Parsers;
using MeshWeaver.Markdown;
using MeshWeaver.Layout;
using MeshWeaver.Domain;
using MeshWeaver.Graph;
using MeshWeaver.Graph.Configuration;
using MeshWeaver.Graph.Security;
using MeshWeaver.Mesh;
using MeshWeaver.Kernel;
using MeshWeaver.Mesh.Activity;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Threading;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// 🚨 The NAMESPACE is part of the binary contract, and it does NOT follow the assembly.
// A module compiled earlier holds a TypeRef to `MeshWeaver.AI.MeshOperations` scoped to the
// `MeshWeaver.AI` AssemblyRef. Moving the type to this assembly is survivable — a
// [TypeForwardedTo] in MeshWeaver.AI redirects that TypeRef here — but ONLY while the full
// type NAME is unchanged, because a forwarder cannot rename. Renaming the namespace to
// `MeshWeaver.Mesh` (#2283) is what took the /mcp surface down in #2370: every tool call
// died with `TypeLoadException: Could not load type 'MeshWeaver.AI.MeshOperations'`.
// Do not "tidy" this namespace. See MeshWeaver.Mesh.Operations/README.md.
namespace MeshWeaver.AI;

/// <summary>
/// Shared mesh operations for AI agents and MCP tools.
///
/// **Every public method returns <see cref="IObservable{T}"/>, never <see cref="Task{T}"/>.**
/// This is deliberate — the mesh is an actor-hub system and `await` on hub-backed work
/// deadlocks. Callers subscribe to drive work (<c>.Subscribe(onNext, onError)</c>) or
/// bridge at an external boundary (<c>.FirstAsync().ToTask()</c>) — never inside hub
/// flow. See CLAUDE.md "NOTHING ASYNC EVER".
/// </summary>
public partial class MeshOperations
{
    private readonly IMessageHub hub;
    private readonly ILogger<MeshOperations> logger;
    private readonly IMeshService mesh;

    /// <summary>
    /// Callback invoked when a node is created, updated, or patched.
    /// Provides path and version before/after for tracking document changes per thread message.
    /// </summary>
    public Action<NodeChangeEntry>? OnNodeChange { get; set; }

    /// <summary>
    /// Creates the operations facade over a message hub, resolving the logger and
    /// <c>IMeshService</c> from the hub's service provider.
    /// </summary>
    /// <param name="hub">The message hub whose services and address back every mesh operation.</param>
    public MeshOperations(IMessageHub hub)
    {
        this.hub = hub;
        this.logger = hub.ServiceProvider.GetRequiredService<ILogger<MeshOperations>>();
        this.mesh = hub.ServiceProvider.GetRequiredService<IMeshService>();
    }

    /// <summary>
    /// 🚨 <b>The hub every request/response exchange on this facade is ISSUED FROM
    /// (<see href="https://github.com/Systemorph/MeshWeaver/issues/1140">#1140</see>).</b>
    ///
    /// <para><see cref="hub"/> is whatever hub constructed this facade, and for the AI/agent surface
    /// that is the DI-injected <see cref="IMessageHub"/> — which in the mesh's ROOT container IS the
    /// ROUTER. That is not an inference: production named this exact class on 2026-09-16 01:10:13Z,
    /// <c>ROUTER_TRAFFIC ORIGIN: DisposeRequest was POSTED with the mesh hub as sender … at
    /// MeshWeaver.AI.MeshOperations+&lt;&gt;c__DisplayClass95_0.&lt;RecycleCore&gt;b__3</c>
    /// (<see href="https://github.com/Systemorph/MeshWeaver/issues/4463">#4463</see>). Every OTHER
    /// exchange this facade issues leaves from the same field, so every one of them puts the router
    /// on an end too — the request reaches the node's hub stamped <c>Sender = mesh/{id}</c> and the
    /// reply is addressed straight back at <c>mesh/{id}</c>, which is #1140's receiver-side pair
    /// verbatim (<c>RawJson has the mesh hub as sender … target: &lt;node path&gt;</c>).</para>
    ///
    /// <para><b>Why THIS seam and not <see cref="MeshExtensions.NodeOperationIssuingHub"/>.</b>
    /// Every exchange left on this facade is one the ISSUING hub does not execute: the work runs on
    /// the TARGET (a per-node hub) and this hub is only the mailbox its reply lands in, under a
    /// bounded deadline with a person or an agent waiting. <c>portal/reads-{meshId}</c> registers NO
    /// handlers, so its block only ever dispatches those replies, whereas the node-operation hub
    /// runs every create/upsert in the mesh one turn at a time — a reply queued behind a bulk
    /// install or a bake is #2901's ~10.3 s-then-503. Node MUTATIONS are the other case and do use
    /// the node-operation seam; on this facade the one that remains is <c>RecycleCore</c>'s
    /// <c>DisposeRequest</c>, which names it at the call site.</para>
    ///
    /// <para>Both seams are the IDENTITY FUNCTION for every hub whose address type is not the mesh
    /// type, so the MCP session / portal / per-node callers that dominate this surface are
    /// byte-for-byte unaffected. Cached like <c>MeshService.IssuingHub</c>: the parent chain is
    /// stable for this facade's lifetime — 🚨 but the HUB is not, so the cache is REVALIDATED on
    /// every read rather than resolved once (see <see cref="ReadHub"/>). The ADDRESS is the
    /// stable thing; the activation behind it is not.</para>
    /// </summary>
    private IMessageHub? readHub;

    /// <summary>
    /// 🚨 <b>A cached hub REFERENCE has to be revalidated.</b> The previous form was
    /// <c>readHub ??= hub.ReadIssuingHub()</c>, which pins one activation of
    /// <c>portal/reads-{meshId}</c> for this facade's whole lifetime. A hub past <c>Started</c> can
    /// serve nothing — its intake refuses every delivery and a direct <c>Observe(...)</c> faults —
    /// so once that activation dies every read this facade issues is answered <i>"hub … is shutting
    /// down"</i> for as long as the facade lives.
    ///
    /// <para><b>The registry's retire-and-replace does not reach it</b>
    /// (Systemorph/MeshWeaver#5136): that takes a hub at <c>RunLevel &gt;= ShutDown</c> out from
    /// under its ADDRESS so the next LOOKUP mints a successor, which does nothing for a reference
    /// already sitting in a field. Revalidating at the read is the other half of the same repair.
    /// Below <c>ShutDown</c> the re-ask deliberately resolves the SAME hub and the caller gets the
    /// documented transient NACK exactly as before; only past it does it get a successor. Not a
    /// retry and not a watchdog — nothing re-posts and nothing polls.</para>
    ///
    /// <para>🚨 The seam call stays INSIDE this expression rather than behind a helper method, for
    /// the reason <c>MeshService.IssuingHub</c> spells out: the router-origin ratchet binds a post's
    /// receiver to a seam call it can SEE in the same file, and it does not follow a method call.
    /// </para>
    /// </summary>
    private IMessageHub ReadHub => readHub = UsableReadHub ?? hub.ReadIssuingHub();

    /// <summary>
    /// The cached read hub while it can still serve, otherwise <c>null</c> so <see cref="ReadHub"/>
    /// resolves again. <c>RunLevel &gt; Started</c> covers the phased shutdown; <c>IsDisposing</c>
    /// covers the window where <c>Dispose()</c> has been entered and the run level has not advanced
    /// yet. A hub at <c>Starting</c> is deliberately NOT winding down.
    /// </summary>
    private IMessageHub? UsableReadHub =>
        readHub is { IsDisposing: false, RunLevel: <= MessageHubRunLevel.Started } cached
            ? cached
            : null;

    /// <summary>
    /// Looks up the cached compilation error for the owning NodeType of <paramref name="node"/>.
    /// - If <paramref name="node"/> is a NodeType definition (Content is
    ///   <see cref="Graph.Configuration.NodeTypeDefinition"/> OR <c>NodeType</c>
    ///   field equals the meta-type marker <see cref="MeshNode.NodeTypePath"/>),
    ///   checks its own path.
    /// - Otherwise checks the NodeType's path.
    /// Returns <c>null</c> if no error is recorded.
    /// </summary>
    private IObservable<string?> LookupCompilationError(MeshNode node)
    {
        // NodeType==MeshNode.NodeTypePath catches the case where Content arrived
        // as a JsonElement (per-node hub didn't have NodeTypeDefinition in its
        // TypeRegistry, so polymorphic deserialisation fell back) — without
        // this check, we'd look up the meta-NodeType "NodeType" and miss the
        // actual broken-type error cached against the node's own path.
        var isNodeTypeDef = node.Content is Graph.Configuration.NodeTypeDefinition
            || string.Equals(node.NodeType, MeshNode.NodeTypePath, StringComparison.Ordinal);
        var nodeTypePath = isNodeTypeDef ? node.Path : node.NodeType;
        if (string.IsNullOrEmpty(nodeTypePath))
            return Observable.Return<string?>(null);

        // Fast path: the input node IS the settled NodeType MeshNode. Pre-settle
        // states (Pending/Compiling/Unknown) fall through to the stream so we
        // wait for the CompileWatcher's write-back rather than report a stale
        // null error.
        if (isNodeTypeDef
            && node.Content is Graph.Configuration.NodeTypeDefinition ownDef
            && IsSettled(ownDef))
            return Observable.Return<string?>(ownDef.CompilationError);

        // Static fast path: the NodeType is a framework-bundled built-in registered via
        // AddMeshNodes (Markdown, Code, Thread, test AddMeshNodes types, …). There is no
        // per-NodeType hub, no NodeTypeDefinition and no CompileWatcher, so a compilation
        // error cannot exist — and the settle-wait below can never be satisfied: it would
        // only ever burn the full 5 s timeout on EVERY successful Get of a node with a
        // built-in NodeType (a 5 s latency tax on agent/MCP get in prod, and ~120 s of
        // pure timeout across the AI.Test suite). Mirrors GetDiagnostics' FindStaticNode
        // fast path below.
        if (hub.ServiceProvider.FindStaticNode(nodeTypePath) is not null)
            return Observable.Return<string?>(null);

        // Slow path: subscribe to the NodeType's live stream, wait for a
        // settled CompilationStatus emission, then read the CompilationError.
        return hub.GetWorkspace().GetMeshNodeStream(nodeTypePath)
            // JsonElement-tolerant settle check + error read: a degraded NodeType node
            // (Content stayed a JsonElement) still satisfies the wait and yields its real
            // error, instead of hanging to the 5s timeout then reporting a null error.
            .Where(n => IsSettled(ReadCompilationStatusFromNode(n)))
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(5))
            .Select(ReadCompilationError)
            .Catch<string?, Exception>(_ => Observable.Return<string?>(null));
    }

    /// <summary>
    /// Resolves @ prefix and normalises agent-emitted formatting noise.
    /// Models / autocomplete frequently wrap spaced filenames in quotes ("foo bar.docx",
    /// 'foo bar.docx'), put quotes around different segments, or include surrounding
    /// whitespace. None of those characters are legal mesh-path content, so we strip
    /// them regardless of position. Examples:
    ///   @graph/org1                                  → graph/org1
    ///   "@content/My File.md"                        → content/My File.md
    ///   @/Org/content/"My File.docx"                 → /Org/content/My File.docx
    ///   @/Org/"content/My File.docx"                 → /Org/content/My File.docx
    ///   @"/Org/content/My File.docx"                 → /Org/content/My File.docx
    ///   @/Org/content/'My File.docx'                 → /Org/content/My File.docx
    ///   "   @/Org/content/My File.docx   "           → /Org/content/My File.docx
    /// </summary>
    public static string ResolvePath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;

        // Strip surrounding/inner whitespace and quote characters in one pass.
        path = path.Trim();
        if (path.IndexOfAny(['"', '\'']) >= 0)
            path = path.Replace("\"", string.Empty).Replace("'", string.Empty);

        if (path.StartsWith("@"))
            return path[1..];
        return path;
    }

    /// <summary>
    /// Resolves a path relative to a caller's context path.
    /// Absolute paths (starting with @/ or /) are returned as-is.
    /// Relative paths (e.g., @content:file.docx, @MyChild) are prepended with <paramref name="contextPath"/>.
    /// Call this before <see cref="ResolvePath"/> whenever a tool accepts a user-supplied path
    /// — otherwise relative paths or bare names get shipped to the mesh unchanged and fail to route.
    ///
    /// <para>Takes the context as a STRING rather than the chat that carries it: the resolution is
    /// pure path arithmetic and the only thing it ever read off a chat was
    /// <c>chat.Context?.Context</c>. Keeping the parameter primitive is what lets this whole class
    /// live in the platform while agent chat lives in a module — see issue #2276.</para>
    /// </summary>
    public static string ResolveContextPath(string? contextPath, string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;

        // Strip surrounding quotes (autocomplete wraps spaced paths in quotes)
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
            path = path[1..^1];

        var raw = path.StartsWith("@") ? path[1..] : path;

        // Absolute path — starts with /
        if (raw.StartsWith("/"))
            return "@" + raw[1..]; // strip the leading / and re-add @

        // Already looks absolute (contains a colon with address before it, like OrgA/content:file)
        var colonIndex = raw.IndexOf(':');
        if (colonIndex > 0)
        {
            var beforeColon = raw[..colonIndex];
            if (beforeColon.Contains('/'))
                return path; // already absolute
        }
        else if (raw.Contains('/'))
        {
            // No colon, has slashes — check if it starts with a UCR prefix (content/file.md)
            var firstSlash = raw.IndexOf('/');
            if (firstSlash > 0)
            {
                var firstSegment = raw[..firstSlash];
                if (Data.UcrPrefixResolver.PrefixToAreaMap.ContainsKey(firstSegment))
                {
                    // Relative unified path like "content/My Report.md" — prepend context
                    if (!string.IsNullOrEmpty(contextPath))
                        return PrependContext(contextPath, raw);
                    return path;
                }
            }

            // Multi-segment path like "OrgA/Doc" — likely absolute already
            return path;
        }

        // Relative path — prepend context
        if (string.IsNullOrEmpty(contextPath))
            return path; // no context, return as-is

        // For unified refs like "content:file.docx", prepend context as address
        if (colonIndex > 0)
            return PrependContext(contextPath, raw);

        // For simple names like "MyChild", prepend context
        return PrependContext(contextPath, raw);
    }

    /// <summary>
    /// Prepends the chat context to a relative path — unless the path ALREADY IS the context (or
    /// already starts with it at a segment boundary), in which case it is already absolute and
    /// prepending would double it.
    ///
    /// <para>🚨 The doubling this guards against is not hypothetical: it produced
    /// <c>felice.buergi/felice.buergi</c> on memex-cloud (#1469). The chat context chip for a user
    /// sitting on their own home page is their PARTITION ROOT — a SINGLE segment — and
    /// <see cref="ResolveContextPath"/> treats any single-segment token as relative (only a token
    /// containing '/' takes the "multi-segment ⇒ already absolute" exit above). So the context path
    /// shipped as an attachment came back through this method as <c>{context}/{context}</c>: a node
    /// that cannot exist, whose <c>SubscribeRequest</c> the router answers <c>NotFound</c>. Every
    /// user whose context is a sub-node (<c>ACME/Doc/…</c>) escapes earlier, which is why only
    /// home-page chatters ever hit it.</para>
    ///
    /// <para>Same guard, same reason as <c>PathUtils.ResolveRelativePath</c>'s self-prefix check.
    /// The trailing '/' makes it a SEGMENT match, so a sibling like <c>ACMEArchive</c> under
    /// context <c>ACME</c> still resolves against the context rather than false-matching.</para>
    /// </summary>
    private static string PrependContext(string contextPath, string raw) =>
        raw == contextPath || raw.StartsWith(contextPath + "/", StringComparison.Ordinal)
            ? "@" + raw
            : $"@{contextPath}/{raw}";

    /// <summary>
    /// Reads a node (or, for a <c>path/*</c> query, its direct children) and returns it as a
    /// JSON string. Resolves <c>@</c>/quote noise and Unified-Path prefixes first; surfaces a
    /// recorded NodeType compilation error alongside the node, or an <c>"Error: …"</c>/<c>"Not found: …"</c> string.
    /// </summary>
    /// <param name="path">The node path to read, or a <c>path/*</c> form to list children.</param>
    /// <returns>A cold observable emitting the JSON payload or a descriptive error string.</returns>
    public IObservable<string> Get(string path)
    {
        logger.LogInformation("Get called with path={Path}", path);

        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return("Error: path is required.");

        var resolvedPath = ResolvePath(path);
        if (string.IsNullOrWhiteSpace(resolvedPath))
            return Observable.Return("Error: path is required.");

        // 🚨 Captured HERE, on the caller's thread, and handed down to every read below — several of
        // them run inside the continuation of an earlier response, where the ambient identity is
        // the delivering thread's, not the caller's (MeshWeaver#6570).
        var caller = CaptureCaller();

        // Handle children query (path/*) — Query emits a QueryResultChange whose
        // Initial change contains every matching child in a single batch. Take(1) completes
        // the stream as soon as the first snapshot arrives; no await, no FromAsync bridge.
        if (resolvedPath.EndsWith("/*"))
        {
            var parentPath = resolvedPath[..^2];
            return mesh.Query<MeshNode>(MeshQueryRequest.FromQuery($"namespace:{parentPath}"))
                .Take(1)
                .Select(change =>
                {
                    var list = change.Items
                        .Select(node => (object)new { node.Path, node.Name, node.NodeType, node.Icon })
                        .ToImmutableList();
                    return ToolAnswerJson.Serialize(list, hub.JsonSerializerOptions);
                })
                .Catch((Exception ex) =>
                {
                    logger.LogWarning(ex, "Error getting data at path {Path}", resolvedPath);
                    return Observable.Return($"Error: {ex.Message}");
                });
        }

        // MCP-documented AREA-READ route `{path}/area/{Name[/Id]}` (McpMeshPlugin.Get docs).
        // Routed through the same one-shot client-hub subscription RenderArea uses
        // (GetRemoteStream + materialised-frame wait + Finally-dispose), so the payload is
        // the SETTLED control tree — never the base-frame shell a raw first emission
        // carries. Before this route existed, the path fell through to FetchNode on the
        // full "{path}/area/Name" string and always returned "Not found: …".
        if (TryParseAreaRoute(resolvedPath, out var areaNodePath, out var routeArea, out var routeAreaId))
            return GetAreaRoute(resolvedPath, areaNodePath, routeArea, routeAreaId, caller);

        // Image content files: return the AI description (the file's Document node) instead of the raw
        // bytes. When the file has been indexed its Document carries {Name, Summary}; otherwise fall
        // through to the normal read, which returns a short placeholder — never the bytes (issue #379).
        if (TryGetContentImagePath(resolvedPath, out var imgCollectionPath, out var imgFilePath))
        {
            var documentPath = DocumentPaths.For(imgCollectionPath, imgFilePath);
            // Short timeout: a missing Document (image not yet indexed, or indexing disabled) maps to
            // null and falls through to the guarded file read — don't make an image get hang.
            // Absent AND Unavailable both fall through to the guarded file read — deliberately.
            // This lookup is a best-effort ENRICHMENT, not the answer to the user's question: the
            // fallback read below produces the real verdict (and will itself report unavailability
            // honestly if the mesh is degraded). Reporting "unavailable" here would replace a
            // perfectly good answer with an error.
            return FetchNode(documentPath, caller, timeoutSeconds: 3)
                .SelectMany(doc => doc.Node is not null
                    ? Observable.Return(ToolAnswerJson.Serialize(doc.Node, hub.JsonSerializerOptions))
                    : ReadNodeOrUnified(resolvedPath, caller));
        }

        return ReadNodeOrUnified(resolvedPath, caller);
    }

    /// <summary>
    /// The core single-node / unified-reference read: resolves a UCR path (content/data/schema/area/…)
    /// or falls back to an authoritative node read. Factored out of <see cref="Get"/> so the image
    /// branch can reuse it as its "no Document yet" fallback.
    /// </summary>
    private IObservable<string> ReadNodeOrUnified(string resolvedPath, AccessContext caller)
    {
        // `caller` was captured by Get on the caller's thread: this method can itself run inside a
        // continuation (the image branch's fallback), where the ambient identity is not the
        // caller's. It decides both the node read's gate and the User-PII projection below.

        // Single-node content read via GetDataRequest + MeshNodeReference + hub.Observe(...).
        // See Doc/Architecture/CqrsAndContentAccess.md — queries are for sets only.
        // 🚨 As the CALLER (ReadAs): the unified read posts its GetDataRequest when it is
        // SUBSCRIBED, and the post carries the identity ambient at that moment — which, for an
        // observable built by one principal and subscribed under another, is not the caller's.
        return ReadAs(caller, () => TryResolveUnifiedPath(resolvedPath))
            .SelectMany(unified =>
            {
                // A unified (UCR) interpretation that ERRORS may be shadowing a real node whose
                // own path contains a UCR keyword as an interior segment: Document nodes live at
                // {collection}/_Documents/{slug}, and the collection segment ("content") is a UCR
                // keyword — the unified read hijacks the path and fails with "Content collection
                // '_Documents' not found". The node namespace is authoritative: on a unified
                // error, fall back to the node read and surface the unified error only when no
                // node exists at the full path either.
                var unifiedError = unified is not null
                    && unified.StartsWith("Error:", StringComparison.Ordinal) ? unified : null;
                if (unified is not null && unifiedError is null)
                    return Observable.Return(unified);

                return FetchNode(resolvedPath, caller).SelectMany(outcome =>
                {
                    // 🚨 UNAVAILABLE ≠ absent (#974). The broken-NodeType fallback below ends in
                    // "Not found: {path}", so routing a stalled read into it would state, falsely
                    // and specifically, that the node does not exist.
                    if (outcome.IsUnavailable)
                        return Observable.Return(UnavailableMessage(resolvedPath, outcome.UnavailableReason!));

                    var node = outcome.Node;
                    if (node is null)
                        return unifiedError is not null
                            ? Observable.Return(unifiedError)
                            : GetWithBrokenNodeTypeFallback(resolvedPath, caller);
                    // Redact PII (email) on a User node for a reader who is neither the subject
                    // nor a global admin — the User node is world-readable, so its content reaches
                    // every authenticated caller (issue #471). Non-User nodes pass through unchanged.
                    return UserPiiRedaction.RedactEmailForReader(hub, node, caller)
                        // A page carries its text and, often, a stored rendering of it. An agent reads the
                        // text; the rendering only repeats it, or — on a node stored before #10529 —
                        // says what the page USED to say.
                        .Select(MarkdownBody.WithoutStoredRendering)
                        .SelectMany(readable => LookupCompilationError(readable)
                            .Select(compileError => compileError != null
                                ? ToolAnswerJson.Serialize(
                                    new { node = readable, compilationError = compileError },
                                    hub.JsonSerializerOptions)
                                : ToolAnswerJson.Serialize(readable, hub.JsonSerializerOptions)));
                });
            })
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Error getting data at path {Path}", resolvedPath);
                return Observable.Return($"Error: {ex.Message}");
            });
    }

    /// <summary>Raster image extensions whose <c>get</c> is routed to the file's Document node.</summary>
    private static readonly ImmutableHashSet<string> ImageExtensions = ImmutableHashSet.Create(
        StringComparer.OrdinalIgnoreCase,
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".tiff", ".tif");

    /// <summary>
    /// Detects a <c>{node}/content/{file}</c> (or legacy <c>{node}/content:{file}</c>) path pointing at
    /// an IMAGE in the default <c>content</c> collection, and returns the qualified collection path
    /// (<c>{node}/content</c>) and the file path within it. These feed <see cref="DocumentPaths.For"/>
    /// so <see cref="Get"/> can return the image's Document (name + AI description) instead of its bytes.
    /// Scoped to the <c>content</c> collection; named collections (and the <c>_Documents</c> subtree
    /// itself) fall through to the normal read (which still guards against dumping raw bytes).
    /// </summary>
    internal static bool TryGetContentImagePath(string resolvedPath, out string collectionPath, out string filePath)
    {
        collectionPath = string.Empty;
        filePath = string.Empty;
        if (string.IsNullOrWhiteSpace(resolvedPath))
            return false;

        // Locate the 'content' collection segment, in either the slash ("/content/") or the legacy
        // colon ("/content:") form.
        const string slashMarker = "/content/";
        const string colonMarker = "/content:";
        int markerIdx = resolvedPath.IndexOf(slashMarker, StringComparison.Ordinal);
        int markerLen = slashMarker.Length;
        if (markerIdx < 0)
        {
            markerIdx = resolvedPath.IndexOf(colonMarker, StringComparison.Ordinal);
            markerLen = colonMarker.Length;
        }
        if (markerIdx <= 0)
            return false;

        var node = resolvedPath[..markerIdx];
        var file = resolvedPath[(markerIdx + markerLen)..].TrimStart('/');
        if (node.Length == 0 || file.Length == 0)
            return false;

        // Never route the Document nodes themselves back into a Document lookup.
        if (file.StartsWith(DocumentPaths.DocumentsSubNamespace + "/", StringComparison.Ordinal))
            return false;

        if (!ImageExtensions.Contains(System.IO.Path.GetExtension(file)))
            return false;

        collectionPath = $"{node}/{ContentCollectionsExtensions.DefaultCollectionName}";
        filePath = file;
        return true;
    }

    /// <summary>
    /// Fallback when <see cref="FetchNode"/> returned <c>null</c> — typically a
    /// broken-NodeType path whose per-node hub couldn't activate (compilation
    /// failed) and whose <see cref="GetDataRequest"/> timed out after 10s.
    ///
    /// <para>If the NodeType MeshNode carries a recorded
    /// <see cref="Graph.Configuration.NodeTypeDefinition.CompilationError"/>,
    /// the catalog still has the node's stored definition
    /// even though its hub is broken. We read it via a one-shot
    /// <c>Query</c> snapshot as the documented exception to
    /// "queries are for sets only" (see <c>Doc/Architecture/CqrsAndContentAccess.md</c>):
    /// the live content is unreachable, the catalog snapshot is the best we
    /// have, and the wrapped response surfaces the compile error so callers
    /// (code-authoring agents, MCP, UI overlays) can fix the source instead of seeing a
    /// generic "Not found".</para>
    /// </summary>
    private IObservable<string> GetWithBrokenNodeTypeFallback(string resolvedPath, AccessContext caller)
    {
        // Read the NodeType MeshNode directly — the snapshot carries the
        // CompilationError if compilation has failed at least once.
        // 🚨 As the CALLER (ReadAs): this runs inside FetchNode's continuation, where the ambient
        // identity is not the caller's, and the stream cache's read gate takes its identity at
        // subscribe time (MeshWeaver#6570). A denied read faults, the Catch below maps it to null,
        // and the answer is the same "Not found" an absent node gets.
        return ReadAs(caller, () => hub.GetWorkspace().GetMeshNodeStream(resolvedPath))
            .Where(n => n is not null)
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(5))
            .Catch<MeshNode?, Exception>(_ => Observable.Return<MeshNode?>(null))
            // 🚨 A stream that COMPLETES EMPTY is an answer too — the cache answers a path that can
            // never hold a node (a transient probe's address, a pod-hub address — #5120) with an
            // empty stream. Without this, Take(1) completed with no value, the SelectMany below
            // never ran, and `get` returned NOTHING at all instead of "Not found".
            .DefaultIfEmpty(null)
            .SelectMany(node =>
            {
                var compileError = node.ContentAs<Graph.Configuration.NodeTypeDefinition>(hub.JsonSerializerOptions)?.CompilationError;
                if (string.IsNullOrEmpty(compileError))
                    return Observable.Return($"Not found: {resolvedPath}");

                // Live Query — first emission carries the snapshot; the catalog
                // is the source of truth here (the per-node hub is broken by
                // definition, so live content is unreachable).
                return ReadAs(caller, () => mesh.Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{resolvedPath}")))
                    .Select(c => c.Items.FirstOrDefault())
                    .Select(qn => qn is null
                        ? $"Not found: {resolvedPath}"
                        : ToolAnswerJson.Serialize(
                            new { node = qn, compilationError = compileError },
                            hub.JsonSerializerOptions))
                    .Catch((Exception ex) =>
                    {
                        logger.LogWarning(ex,
                            "Catalog fallback for broken NodeType at {Path} failed", resolvedPath);
                        return Observable.Return(ToolAnswerJson.Serialize(
                            new { compilationError = compileError, error = "Catalog read failed: " + ex.Message },
                            hub.JsonSerializerOptions));
                    });
            });
    }

    /// <summary>
    /// Renders a layout area of the node at <paramref name="path"/> and returns the first
    /// fully-materialised <c>{areas, data}</c> frame as raw JSON — byte-identical to the Full
    /// <c>DataChangedEvent</c> snapshot a live gRPC/SignalR client folds (same hub serializer
    /// options: <c>$type</c> discriminators, JSON-encoded <c>InstanceCollection</c> keys), so an
    /// SSR consumer can seed its client-side area source without translation.
    ///
    /// <para>Uses the SAME server-side primitive the Blazor portal binds a remote area with
    /// (<c>GetRemoteStream&lt;JsonElement, LayoutAreaReference&gt;</c> — see
    /// <c>LayoutAreaView.BindStream</c>), waits until the requested area's control has
    /// materialised (following the default-area <c>areas[""]</c> NamedArea indirection the base
    /// frame statically seeds), takes that single frame, and DISPOSES the stream via
    /// <c>Finally</c> — the subscription never outlives the call on any path: completion,
    /// fault, timeout, or caller unsubscribe (HTTP client abort).</para>
    ///
    /// <para>Error contract: <c>"Not found: …"</c> when the path resolves to nothing AND when the
    /// owner refuses the caller's read (an RLS denial faults the remote stream; answering it as
    /// "Access denied" would disclose that a node exists at the path), <c>"Error: …"</c> for every
    /// other failure surfaced by the subscribe. A timeout
    /// faults the observable with <see cref="TimeoutException"/> so transports can map it
    /// distinctly (REST maps it to a 504-style JSON error instead of the sentinel).</para>
    /// </summary>
    /// <param name="path">Node path, or URL-shaped <c>{path}/{area}/{id}</c> — the unmatched
    /// remainder fills area/id when they are not passed explicitly (same split as <c>AreaPage</c>).</param>
    /// <param name="area">Layout area name; null/empty renders the node's DEFAULT area (the
    /// frame then carries the <c>areas[""]</c> indirection to the resolved area).</param>
    /// <param name="id">Optional area instance id.</param>
    /// <param name="timeoutSeconds">Budget covering path resolution + the first materialised frame.</param>
    /// <returns>A cold observable emitting the wire JSON frame or a descriptive error string;
    /// faults with <see cref="TimeoutException"/> when the budget elapses.</returns>
    public IObservable<string> RenderArea(string path, string? area = null, string? id = null, int timeoutSeconds = 30)
    {
        logger.LogInformation("RenderArea called with path={Path} area={Area} id={Id}", path, area, id);

        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return("Error: path is required.");

        var resolvedPath = ResolvePath(path).Trim('/');
        if (string.IsNullOrWhiteSpace(resolvedPath))
            return Observable.Return("Error: path is required.");

        var budget = TimeSpan.FromSeconds(timeoutSeconds);
        // A caller with no budget has already given up, so do NOTHING — not even resolve the path.
        // This is the degenerate half of the deadline rule enforced further down, split out so it
        // is DETERMINISTIC: leaving it to the outer `.Timeout(TimeSpan.Zero)` scheduled a
        // thread-pool timer that raced the pipeline, and whichever side lost still ran a
        // continuation that opened a layout-area stream nobody was waiting for.
        if (budget <= TimeSpan.Zero)
            return Observable.Throw<string>(new TimeoutException(
                $"RenderArea budget of {budget.TotalSeconds:0.###}s for '{resolvedPath}' is already "
                + "elapsed — nothing was rendered."));

        var pathResolver = hub.ServiceProvider.GetRequiredService<IPathResolver>();
        // 🚨 The CALLER, captured HERE at the public entry — not at subscribe time. A render is
        // subscribed wherever its consumer subscribes it, including inside another response's
        // continuation (the `{path}/area/…` route of Get), where the ambient identity is the
        // delivering thread's; captured there, the layout-area subscribe went out under a hub
        // principal and the owner rendered the area for a caller holding no Read (MeshWeaver#6570).
        var caller = CaptureCaller();
        return Observable.Defer(() =>
        {
            // 🚨 The budget is a DEADLINE, not merely the outer `.Timeout(...)` below. Timeout
            // faults the CALLER; it does not stop this pipeline. Rx disposal is unsynchronised, so
            // a resolution emission already in flight still runs its continuation — and that
            // continuation is the expensive, resource-ALLOCATING half: GetRemoteStream mints a
            // `sync/` hub and posts a SubscribeRequest that WAKES a cold per-node hub. Opened
            // after the budget is gone, that subscribe is owned by nobody: the caller has already
            // been faulted, so the reply is awaited by no one and the request parks on the target's
            // DataContextInit/Initialize/MeshNodeInit gates (issue #1613 — reported as a leaked
            // callback, and in a portal an orphaned sync hub + heartbeat per abandoned render).
            // So the remaining budget is re-checked at the last instant before committing to it.
            var startedAt = Stopwatch.GetTimestamp();
            // The remote-stream creation below happens inside a reactive continuation on a hub
            // scheduler where the AsyncLocal context is wiped or hub-shaped; the caller captured at
            // the entry is re-applied there, or the SubscribeRequest would carry that identity and
            // bypass the owner's RLS read gate — a denied caller would receive the rendered content.
            return pathResolver.ResolvePath(resolvedPath)
                .Take(1)
                .SelectMany(resolution => RenderResolvedArea(
                    resolution, resolvedPath, area, id, caller, startedAt, budget));
        })
            .Timeout(budget)
            .Catch((Exception ex) =>
            {
                // A timeout stays a FAULT (transports map it to a gateway timeout); everything
                // else surfaces through the standard "Error: …" sentinel contract.
                if (ex is TimeoutException)
                    return Observable.Throw<string>(ex);
                // 🚨 A REFUSED render answers exactly what an absent path answers. The owner's
                // refusal names the path ("Access denied: … on '{path}'"), and handing that on told
                // a caller who may not read the node that one exists there.
                if (IsAccessDenial(ex))
                {
                    logger.LogInformation("RenderArea DENIED for {Path} — answered as absent", resolvedPath);
                    return Observable.Return($"Not found: {resolvedPath}");
                }
                logger.LogWarning(ex, "RenderArea failed for {Path}", resolvedPath);
                return Observable.Return($"Error: {ex.Message}");
            });
    }

    /// <summary>
    /// Second half of <see cref="RenderArea"/>: builds the <see cref="LayoutAreaReference"/> from
    /// the resolution + explicit arguments and opens the one-shot area stream under the captured
    /// caller identity — unless the budget handed down from <see cref="RenderArea"/> is already
    /// spent, in which case it faults WITHOUT opening the stream (see the deadline note there).
    /// </summary>
    private IObservable<string> RenderResolvedArea(
        AddressResolution? resolution,
        string resolvedPath,
        string? area,
        string? id,
        AccessContext caller,
        long startedAt,
        TimeSpan budget)
    {
        if (resolution is null)
            return Observable.Return($"Not found: {resolvedPath}");

        // Path resolution falls back to the CLOSEST ANCESTOR, leaving unmatched segments
        // as the remainder. When the caller passed area/id explicitly, a non-empty
        // remainder means the NODE path itself did not resolve (e.g. "TestData/garbage"
        // resolved to "TestData") — surface Not found rather than silently rendering the
        // ancestor's area (the routing-fallback hazard FetchNode guards against too).
        if (!string.IsNullOrEmpty(resolution.Remainder)
            && (!string.IsNullOrEmpty(area) || !string.IsNullOrEmpty(id)))
            return Observable.Return($"Not found: {resolvedPath}");

        // Otherwise a URL-shaped path carries "{area}/{id}" as the remainder — the same
        // split the Blazor AreaPage applies (an unknown segment renders the framework's
        // visible "Area not found" control, exactly like the portal URL would).
        var (remainderArea, remainderId) = SplitAreaRemainder(resolution.Remainder);
        var effectiveArea = string.IsNullOrEmpty(area) ? remainderArea : area;
        var effectiveId = string.IsNullOrEmpty(id) ? remainderId : id;
        var reference = new LayoutAreaReference(
            string.IsNullOrEmpty(effectiveArea) ? null : effectiveArea)
        {
            Id = effectiveId ?? ""
        };

        // Defer so the stream opens on Subscribe (cold — no work without a subscriber)
        // and Finally guarantees disposal on every terminal path.
        return Observable.Defer(() =>
        {
            // 🚨 LAST GATE before the only step in this verb that allocates mesh resources. The
            // budget covers "path resolution + the first materialised frame" (see the parameter
            // doc), so once it is spent there is nothing left to buy by opening the stream — only
            // an orphaned `sync/` hub and a SubscribeRequest that wakes a cold per-node hub for a
            // caller who is already gone. Faulting here is what makes a non-positive budget
            // DETERMINISTIC (elapsed >= 0 always holds, so the stream is never opened) instead of
            // a race between the outer Timeout and this continuation.
            if (Stopwatch.GetElapsedTime(startedAt) >= budget)
                return Observable.Throw<string>(new TimeoutException(
                    $"RenderArea budget of {budget.TotalSeconds:0.###}s elapsed for '{resolvedPath}' "
                    + "before the layout-area stream could be opened."));

            // This factory runs inside a reactive continuation where the ambient AsyncLocal
            // identity is NOT the caller's. GetRemoteStream captures the ambient AccessContext
            // at stream creation (it stamps the SubscribeRequest's identity), so re-apply the
            // caller captured at the RenderArea boundary for the creation scope — otherwise the
            // subscribe would fall back to System and bypass the owner's RLS read gate.
            var accessService = hub.ServiceProvider.GetService<AccessService>();
            using var callerScope = accessService?.SwitchAccessContext(caller);
            // 🚨 SUBSCRIBED OFF THE ROUTER (#4614/#4615/#4617). `hub` is whatever hub built this
            // facade, and for the AI/agent surface that is the DI-injected IMessageHub — the
            // ROUTER (see ReadHub). A workspace is SCOPED PER HUB, so `hub.GetWorkspace()` would
            // open this layout-area stream on the router's workspace: the SubscribeRequest leaves
            // stamped `sender: mesh/{id}` (#4614), the owner then addresses its SubscribeAck
            // (#4615), every DataChangedEvent and the StreamEndedEvent (#4617) straight back at
            // `mesh/{id}` — because those are all posted to `request.Subscriber`, which IS the
            // subscribe's sender — and the router hosts the `sync/{streamId}` sub-hub and routes
            // every frame through its own action block for the life of the render.
            //
            // The remedy the ORIGIN report suggests — ReadIssuingHub() — is NOT available here and
            // would break data sync: `portal/reads-{meshId}` registers no handlers, so it has no
            // RouteStreamMessage route and no sync sub-hub, and the owner's fan-out would arrive
            // nowhere. The subscriber hub must be a data-wired actor; that is StreamSubscribingHub,
            // the identity function for every MCP-session / portal / per-node caller of this facade.
            var stream = hub.StreamSubscribingHub().GetWorkspace()
                .GetRemoteStream<JsonElement, LayoutAreaReference>(
                    (Address)resolution.Prefix, reference);
            if (stream is null)
                return Observable.Return(
                    $"Error: could not open a layout-area stream for {resolvedPath}.");
            return stream
                .Where(ci => IsAreaMaterialized(ci.Value, reference.Area))
                .Take(1)
                .Select(ci => ci.Value.GetRawText())
                .Finally(stream.Dispose);
        });
    }

    /// <summary>
    /// Renders markdown to HTML through the ONE server-side Markdig pipeline the Blazor
    /// <c>MarkdownView</c> binds (<see cref="MarkdownViewLogic.Render"/>) and returns the
    /// <c>{ html, codeSubmissions }</c> pair the view consumes — camelCase JSON matching the
    /// portal-next client's <c>renderMarkdown</c> contract.
    ///
    /// <para>The HTML keeps every interactive marker EMBEDDED verbatim — executable-code-cell
    /// toolbars, mermaid divs, layout-area (<c>@@</c>) embed divs, and the literal
    /// <c>__KERNEL_ADDRESS__</c> kernel placeholder (see
    /// <see cref="ExecutableCodeBlockRenderer.KernelAddressPlaceholder"/>) — so a remote React /
    /// portal-next client hydrates them into live views and substitutes its own kernel address,
    /// exactly as the native Blazor renderer does. This is why the client must reach the ONE
    /// parser and never its limited fallback: the Markdig pipeline emits raw-HTML blocks (doc hero
    /// banners) faithfully, whereas the fallback escapes them into literal source text.</para>
    /// </summary>
    /// <param name="markdown">The markdown source to render.</param>
    /// <param name="nodePath">The owning node path (nullable) — fills BOTH the collection
    /// (image-href base) and the current-node-path (UCR link base), the same way the Blazor view
    /// passes <c>Stream.Owner</c> + <c>NodePath</c>; null renders with no node context (e.g. the
    /// composer preview).</param>
    /// <returns>A cold observable emitting
    /// <c>{"html":…,"codeSubmissions":[{"id":…,"language":…,"code":…}…]}</c> (camelCase) or an
    /// <c>"Error: …"</c> sentinel.</returns>
    public IObservable<string> RenderMarkdown(string markdown, string? nodePath = null)
    {
        // Debug, not Information: this backs every markdown-bearing page render (doc hero banners,
        // composer preview) and can fire per debounced keystroke — Information would flood Loki.
        logger.LogDebug("RenderMarkdown called nodePath={NodePath} length={Length}",
            nodePath, markdown?.Length ?? 0);

        // Defer so the (synchronous, CPU-bound) Markdig parse runs on Subscribe — cold, like the
        // sibling verbs. No hub round-trip: the pipeline is pure, so this is safe on the request
        // thread that RunString bridges with .FirstAsync().ToTask(ct).
        return Observable.Defer(() =>
        {
            var result = MarkdownViewLogic.Render(markdown ?? string.Empty, nodePath, nodePath);

            // Build the envelope explicitly (like Search/QueryNodes) so the camelCase keys are
            // ALWAYS present and stable regardless of the hub serializer's ignore-condition — an
            // empty submissions list must still ship "codeSubmissions":[] rather than be dropped.
            var submissions = new JsonArray();
            foreach (var s in result.CodeSubmissions ?? [])
                submissions.Add(new JsonObject
                {
                    ["id"] = s.Id,
                    ["language"] = s.Language,
                    ["code"] = s.Code,
                });

            var payload = new JsonObject
            {
                ["html"] = result.Html,
                ["codeSubmissions"] = submissions,
            };
            return Observable.Return(ToolAnswerJson.Write(payload));
        })
        .Catch((Exception ex) =>
        {
            logger.LogWarning(ex, "RenderMarkdown failed for nodePath={NodePath}", nodePath);
            return Observable.Return($"Error: {ex.Message}");
        });
    }

    /// <summary>
    /// Parses the MCP-documented area-read route <c>{nodePath}/area/{Name[/Id]}</c>.
    /// The marker is the LAST exact <c>area</c> segment (ordinal, the documented casing) so
    /// a node path that itself contains an <c>area</c> segment still yields the deepest —
    /// i.e. correct — node-path/area split.
    /// <para>Only an <c>area</c> segment that lies WHOLLY BEFORE the first <c>':'</c> marks the
    /// route (#6815). The id after <c>{Name}/</c> is free text — a reference id like
    /// <c>url=https://github.com/x</c> carries colons — so a colon anywhere after the marker is
    /// part of the id, never a reason to drop the route. A colon at or before the marker is the
    /// legacy colon form (<c>{path}/area:Name</c>, <c>{path}/data:…</c>, <c>area:content:file</c>
    /// for the <c>$Content</c> areas): it is deliberately NOT parsed here and keeps flowing through
    /// <see cref="TryResolveUnifiedPath"/> unchanged. So is a colon that cuts a legacy keyword
    /// (<c>area</c>, <c>data</c>, <c>content</c>, …) even when an earlier, INTERIOR <c>area</c>
    /// segment of the node path precedes it: <c>Root/area/Child/area:Echo</c> is area <c>Echo</c>
    /// on <c>Root/area/Child</c>, never area <c>Child</c> on <c>Root</c>.</para>
    /// </summary>
    internal static bool TryParseAreaRoute(
        string resolvedPath, out string nodePath, out string? area, out string? id)
    {
        nodePath = string.Empty;
        area = null;
        id = null;

        // The segments eligible as the marker: every segment COMPLETED before the first colon.
        // With a colon, the last segment of the colon-free prefix is the one the colon cuts
        // (`area` in `{path}/area:Name`), so it is excluded — that is the legacy colon form.
        var colon = resolvedPath.IndexOf(':');
        var prefix = colon < 0 ? resolvedPath : resolvedPath[..colon];
        var prefixSegments = prefix.Split('/');

        // A colon that cuts a UCR keyword (`area:`, `data:`, `content:`, …) IS the legacy colon
        // form, wherever an `area` segment sits before it: `Root/area/Child/area:Echo/x` addresses
        // `Echo` on node `Root/area/Child`, so an INTERIOR `area` segment of the node path must not
        // be taken for the marker. Any other colon (`url=https://…`) belongs to a free-text id.
        if (colon >= 0 && IsLegacyColonKeyword(prefixSegments[^1]))
            return false;

        var lastEligible = colon < 0 ? prefixSegments.Length - 1 : prefixSegments.Length - 2;

        var segments = resolvedPath.Split('/');
        for (var i = lastEligible; i > 0; i--)
        {
            if (!string.Equals(segments[i], "area", StringComparison.Ordinal))
                continue;

            nodePath = string.Join('/', segments.Take(i));
            if (string.IsNullOrEmpty(nodePath.Trim('/')))
                return false; // no node path before the marker — not the area route

            var rest = segments.Skip(i + 1).ToImmutableList();
            // 🚨 Decoded ONCE here, exactly as the URL-shaped form (SplitAreaRemainder) and the
            // portal pages decode theirs: a link the platform builds carries the id in
            // WorkspaceReference.Encode form (`Acme%2FType%2FTest%2FTypeTests` — one segment), and
            // handed on raw that string reached the area as the id and named no node (the NodeType
            // Code page, measured 2026-11-05). An id given with raw slashes has no escape to decode.
            // The AREA is a name, never a path: it stays as written.
            area = rest.Count > 0 && rest[0].Length > 0 ? rest[0] : null;
            var restId = rest.Count > 1 ? string.Join('/', rest.Skip(1)).Trim('/') : string.Empty;
            id = restId.Length > 0 ? WorkspaceReference.DecodeAreaId(restId) : null;
            return true;
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="segment"/> — the path segment a <c>':'</c> cuts — is a keyword of the
    /// legacy colon form <c>{path}/{keyword}:{rest}</c>: <c>area</c> or a UCR prefix
    /// (<see cref="MeshWeaver.Data.UcrPrefixResolver.PrefixToAreaMap"/>).
    /// </summary>
    private static bool IsLegacyColonKeyword(string segment)
        => string.Equals(segment, "area", StringComparison.Ordinal)
           || Data.UcrPrefixResolver.PrefixToAreaMap.ContainsKey(segment);

    /// <summary>
    /// Serves the MCP <c>get {path}/area/{Name}</c> route: renders through the settled
    /// <see cref="RenderArea"/> pipeline, mapping a fault (incl. the timeout) onto the Get
    /// contract's <c>"Error: …"</c> string. When the area interpretation fails, a REAL node
    /// at the FULL path is authoritative and wins (the same interior-keyword-shadowing rule
    /// the UCR <c>content</c> fallback applies — see <c>DocumentNodeGetTest</c>); the area
    /// error surfaces only when no such node exists.
    /// </summary>
    private IObservable<string> GetAreaRoute(
        string fullPath, string nodePath, string? area, string? id, AccessContext caller) =>
        // 🚨 As the CALLER (ReadAs): RenderArea takes its identity when it is SUBSCRIBED, so a get
        // built by one principal and subscribed under another would render as the subscriber.
        ReadAs(caller, () => RenderArea(nodePath, area, id))
            .Catch((Exception ex) => Observable.Return($"Error: {ex.Message}"))
            .SelectMany(result =>
            {
                if (!result.StartsWith("Not found:", StringComparison.Ordinal)
                    && !result.StartsWith("Error:", StringComparison.Ordinal))
                    return Observable.Return(result);
                // Absent → keep the area's own error (it is the more specific answer). Unavailable
                // → say so, rather than letting the area's "Not found: …" stand as if the node
                // had been checked and found missing.
                return FetchNode(fullPath, caller).Select(outcome => outcome.IsUnavailable
                    ? UnavailableMessage(fullPath, outcome.UnavailableReason!)
                    : outcome.Node is null
                        ? result
                        : ToolAnswerJson.Serialize(outcome.Node, hub.JsonSerializerOptions));
            });

    /// <summary>
    /// Splits a path-resolution remainder into <c>(area, id)</c> — the same
    /// <c>{area}/{id}</c> split and area-id decode (<c>WorkspaceReference.Decode</c>) the Blazor <c>AreaPage</c> applies.
    /// </summary>
    private static (string? Area, string? Id) SplitAreaRemainder(string? remainder)
    {
        if (string.IsNullOrEmpty(remainder))
            return (null, null);
        var slashIndex = remainder.IndexOf('/');
        var (rawArea, rawId) = slashIndex >= 0
            ? (remainder[..slashIndex], remainder[(slashIndex + 1)..])
            : (remainder, (string?)null);
        return (
            (string?)WorkspaceReference.Decode(rawArea),
            rawId is null ? null : (string?)WorkspaceReference.Decode(rawId));
    }

    /// <summary>
    /// True when the frame carries the requested area's rendered control. The base frame a
    /// layout-area subscription emits first is a shell (progress marker + — for default-area
    /// subscriptions — the statically-seeded <c>areas[""]</c> NamedArea indirection, see
    /// <c>LayoutAreaHost.BuildInitialization</c>); first-paint fidelity means waiting for the
    /// frame where the resolved area's own control has landed. <c>InstanceCollection</c> keys
    /// ride JSON-encoded on the wire (<c>"Overview"</c> → property <c>"\"Overview\""</c>).
    /// </summary>
    private static bool IsAreaMaterialized(JsonElement store, string? requestedArea)
    {
        if (store.ValueKind != JsonValueKind.Object
            || !store.TryGetProperty(LayoutAreaReference.Areas, out var areas)
            || areas.ValueKind != JsonValueKind.Object)
            return false;

        var rootKey = requestedArea ?? string.Empty;
        if (!TryGetWireInstance(areas, rootKey, out var control))
            return false;

        // Default-area subscription: areas[""] points at the resolved area — require the
        // resolved area's control too, otherwise the SSR seed would render an empty indirection.
        if (rootKey.Length == 0
            && control.ValueKind == JsonValueKind.Object
            && (control.TryGetProperty("area", out var resolved)
                || control.TryGetProperty("Area", out resolved))
            && resolved.ValueKind == JsonValueKind.String
            && resolved.GetString() is { Length: > 0 } resolvedArea)
            return TryGetWireInstance(areas, resolvedArea, out _);

        return true;
    }

    /// <summary>
    /// The caller-facing sentence for a read that reached NO verdict (issue #974) — the honest
    /// counterpart to <c>"Not found: {path}"</c>.
    ///
    /// <para>It says three things on purpose, because the audience is usually a language model
    /// deciding what to do next: the existence of the node is UNKNOWN; this is explicitly not
    /// "not found"; and the recovery is to retry, never to create/delete/recreate. The old
    /// collapse produced the opposite instruction — a stalled read read as "this node is gone",
    /// which is an invitation to rebuild something that already exists.</para>
    ///
    /// <para>Not localized, by the same rule as every other tool-result sentinel here
    /// (<c>"Not found: …"</c>, <c>"Error: …"</c>): this surface is model-facing, and AGENTS.md
    /// keeps model-facing text in English so tool-calling does not degrade.</para>
    /// </summary>
    private static string UnavailableMessage(string path, string reason) =>
        $"{OperationSentinel.UnavailablePrefix} {path} — this read reached no verdict, so it is UNKNOWN whether this node "
        + "exists. This is NOT 'not found': do not create, delete or recreate anything on the "
        + $"strength of it. Retry shortly. Cause: {reason}";

    /// <summary>Reads one instance from a wire <c>InstanceCollection</c> object (JSON-encoded keys).</summary>
    private static bool TryGetWireInstance(JsonElement collection, string key, out JsonElement value)
    {
        if (collection.TryGetProperty(JsonSerializer.Serialize(key), out value)
            && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            return true;
        value = default;
        return false;
    }

    /// <summary>
    /// The identity a caller-facing read is decided for, captured SYNCHRONOUSLY at the public
    /// entry while the caller's <see cref="AccessService.Context"/> is still ambient — and then
    /// handed down explicitly, never re-read later (MeshWeaver#6570: a re-read inside a response
    /// continuation picked up the delivering thread's identity instead). An absent identity is
    /// <see cref="WellKnownUsers.Anonymous"/>, never System — see the note in
    /// <see cref="FetchNode"/>.
    /// </summary>
    private AccessContext CaptureCaller()
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        return accessService?.Context ?? accessService?.CircuitContext
            ?? new AccessContext { ObjectId = WellKnownUsers.Anonymous, Name = "Anonymous", IsVirtual = true };
    }

    /// <summary>
    /// Builds AND subscribes <paramref name="read"/> with <paramref name="caller"/> ambient, so a
    /// read gate that takes its identity at subscribe time (the mesh-node stream cache, the query
    /// row filter) decides for the caller even when this runs inside another read's continuation.
    /// </summary>
    private IObservable<T> ReadAs<T>(AccessContext caller, Func<IObservable<T>> read)
        => Observable.Create<T>(observer =>
        {
            var accessService = hub.ServiceProvider.GetService<AccessService>();
            using (accessService?.SwitchAccessContext(caller))
                return read().Subscribe(observer);
        });

    /// <summary>
    /// One-shot read of the MeshNode at <paramref name="resolvedPath"/> via the
    /// owning per-node hub's <c>MeshNodeReference</c> reducer — the authoritative
    /// source of truth, no catalog lag. <c>GetDataRequest</c> activates the cold
    /// per-node hub on receipt; the response carries the live MeshNode.
    /// Returns a <see cref="NodeReadOutcome"/> that keeps the three cases apart (issue #974):
    /// the node, a DEFINITIVE absence, or an UNAVAILABLE read that reached no verdict.
    /// See <c>Doc/Architecture/CqrsAndContentAccess.md</c>.
    ///
    /// <para>🚨 It used to return <c>MeshNode?</c>, and <c>null</c> meant all three at once — a
    /// 10-second stall was indistinguishable from "no such node", so every caller printed
    /// <c>"Not found: {path}"</c> for a node that existed. That is the lie this signature exists to
    /// prevent; the budget below is the ONLY place that knows the read gave up, so it is the place
    /// that classifies.</para>
    /// </summary>
    private IObservable<NodeReadOutcome> FetchNode(string resolvedPath, AccessContext caller, int timeoutSeconds = 10)
    {
        // 🚨 SECURITY: capture the caller's identity HERE, synchronously, while we are still on the
        // caller's execution context — and re-establish it around the subscribe below.
        //
        // `AccessContext` is an AsyncLocal and is CLEARED across `.Subscribe` hops (the same reason
        // ReadNodeOrUnified captures it for the PII projection). `MeshNodeStreamCache.GetStreamRaw`
        // reads `accessService.Context ?? CircuitContext` AT SUBSCRIBE TIME to decide whether to
        // apply its per-user read gate — and when that comes back null it deliberately FALLS
        // THROUGH to the shared upstream, which was opened under the cache's own system-read
        // identity. So a lost identity did not fail closed: it read EVERYTHING.
        //
        // Measured on memex 2026-08-05: `get @AgenticPrimerDe/02-CodeWunsch` returned 79,650 chars
        // of a PAID course lesson to a signed-in user with no entitlement and no grant, while the
        // gating data was entirely correct — `Public|AgenticPrimerDe/02-CodeWunsch|Read|is_allow=f`
        // is present, and the SQL query path (GenerateAccessControlClause) hides the same node. Only
        // the exact-path read leaked it, which is why it looked like "children vanish from listings
        // but direct get by path still works" (noted 2026-07-29 as an operational quirk — it was
        // this hole).
        //
        // Re-establishing the identity makes the EXISTING gate apply; it does not add a second
        // access model, and it cannot lock out the background/hub-principal paths the gate
        // deliberately passes through (a null capture stays null).
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        // 🚨 An AGENT-FACING read never proceeds with NO identity. The framework's global fallback
        // deliberately treats an absent AccessContext as System — correct for background tasks
        // (timers, seed jobs) that legitimately have none, and pinned by
        // SubscribeRequestIdentityRoutingTest.SubscribeRequest_WithNullContext_FallsBackToSystem.
        // But System holds Permission.All, so applying that default to a REQUEST-shaped read means
        // "nobody is asking" is served everything — including gated, PAID content. Measured on
        // memex 2026-08-05: an unentitled user read a full paid course lesson by exact path
        // (`get @AgenticPrimerDe/02-CodeWunsch`), and the silo trace showed it reaching the grain
        // as `userId=system-security`.
        //
        // This surface is only ever reached by a caller (MCP tool, agent round), so absence of a
        // user here means UNAUTHENTICATED, not infrastructure: fall back to Anonymous. That sees
        // public content and is denied gated content, exactly like a logged-out visitor — and it
        // leaves the global background-task fallback untouched.
        //
        // 🚨 And the identity is the one the CALLER captured at its public entry, never "whatever is
        // ambient now" (MeshWeaver#6570). A FetchNode reached inside a continuation — Get's fallback
        // after a unified-path read, the area route's fallback after a render — runs on the thread
        // that delivered the PREVIOUS response, and that thread's AccessContext is not the
        // caller's: on a deployed portal it was a hub principal, which the read gate passes
        // through, so a caller with no grant read AccessAssignment / Code / NodeType nodes under
        // any path carrying a unified keyword (`…/Data/…`). See CaptureCaller.
        var callerIdentity = caller;

        return Observable.Create<NodeReadOutcome>(observer =>
        {
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            var emitted = 0;
            // 🚨 Capture the inner hub.Observe subscription so disposal tears
            // down the hub-level callback. Without this, a CTS timeout or
            // outer-subscriber early dispose leaves the GetDataRequest's
            // pending-callback entry in the hub's responseSubjects dict until
            // the framework's RequestTimeout (~30s). The test base's
            // Quiescing-budget watchdog flags it as a leak — the exact
            // failure signature behind FullCrudWorkflow_CreateGetUpdateDelete's
            // CI flake (`GetDataRequest@ACME/CrudTest_…(17001ms)` pending).
            // Matches the GetMeshNode shape in MeshNodeStreamExtensions.cs.
            IDisposable? innerSubscription = null;

            void EmitOnce(NodeReadOutcome outcome)
            {
                if (Interlocked.Exchange(ref emitted, 1) != 0) return;
                observer.OnNext(outcome);
                observer.OnCompleted();
            }

            // 🚨 The budget elapsed with NO verdict — this is UNAVAILABLE, not absence (#974).
            // Nothing about a node that never answered says the node is missing; a missing node
            // gets an authoritative routing NotFound (classified in FromReadFailure), it does not
            // sit silent. Reporting the silence as "Not found" is what made callers delete and
            // recreate nodes that existed. Widening this budget would only make the lie rarer.
            cts.Token.Register(() => EmitOnce(NodeReadOutcome.Unavailable(
                $"read of '{resolvedPath}' reached no verdict within {timeoutSeconds}s")));

            try
            {
                // 🚨 Read the LIVE node via GetMeshNodeStream (the shared in-memory cache
                // mirror), NOT a one-shot GetDataRequest. A GetDataRequest activates a cold
                // per-node hub that loads from PERSISTENCE — stale when a recent write's
                // debounced save hasn't flushed: the in-memory mirror already holds the
                // update, persistence does not. Paired with the read-your-writes wait in
                // Patch/Update (which freshens this same mirror to the written version), a
                // read immediately after a write sees the fresh value. GetMeshNodeStream also
                // activates a cold hub on subscribe. See Doc/Architecture/CqrsAndContentAccess.md.
                // The CTS timeout above maps a never-emitting (non-existent) node to null.
                // The identity must be ambient WHEN THE STREAM IS BUILT — the cache's read gate
                // reads it at subscribe time, not on emission (so CarryAccessContext, which
                // restores around each callback, would be too late). Scoped and disposed here;
                // a null capture switches to null, which is exactly the pass-through the gate
                // already documents for background / hub-principal flows.
                using var identityScope = accessService?.SwitchAccessContext(callerIdentity);

                innerSubscription = hub.GetWorkspace().GetMeshNodeStream(resolvedPath)
                    // Routing-fallback safety: a path with no per-node hub can route to the
                    // closest ancestor, which returns ITS node. Filter by exact path so
                    // callers (Patch / Update / Delete) never operate on an ancestor.
                    .Where(n => n is not null
                        && string.Equals(n.Path, resolvedPath, StringComparison.OrdinalIgnoreCase))
                    .Take(1)
                    .Subscribe(
                        node => EmitOnce(NodeReadOutcome.Found(node!)),
                        ex =>
                        {
                            // Classify at the READ, where the failure's type is still intact
                            // (#974). A per-user DENIAL and a routing NotFound are completed
                            // reads with a definitive answer — both stay Absent, the denial
                            // deliberately so, because saying "denied" would disclose that a
                            // gated node exists at this exact path. Anything else is an
                            // availability failure and is named as one.
                            var outcome = NodeReadOutcome.FromReadFailure(resolvedPath, ex);
                            if (ex is UnauthorizedAccessException)
                                logger.LogInformation(
                                    "FetchNode DENIED for {Path} — caller lacks Read (gated content)",
                                    resolvedPath);
                            else if (outcome.IsUnavailable)
                                logger.LogWarning(ex,
                                    "FetchNode UNAVAILABLE for {Path} — the read reached no verdict; "
                                    + "this is NOT a statement that the node is missing",
                                    resolvedPath);
                            else
                                logger.LogDebug(ex, "FetchNode: no node at {Path}", resolvedPath);
                            EmitOnce(outcome);
                        },
                        // The stream completed without ever passing the exact-path filter: the
                        // read DID reach an answer and there is nothing readable here. Absent,
                        // not unavailable — and reaching it here beats sitting out the budget.
                        () => EmitOnce(NodeReadOutcome.Absent));
            }
            catch (Exception ex)
            {
                // 🚨 SWEEP (#974): composing the read touches the service provider, the workspace
                // and the stream cache — all of which throw on a hub mid-disposal, i.e. exactly
                // the availability condition this method exists to name. A synchronous throw here
                // is NOT evidence the node is missing.
                logger.LogWarning(ex, "FetchNode read setup failed for {Path}", resolvedPath);
                EmitOnce(NodeReadOutcome.Unavailable(
                    $"read setup for '{resolvedPath}' faulted: {ex.GetType().Name}: {ex.Message}"));
            }

            return Disposable.Create(() =>
            {
                innerSubscription?.Dispose();
                cts.Dispose();
            });
        });
    }

    /// <summary>
    /// Read-your-writes barrier: waits (bounded) for the live mesh-node mirror at
    /// <paramref name="path"/> to advance PAST <paramref name="versionBefore"/> — the
    /// version observed before the write. The owning hub stamps a fresh, higher Version
    /// when it applies a change, so a mirror version strictly greater than the pre-write
    /// value means the reconciled update has propagated and a subsequent read will see it.
    /// Best-effort: on timeout it emits <c>null</c> so the caller falls back to the
    /// optimistic node rather than failing the write. Subscribes to the cache mirror's
    /// READ stream (never the per-path Update queue), so it cannot deadlock — unlike the
    /// removed in-queue echo-wait.
    /// </summary>
    private IObservable<MeshNode?> WaitForReadYourWrites(string path, long versionBefore) =>
        hub.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n is not null && n.Version > versionBefore)
            .Take(1)
            .Select(n => (MeshNode?)n)
            .Timeout(TimeSpan.FromSeconds(5))
            .Catch<MeshNode?, Exception>(_ => Observable.Return<MeshNode?>(null));

    /// <summary>
    /// The CONFIRMATION of a landed Patch/Update: the owner's commit verdict, plus the version it
    /// committed — never a read-back of the caller's own field values from the live node (#6635).
    ///
    /// <para><b>Why the verdict is the confirmation.</b> <c>IMeshService.UpdateNode</c> completes
    /// only on the OWNER's verdict (#2661): it emits on the owner's ack — which the owner posts
    /// after its identity-gated commit echo, and only when EVERY key of the patch merged (a partial
    /// or total three-way refusal is a <c>Conflict</c> NACK, #2463 / #648) — and it FAULTS on every
    /// refusal, early or late (denial, rejection, <c>LATE_NACK_TERMINAL</c>, a verdict timeout).
    /// So by the time this runs the caller's write has provably landed; there is nothing left for a
    /// read-back to prove, and #2469's premise — an optimistic emit after a 2 s bound, with a late
    /// NACK only logged — no longer exists.</para>
    ///
    /// <para><b>Why a read-back of the caller's leaves was wrong.</b> It asked a different question:
    /// "does the live node STILL hold my values?". Any writer that legitimately consumes a field the
    /// caller wrote — a control plane clearing an intent such as <c>requestedAction</c> a few
    /// milliseconds after it lands — answers that "no" for a write that landed, and the tool then
    /// told the caller the write had NOT landed and to retry a non-idempotent request. Measured on
    /// the control instance: a patch committed at v279 and was consumed at v281, 63 ms later, and the
    /// tool answered "did not land within the confirmation window" after 10 s.</para>
    ///
    /// <para>What this still reads off the live mirror is the VERSION to report, and nothing it reads
    /// can fail the write. The verdict's node carries the BASE version the write was diffed against
    /// (the owner mints the new one on apply), so the first live node past that base is the one
    /// reported — whatever fields a later writer has consumed since; a write that changed nothing
    /// (the live node already equals the committed one) is reported as it stands. When the mirror
    /// has not caught up within the read-your-writes bound, the verdict's node is reported without a
    /// version delta.</para>
    /// </summary>
    /// <param name="path">The node the write targeted.</param>
    /// <param name="committed">The node the owner's verdict carried.</param>
    /// <returns>The node to report — the mirror's first post-write version, or <paramref name="committed"/>.</returns>
    private IObservable<MeshNode> ConfirmCommitted(string path, MeshNode committed) =>
        hub.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n is not null
                && (n.Version > committed.Version
                    || MeshNode.SerializedEquals(n, committed, hub.JsonSerializerOptions)))
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(5))
            .Catch<MeshNode, Exception>(_ => Observable.Return(committed));

    /// <summary>
    /// Tries to resolve a path as a Unified Path with prefix (schema/, model/, data/, content/).
    /// Supports both legacy colon format (address/prefix:path) and new slash format (address/prefix/path).
    /// Parses the path to find the prefix, splits into address and remainder,
    /// then routes data request to the resolved address.
    /// Emits <c>null</c> if the path is not a Unified Path; emits a JSON / error string otherwise.
    /// </summary>
    private IObservable<string?> TryResolveUnifiedPath(string resolvedPath)
    {
        string? addressPart = null;
        string? remainder = null;

        // Try legacy colon format first: address/prefix:path
        var colonIndex = resolvedPath.IndexOf(':');
        if (colonIndex > 0)
        {
            var slashBeforeColon = resolvedPath.LastIndexOf('/', colonIndex);
            if (slashBeforeColon >= 0)
            {
                addressPart = resolvedPath[..slashBeforeColon];
                remainder = resolvedPath[(slashBeforeColon + 1)..];
            }
        }

        // Try new slash format: address/prefix/path where prefix is a known UCR keyword.
        // `layoutAreas` is the MCP-documented listing route (`{path}/layoutAreas/`): it is
        // not in the UCR prefix map (it maps to no $-area), but the per-node hub answers
        // GetDataRequest(UnifiedReference("layoutAreas…")) directly via the layout plugin's
        // HandleLayoutAreasRequest — so route it like any unified segment. Without this the
        // path fell through to FetchNode("{path}/layoutAreas") → always "Not found: …".
        if (addressPart == null)
        {
            var segments = resolvedPath.Split('/');
            for (var i = 0; i < segments.Length; i++)
            {
                if (UcrPrefixResolver.PrefixToAreaMap.ContainsKey(segments[i])
                    || string.Equals(segments[i], "layoutAreas", StringComparison.Ordinal))
                {
                    if (i > 0)
                    {
                        addressPart = string.Join("/", segments.Take(i));
                        remainder = string.Join("/", segments.Skip(i));
                    }
                    else
                    {
                        addressPart = null;
                        remainder = resolvedPath;
                    }
                    break;
                }
            }
        }

        if (remainder == null)
            return Observable.Return<string?>(null);

        var reference = new UnifiedReference(remainder);
        var address = !string.IsNullOrEmpty(addressPart) ? new Address(addressPart) : hub.Address;

        // 🚨 A UNIFIED PATH THAT NAMES NO NODE IS NEVER READ FROM THE ROUTER (#5937). With no address
        // part — `content/x.md`, `schema/`, `layoutAreas/` from a chat with no context — the read
        // falls back to THIS hub's own address, and for the agent/AI surface this facade's hub is
        // the DI-injected root mesh hub. The read was then a self-read on the ROUTER: posted from
        // `mesh/{id}` AND addressed at it, so HandleGetDataRequest ran on the routing action block
        // and its GetDataResponse was posted from and to the router (production, memex, five pods
        // 2026-10-01..06: `GetDataRequest … sender AND target` from this method, and
        // `GetDataResponse … sender AND target` from DataExtensions.HandleGetDataRequest). The
        // read seam cannot help: hopping only the sender would leave the router the TARGET, and
        // portal/reads-{meshId} registers no handlers, so it could never answer in its place.
        //
        // The defect is the DEFAULT, not the hop: the router is not a node and owns nothing a
        // unified path can name (it answered `content/…` with "collection not found", `data/` with
        // null, `layoutAreas/` with [] and `schema/` with the bare MeshNode schema every node's own
        // `{node}/schema/MeshNode` returns as well). So a target that is a mesh hub is answered here, without
        // a delivery, with the documented shape the caller has to use. A per-node / session /
        // portal facade keeps its own-hub meaning untouched — the check is on the TARGET's type,
        // which also covers an explicit `mesh/{id}/schema/…`.
        if (string.Equals(address.Type, AddressExtensions.MeshType, StringComparison.Ordinal))
            return Observable.Return<string?>(
                $"Error: '{resolvedPath}' names no node — a unified path is "
                + $"'{{nodePath}}/{remainder}' (e.g. '@Org/Project/{remainder}'); the mesh root is not a "
                + "node and is never the target of a read.");

        // 🚨 ISSUED OFF THE ROUTER (#1140) — see ReadHub — but ONLY when the read actually LEAVES
        // this hub, and that is decided by the resolved TARGET, never by whether an address part was
        // written. A UCR may address this very hub EXPLICITLY (`mesh/{id}/$area/…` parses an
        // addressPart that resolves straight back to `hub.Address`), so testing the address part for
        // emptiness would hop the sender to portal/reads-{meshId} while leaving the target on this
        // hub: the router becomes the TARGET of a work delivery and a local self-read turns into a
        // routed request the ROUTER has to EXECUTE — the opposite of the fix. Hopping the target too
        // is not available either: portal/reads-{meshId} registers NO handlers, so it could never
        // answer. Comparing the resolved address is the same structural exclusion the lifecycle
        // ratchet makes for a self-directed post — a rule whose remedy is nonsense at a site must
        // not be applied there. (Copilot on #4487; the emptiness test was the first spelling.)
        // Since #5937 the self-directed branch is reached only by a NON-router hub (a per-node,
        // session or portal facade reading itself): a mesh-typed target, explicit or defaulted, is
        // answered above without any delivery, so the router never executes this read.
        //
        // Spelled as the seam CALL rather than through the cached `ReadHub` property deliberately:
        // the receiver of a post is what RouterAsRouterCapableReceiverRatchetGuard reads, and a
        // local bound from anything but a seam call would make this site invisible to it. One
        // GetMeshHub() walk per UCR resolution is the price of staying measurable.
        var issuingHub = address.Equals(hub.Address) ? hub : hub.ReadIssuingHub();

        logger.LogInformation("Resolving Unified Path: address={Address}, remainder={Remainder}",
            addressPart, remainder);

        // Fire the GetDataRequest and receive the response via hub.Observe(...).
        // Observable.Create wraps the post/register pair so the caller can compose it
        // into the Get pipeline without ever awaiting — the callback completes the
        // observable from a non-hub thread. The outer Timeout enforces an upper
        // bound on the response wait so missing hubs (e.g. a UCR path whose
        // address segment doesn't have a running per-node hub) surface as an
        // "Error: …" string instead of hanging the whole Get pipeline.
        return Observable.Create<string?>(observer =>
        {
            // 🚨 Capture inner Subscribe for proper teardown. Same leak class
            // as FetchNode — outer Timeout cancellation tore down the
            // observer's chain but left the hub-level callback registered.
            IDisposable? innerSubscription = null;
            try
            {
                // 🚨 Pre-registering Observe(request, options) — subject registered
                // BEFORE the post, so an immediate response/DeliveryFailure can never
                // race past the registration and be lost (see FetchNode, which states
                // the failure mode: with Post-then-Observe(delivery), an immediate
                // NotFound is pumped before the subject exists and is silently dropped,
                // leaving the caller on the hub's 60 s RequestTimeout).
                innerSubscription = issuingHub.Observe(
                        new GetDataRequest(reference),
                        o => o.WithTarget(address))
                    .Subscribe(
                        d =>
                        {
                            try
                            {
                                if (d.Message is GetDataResponse responseMsg)
                                {
                                    if (responseMsg.Error != null)
                                        observer.OnNext($"Error: {responseMsg.Error}");
                                    else
                                        observer.OnNext(ToolAnswerJson.Serialize(responseMsg.Data, hub.JsonSerializerOptions));
                                }
                                else
                                {
                                    observer.OnNext($"Error: Unexpected response type {d.Message?.GetType().Name} for {remainder} at {addressPart}");
                                }
                                observer.OnCompleted();
                            }
                            catch (Exception ex)
                            {
                                observer.OnError(ex);
                            }
                        },
                        ex =>
                        {
                            observer.OnNext($"Error: {ex.Message ?? "Delivery failed to " + addressPart}");
                            observer.OnCompleted();
                        });
            }
            catch (Exception ex)
            {
                observer.OnError(ex);
            }

            return () => innerSubscription?.Dispose();
        })
        .Timeout(TimeSpan.FromSeconds(10))
        .Catch((TimeoutException _) =>
            Observable.Return<string?>($"Error: Timeout resolving '{remainder}' at {addressPart}"));
    }

    /// <summary>
    /// Runs a mesh query and returns a JSON envelope
    /// <c>{count, limit, truncated, coverage:{scope, partitions}, results:[{path,name,nodeType,version,lastModified}]}</c>.
    /// When <paramref name="basePath"/> is set the query is scoped to everything UNDER that path
    /// (<c>namespace:{base} scope:descendants</c>, unless the query states its own <c>scope:</c>);
    /// <c>truncated</c> flags that more matches exist than were returned.
    ///
    /// <para>🚨 <b>An unanchored query is REFUSED, not answered</b> (MeshWeaver #4274). A query that
    /// names no partition (<c>path:</c>/<c>namespace:</c>), does not declare the fan-out
    /// (<c>partitions:all</c>) and matches no routing rule comes back as <c>"Error: …"</c> naming the
    /// remedy — the same verdict the Postgres planner's CI policy gives. A production host serves
    /// such a query from the partitions it happens to enumerate (never the system schemas
    /// <c>admin</c>/<c>auth</c>, never a partition the caller cannot read) and reports it at Error in
    /// its OWN log; the caller used to get a clean <c>count: 0</c> that read as "none exist".
    /// Measured on memex.systemorph.com 2026-09-14: <c>nodeType:LogIncident</c> → 0 while
    /// <c>namespace:Admin scope:descendants nodeType:LogIncident</c> → truncated at any limit, with
    /// one credential seconds apart. AGENTS.md's pre-deploy NodeType sweep was written in the
    /// refused form — the third way its zero could be wrong (after RLS and #3511's executor split).</para>
    ///
    /// <para><b>The envelope carries its coverage</b> so a zero reads against a denominator:
    /// <c>coverage.scope</c> is <c>partition</c> (anchored), <c>declared</c> (<c>partitions:all</c>),
    /// or <c>routed</c> (a routing rule named the partition); <c>coverage.partitions</c> is the list
    /// the storage provider reported READING FROM
    /// (<see cref="QueryResultChange{T}.Partitions"/> — after row-level narrowing, so it IS the
    /// denominator), falling back to what the query NAMED when no provider reported, and
    /// <c>null</c> for a declared fan-out on an image whose provider does not report — explicitly
    /// unknown, never "all" (the same reasoning as <c>search_chunks</c>' missing <c>count</c> under
    /// <c>"searched": false</c>, #2741).</para>
    ///
    /// <para>🚨 <b>A listed partition is a partition the read RAN against. That does not mean every
    /// row in it was visible</b> (#6564). Row-level security narrows twice: whole partitions the
    /// caller holds no grant in are dropped (they never appear in <c>coverage.partitions</c>), and
    /// INSIDE a listed partition every row under a sub-path the caller's grants do not reach is
    /// filtered out. So <c>coverage.partial</c> names the listed partitions whose root the caller's
    /// grants do not cover (<see cref="QueryResultChange{T}.PartiallyReadPartitions"/>): a zero read
    /// against one of them is a floor, not a clean answer. <c>null</c> means the provider did not
    /// assess it, which is unknown and never "none partial".</para>
    /// </summary>
    /// <param name="query">The GitHub-style query string (e.g. <c>nodeType:Agent name:*sales*</c>).</param>
    /// <param name="basePath">Optional path to search UNDER; <c>null</c> means the query must anchor or declare itself.</param>
    /// <param name="limit">Maximum number of results, clamped to 1..200 (default 50). A smaller
    /// <c>limit:N</c> in <paramref name="query"/> applies instead (MeshWeaver.Plugins#8497).</param>
    /// <returns>A cold observable emitting the JSON results envelope or an <c>"Error: …"</c> string.</returns>
    public IObservable<string> Search(string query, string? basePath = null, int limit = 50)
    {
        logger.LogInformation("Search called with query={Query}, basePath={BasePath}, limit={Limit}", query, basePath, limit);

        limit = Math.Clamp(limit, 1, 200);

        var resolvedBase = basePath != null ? ResolvePath(basePath) : null;
        string fullQuery;
        if (string.IsNullOrEmpty(resolvedBase))
        {
            fullQuery = query;
        }
        else
        {
            // 🚨 The query's OWN location is never rewritten (#6828). This used to strip every
            // `namespace:` out of the text before prefixing the base, so `namespace:acme/Deals …`
            // under `basePath: @beta` became the FREE-TEXT term `acme/Deals`, read against beta's
            // partition: a semantic search flooded with whatever mentioned the words, with
            // `coverage.partitions: ["beta"]` for a query that named acme — and `-namespace:X`, an
            // exclusion, became a search FOR X. Now a query that states its own location keeps it
            // when that location lies under the base (it is the narrower statement) and is
            // refused, naming both, when it does not; only a query that names no location of its
            // own is scoped by the base.
            var own = new QueryParser().Parse(query);
            var ownLocations = OwnLocations(own);
            if (ownLocations is null)
            {
                // "Base path to search FROM" is the whole subtree, not one level of it. A bare
                // `namespace:X` is IMMEDIATE CHILDREN, so `basePath: @Admin` + `nodeType:LogIncident`
                // answered 0 for nodes at `Admin/_LogIncident/…` — the parameter whose documented
                // purpose is scoping did not reach what it scoped to (#4274, property 1). A query that
                // states its own scope keeps it.
                // An EMPTY `namespace:`/`path:` names no location (callers write `namespace:` with a
                // basePath to mean "the children of the base") — drop it, or it would re-anchor the
                // composed query at the root.
                // Quote-aware, and the rest of the text verbatim: a split-and-rejoin collapsed the
                // spaces inside `name:"Jane  Q Example"` and dropped a `namespace:` written INSIDE a
                // quoted value, so an exact-name search ran on a different value.
                var trimmed = WithoutEmptyLocationQualifiers(query);
                var scoped = StatesScope(trimmed) ? trimmed : $"{trimmed} scope:descendants".Trim();
                fullQuery = $"namespace:{resolvedBase} {scoped}".Trim();
            }
            else
            {
                var outside = ownLocations.Where(l => !IsAtOrUnder(l, resolvedBase)).ToList();
                if (outside.Count > 0)
                {
                    logger.LogInformation(
                        "Search refused: query {Query} names locations {Outside} outside basePath {BasePath}",
                        query, outside, basePath);
                    return Observable.Return(
                        $"Error: basePath '{resolvedBase}' and the query's own location "
                        + $"({string.Join(", ", outside.Select(l => l.Length == 0 ? "the root" : $"'{l}'"))}) disagree — "
                        + "the query names a place outside the base, so no answer could honour both. "
                        + "Drop the basePath to search where the query says, or drop the query's "
                        + "path:/namespace: to search under the base.");
                }
                // Every named location lies under the base — but a location named in ONE `OR`
                // branch bounds only that branch: `namespace:Base/* OR nodeType:Markdown` would run
                // its right branch everywhere. The query keeps its own location only when the WHOLE
                // expression is bounded by it (an anchor, or a namespace filter on every branch —
                // the sufficiency predicate with the `partitions:all` flag set aside).
                if (!(own with { CrossPartition = false }).IsSufficientlySpecified())
                {
                    logger.LogInformation(
                        "Search refused: query {Query} names a location in only some of its branches under basePath {BasePath}",
                        query, basePath);
                    return Observable.Return(
                        $"Error: the query names a location in only some of its OR branches, so under basePath "
                        + $"'{resolvedBase}' the other branches would search outside it. Give every branch a "
                        + "path:/namespace: under the base, drop the query's own path:/namespace: to search the "
                        + "whole base, or drop the basePath.");
                }
                fullQuery = query;
            }
        }

        var parsed = new QueryParser().Parse(fullQuery);
        var coverage = ResolveCoverage(parsed);
        if (coverage is null)
        {
            // Information, not Warning: the refusal IS the answer and travels back to the caller;
            // an agent iterating on its query must not fill Loki with warnings on the way.
            logger.LogInformation("Search refused unanchored query {Query} (basePath={BasePath})", query, basePath);
            return Observable.Return(
                $"Error: Query is not sufficiently specified: '{fullQuery}' names no partition. "
                + "An unanchored search would be answered from whichever partitions the store enumerates — "
                + "never the system partitions (Admin, Auth, …), never one you cannot read — and its count "
                + "would read as a total. Anchor it (namespace:<partition> scope:descendants …, or "
                + "path:<partition>/…, or pass basePath), or declare the fan-out (add "
                + $"{ParsedQuery.CrossPartitionQualifier}) if spanning every readable partition is what this read means.");
        }

        limit = SmallerLimit(parsed, limit);

        // Snapshot semantics: Take(1) on Query gives us the Initial change
        // containing every match for this query in one batch — no async enumeration,
        // no FromAsync bridge. ONE row past the limit is asked for, so `truncated` is a
        // measurement ("a further match exists") rather than "the page happened to be full".
        return mesh.Query<MeshNode>(new MeshQueryRequest { Query = fullQuery, Limit = limit + 1, ReportPartialReads = true, TolerateTypos = true })
            .Take(1)
            .Select(change =>
            {
                // Version + LastModified ride along so remote consumers (the instance-sync
                // pull sweep) can detect changed nodes from the listing alone.
                var list = change.Items
                    .Take(limit)
                    .Select(node => (object)new { node.Path, node.Name, node.NodeType, node.Version, node.LastModified })
                    .ToImmutableList();
                // Envelope instead of a bare array so truncation is VISIBLE: a result
                // set that silently stops at the limit reads as "that's everything"
                // and the agent under-reports. Composed explicitly via JsonObject —
                // the hub serializer options drop empty collections, which would strip
                // the 'results' key from a zero-hit response and break consumers.
                // Rows the merge left out of the frame used up places under the store's limit, so they
                // count here: without them one pair of paths differing only in case made a cut answer say
                // it was whole, and instance sync deletes on that word.
                // Near matches are cut like any answer, but nothing matching was cut.
                var truncated = !change.Approximate && change.Items.Count + change.OmittedRows > limit;
                // The denominator: what the provider says it READ FROM wins (it is post-narrowing);
                // what the query NAMED is the fallback; a declared fan-out with no report is
                // explicitly null — unknown, never "all".
                var partitions = change.Partitions ?? coverage.Value.Named;
                // The partitions read only IN PART (#6564): the caller's grants do not cover their
                // root, so rows under ungranted sub-paths were filtered out and not counted. Null =
                // the provider did not assess it (unknown), never "none".
                var partial = change.PartiallyReadPartitions;
                var payload = new JsonObject
                {
                    // 🚨 Near matches are never counted and never in `results`: a caller reads count 0 as "there is
                    // none" and may create on it, or read a row as "contains these words" (Plugins#7187).
                    ["count"] = change.Approximate ? 0 : list.Count,
                    ["limit"] = limit,
                    ["truncated"] = truncated,
                    ["coverage"] = new JsonObject
                    {
                        ["scope"] = coverage.Value.Scope,
                        ["partitions"] = ToJsonArray(partitions),
                        ["partial"] = ToJsonArray(partial),
                        // What the answer lost in QUALITY, not rows (QueryResultChange.Degradations):
                        // e.g. a free-text search answered lexically because the embedding was late.
                        ["degraded"] = ToJsonArray(change.Degradations is { Count: > 0 } d ? d : null),
                    },
                    ["results"] = JsonSerializer.SerializeToNode(
                        change.Approximate ? [] : list, hub.JsonSerializerOptions) ?? new JsonArray(),
                };
                if (change.Approximate)
                {
                    payload["approximate"] = JsonSerializer.SerializeToNode(list, hub.JsonSerializerOptions);
                    payload["approximateHint"] =
                        "Nothing contains the words as typed. The rows in 'approximate' contain them only with a typing "
                        + "mistake corrected: use them to fix the spelling and search again, never as proof that what was "
                        + "searched for exists.";
                }
                if (truncated)
                    payload["hint"] =
                        "Result set hit the limit — there may be more matches. Narrow the query (namespace:/nodeType:/name:) or raise the limit (max 200): the smaller of the 'limit' parameter and a limit:N in the query applies.";
                if (change.Degradations is { Count: > 0 })
                    payload["degradedHint"] =
                        "Every match is counted, but found by a weaker method (coverage.degraded) — e.g. word "
                        + "matching instead of semantic ranking. Retry later for the ranked answer.";
                if (partial is { Count: > 0 })
                    payload["partialHint"] =
                        $"{partial.Count} of the partitions read are readable to you only in part (coverage.partial): "
                        + "rows under sub-paths your grants do not reach were not counted, so this count is a floor there.";
                return ToolAnswerJson.Write(payload);
            })
            .Catch((Exception ex) =>
            {
                if (StalledSearchAnswer(ex) is { } unavailable)
                {
                    // Classified and ANSWERED (#8827): the fan-in already logged this terminal at
                    // Warning with its pool reading (MeshQuery), so a second Warning here is the
                    // same event twice; the caller gets the classification, not an unclassified Error.
                    logger.LogInformation(
                        "Search unavailable (store stall, retryable) for query {Query}: {Reason}", query, ex.Message);
                    return Observable.Return(unavailable);
                }
                logger.LogWarning(ex, "Error searching with query {Query}", query);
                return Observable.Return($"Error: {ex.Message}");
            });
    }

    /// <summary>
    /// The smaller of the limit written in the query text and the operation's own parameter. The
    /// request's Limit overrides a <c>limit:N</c> in the text, so the text's limit has to be applied
    /// before the request is built or it is dropped without a word (MeshWeaver.Plugins#8497).
    /// <c>limit:all</c> and anything that is not a positive number bound nothing.
    /// </summary>
    private static int SmallerLimit(ParsedQuery query, int parameter)
        => query.Limit is { } stated and > 0 ? Math.Min(stated, parameter) : parameter;

    /// <summary>
    /// The search tool's answer when the query fan-in gave up waiting for a store provider's Initial
    /// (<see cref="QueryProviderStalledException"/>), or <c>null</c> for any other failure.
    ///
    /// <para>🚨 <b>A stall is an availability verdict, not an error in the query</b> (#8827). On
    /// memex-cloud 2026-12-10 12:22:30Z a <c>partitions:all</c> free-text search fanned out over 149
    /// of 368 partition schemas and the cross-schema read took 10,543 ms; it finished 167 ms AFTER the
    /// fan-in's 15 s bound, and the tool answered <c>"Error: Query provider(s) … did not emit an
    /// Initial …"</c> — the same shape as a malformed query, with nothing telling the caller that a
    /// retry, or the same search anchored to one partition, would answer. This envelope says what
    /// happened in fields a caller can act on: <c>status: unavailable</c>, <c>retryable: true</c>, the
    /// fault's own classification, and the remedy that fits the measured cause — a backlogged replica
    /// (retry) or a slow provider (anchor the query, then retry).</para>
    /// </summary>
    /// <param name="error">What the search pipeline failed with.</param>
    /// <returns>The JSON answer, or <c>null</c> when <paramref name="error"/> is not a store stall.</returns>
    internal static string? StalledSearchAnswer(Exception error)
    {
        if (error is not QueryProviderStalledException stall)
            return null;
        var backlogged = stall.ThreadPoolPending is { } pending
            && pending >= QueryProviderStalledException.BackloggedPendingThreshold;
        var payload = new JsonObject
        {
            ["status"] = "unavailable",
            ["retryable"] = true,
            ["kind"] = stall.ClassifiedKind,
            ["layer"] = stall.ClassifiedLayer,
            ["reason"] = FormattableString.Invariant(
                $"The store did not answer this search within {stall.Budget.TotalSeconds:0.###} s ({stall.Providers}), so there is no result to report — not an empty one."),
            ["hint"] = backlogged
                ? "The server was momentarily overloaded; retry the same search in a few seconds."
                : "The store was slow to answer. A free-text search over partitions:all reads every partition; "
                  + "anchor it with namespace:/path: to read one partition, or retry in a few seconds.",
        };
        return ToolAnswerJson.Write(payload);
    }

    /// <summary>A partition list as a JSON array, or JSON null when the list is unknown.</summary>
    private static JsonArray? ToJsonArray(IReadOnlyList<string>? partitions)
        => partitions is null
            ? null
            : new JsonArray(partitions.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray());

    /// <summary>
    /// Whether the query text states its own <c>scope:</c> qualifier, so a <c>basePath</c> must not
    /// impose <c>scope:descendants</c> on top of it.
    /// </summary>
    private static bool StatesScope(string query)
        => query.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(token => token.StartsWith("scope:", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The locations a query names on its own — its <c>path:</c>/<c>namespace:</c> anchor(s) and
    /// any positive namespace filter (membership or wildcard) — or <see langword="null"/> when it
    /// names none and a <c>basePath</c> must scope it. An exclusion (<c>-namespace:X</c>) is a
    /// filter, not a location, and is left for the base to scope (#6828).
    /// </summary>
    private static IReadOnlyList<string>? OwnLocations(ParsedQuery parsed)
    {
        var locations = new List<string>();
        if (parsed.Paths is { Count: > 0 } paths)
            locations.AddRange(paths);
        else if (!string.IsNullOrEmpty(parsed.Path))
            locations.Add(parsed.Path);
        locations.AddRange(parsed.ExtractNamespacePatterns());
        return locations.Count == 0 ? null : locations.Select(l => l.Trim('/')).ToList();
    }

    /// <summary>
    /// <paramref name="query"/> without its EMPTY <c>namespace:</c>/<c>path:</c> tokens (callers'
    /// "the base's children" idiom, which names no location), the rest of the text verbatim. Quote
    /// aware: whitespace and a <c>namespace:</c> inside a quoted value belong to the value.
    /// </summary>
    private static string WithoutEmptyLocationQualifiers(string query)
    {
        var result = new System.Text.StringBuilder(query.Length);
        var i = 0;
        while (i < query.Length)
        {
            if (char.IsWhiteSpace(query[i]))
            {
                result.Append(query[i++]);
                continue;
            }
            var start = i;
            var quoted = false;
            while (i < query.Length && (quoted || !char.IsWhiteSpace(query[i])))
            {
                if (quoted && query[i] == '\\' && i + 1 < query.Length)
                    i++;
                else if (query[i] == '"')
                    quoted = !quoted;
                i++;
            }
            var token = query[start..i];
            if (!token.Equals("namespace:", StringComparison.OrdinalIgnoreCase)
                && !token.Equals("path:", StringComparison.OrdinalIgnoreCase))
                result.Append(token);
        }
        return result.ToString().Trim();
    }

    /// <summary>Whether <paramref name="location"/> is <paramref name="basePath"/> or lies below it.</summary>
    private static bool IsAtOrUnder(string location, string basePath)
    {
        var root = basePath.Trim('/');
        return root.Length == 0
            || location.Equals(root, StringComparison.OrdinalIgnoreCase)
            || location.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The coverage a <see cref="Search"/> can state for <paramref name="parsed"/> from the query
    /// alone, or <see langword="null"/> when the query is unanchored and must be refused.
    ///
    /// <para>The verdict is the Postgres planner's (<c>PostgreSqlPartitionedMeshQuery.Judge</c>,
    /// MeshWeaver.Plugins) under its CI policy: served iff the query
    /// <see cref="ParsedQuery.IsSufficientlySpecified"/> or a registered routing rule names its
    /// partition (<c>nodeType:User</c> → the auth mirror, <c>nodeType:Partition</c> → Admin);
    /// otherwise refused. The grace list that planner also consults is deliberately NOT consulted
    /// here: it names the in-repo CODE callers still carrying known debt, and an operator's or
    /// agent's search is not one of them — a graced shape served here would be exactly the partial
    /// answer this refusal exists to stop.</para>
    /// </summary>
    /// <returns>The scope label and, where the query names them, the partitions; null to refuse.</returns>
    private (string Scope, IReadOnlyList<string>? Named)? ResolveCoverage(ParsedQuery parsed)
    {
        if (parsed.CrossPartition)
            return ("declared", null);
        if (parsed.IsSufficientlySpecified())
            return ("partition", parsed.NamedPartitions());
        var routed = hub.ServiceProvider.GetService<MeshConfiguration>()?.ResolveRoutingHints(parsed).Partition;
        return string.IsNullOrEmpty(routed) ? null : ("routed", ImmutableList.Create(routed));
    }

    /// <summary>
    /// Plugin catalog — lists every partition that ships NodeTypes as an installable plugin. This is
    /// the registry model: memex holds the source access (the GitHub credential), syncs plugins into
    /// its mesh, and exposes them here so ANY installation pulls a plugin over HTTP without needing
    /// its own GitHub creds — the credential is encapsulated in the registry (npm/NuGet-style).
    /// Returns <c>{count, plugins:[{name, typeCount, types:[path]}]}</c> or an <c>"Error: …"</c> string.
    /// </summary>
    public IObservable<string> Catalog()
    {
        // Every NodeType definition — the catalog is mesh-wide by nature (#3202 — fan-out is opt-in).
        return mesh.Query<MeshNode>(new MeshQueryRequest { Query = MeshWideQuery.OfType("NodeType"), Limit = 1000 })
            .Take(1)
            .Select(change =>
            {
                var plugins = change.Items
                    .Where(n => !string.IsNullOrEmpty(n.Path))
                    .GroupBy(n => PartitionOf(n.Path))
                    .Where(g => !string.IsNullOrEmpty(g.Key))
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => (object)new
                    {
                        name = g.Key,
                        typeCount = g.Count(),
                        types = g.Select(n => n.Path).OrderBy(p => p, StringComparer.Ordinal).ToImmutableList(),
                    })
                    .ToImmutableList();
                var payload = new JsonObject
                {
                    ["count"] = plugins.Count,
                    ["plugins"] = JsonSerializer.SerializeToNode(plugins, hub.JsonSerializerOptions) ?? new JsonArray(),
                };
                return ToolAnswerJson.Write(payload);
            })
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Catalog listing failed");
                return Observable.Return($"Error: {ex.Message}");
            });
    }

    /// <summary>
    /// Downloads a plugin's installable definition — the Space root + NodeType nodes + their
    /// Source/Test <c>Code</c> satellites (queried explicitly because they live in a separate schema
    /// a plain subtree query misses) + Markdown docs — ready for a consumer to import via
    /// <see cref="Update"/>. Ships the CAPABILITY (types + code + docs), NOT bulk data instances or
    /// runtime satellites (activities, releases). Returns <c>{name, nodeCount, nodes:[MeshNode]}</c>
    /// or an <c>"Error: …"</c> string.
    /// </summary>
    public IObservable<string> CatalogDownload(string plugin)
    {
        var name = (plugin ?? "").Trim().Trim('/');
        if (string.IsNullOrEmpty(name) || name.Contains('/'))
            return Observable.Return("Error: invalid plugin name (expected a single partition name)");

        var main = mesh.Query<MeshNode>(new MeshQueryRequest { Query = $"path:{name} scope:subtree", Limit = 5000 })
            .Take(1).Select(c => (IEnumerable<MeshNode>)c.Items);
        var code = mesh.Query<MeshNode>(new MeshQueryRequest { Query = $"namespace:{name} scope:subtree nodeType:Code", Limit = 5000 })
            .Take(1).Select(c => (IEnumerable<MeshNode>)c.Items);

        return main.Zip(code, (m, c) =>
            {
                var all = m.Concat(c)
                    .Where(IsShippablePluginNode)
                    .GroupBy(n => n.Path)
                    .Select(g => g.First())
                    .OrderBy(n => n.Path, StringComparer.Ordinal)
                    .ToImmutableList();
                if (all.Count == 0)
                    return $"Error: no installable plugin '{name}' (no Space/NodeType/Code nodes found)";
                var payload = new JsonObject
                {
                    ["name"] = name,
                    ["nodeCount"] = all.Count,
                    ["nodes"] = JsonSerializer.SerializeToNode(all, hub.JsonSerializerOptions) ?? new JsonArray(),
                };
                return ToolAnswerJson.Write(payload);
            })
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Catalog download failed for {Plugin}", plugin);
                return Observable.Return($"Error: {ex.Message}");
            });
    }

    /// <summary>The partition (first path segment) that owns a node — its plugin.</summary>
    private static string PartitionOf(string path)
    {
        var i = path.IndexOf('/');
        return i < 0 ? path : path[..i];
    }

    /// <summary>
    /// A node that belongs in a plugin PACKAGE (the capability): the Space root, its NodeType
    /// definitions, the Source/Test <c>Code</c> that compiles them, and Markdown docs — NOT data
    /// instances of those types, nor runtime satellites (<c>/_Activity</c>, <c>/Release/</c>, …).
    /// </summary>
    private static readonly ImmutableHashSet<string> ShippablePluginNodeTypes =
        ImmutableHashSet.Create(StringComparer.Ordinal, "Space", "NodeType", "Code", "Markdown", "Group");

    private static bool IsShippablePluginNode(MeshNode n)
    {
        var p = n.Path ?? "";
        if (p.Contains("/_", StringComparison.Ordinal) || p.Contains("/Release/", StringComparison.Ordinal))
            return false;
        return ShippablePluginNodeTypes.Contains(n.NodeType ?? "");
    }

    /// <summary>
    /// Full-node query for remote GUI shells — the transport twin of the Blazor shell's
    /// <c>IMeshService.Query&lt;MeshNode&gt;</c> reads (search-bar suggestions, the notification
    /// bell). Unlike <see cref="Search"/> (which projects to path/name/nodeType for agents), this
    /// returns the matched nodes with every shell field, icon and content, serialized with the hub
    /// options (<c>$type</c> discriminators), so the shell can render suggestion icons and
    /// notification state without a per-row Get round-trip. Snapshot semantics: <c>Take(1)</c>
    /// yields the Initial batch, exactly like <see cref="Search"/>.
    /// </summary>
    /// <param name="query">Mesh query string (same syntax as <see cref="Search"/>).</param>
    /// <param name="limit">Maximum rows (clamped 1–200). A smaller <c>limit:N</c> in
    /// <paramref name="query"/> applies instead, as in <see cref="Search"/>.</param>
    /// <returns>A cold observable emitting <c>{"count":N,"results":[MeshNode…]}</c> or an
    /// <c>"Error: …"</c> sentinel.</returns>
    public IObservable<string> QueryNodes(string query, int limit = 50)
    {
        // Debug, not Information: this verb backs per-keystroke browser UX (search suggestions,
        // the notification bell) — Information would ship a line per keystroke to Loki.
        logger.LogDebug("QueryNodes called with query={Query}, limit={Limit}", query, limit);

        limit = SmallerLimit(new QueryParser().Parse(query), Math.Clamp(limit, 1, 200));

        return mesh.Query<MeshNode>(new MeshQueryRequest { Query = query, Limit = limit })
            .Take(1)
            .Select(change =>
            {
                var items = change.Items.Take(limit).ToImmutableList();
                var payload = new JsonObject
                {
                    ["count"] = items.Count,
                    ["results"] = JsonSerializer.SerializeToNode(items, hub.JsonSerializerOptions) ?? new JsonArray(),
                };
                return ToolAnswerJson.Write(payload);
            })
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Error querying nodes with query {Query}", query);
                return Observable.Return($"Error: {ex.Message}");
            });
    }

    /// <summary>
    /// Resolves a URL-shaped path into its node address and layout-area remainder — the transport
    /// twin of the Blazor GUI's <c>IPathResolver.ResolveNavigationPath</c> (the same split
    /// <c>ApplicationPage</c> applies to <c>/{path}/{area}/{id}</c> URLs). A remote shell calls this
    /// once per navigation so its live area subscription targets the actual node hub instead of the
    /// raw URL path.
    /// </summary>
    /// <param name="path">The URL path to resolve (UCR <c>@/…</c> accepted).</param>
    /// <returns>A cold observable emitting <c>{"prefix":"…","remainder":"…"}</c>, a
    /// <c>"Not found: …"</c> sentinel when nothing matches, or <c>"Error: …"</c>.</returns>
    public IObservable<string> Resolve(string path)
    {
        // Debug, not Information: called once per GUI navigation — too hot for Loki.
        logger.LogDebug("Resolve called with path={Path}", path);

        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return("Error: path is required.");

        var resolvedPath = ResolvePath(path).Trim('/');
        if (string.IsNullOrWhiteSpace(resolvedPath))
            return Observable.Return("Error: path is required.");

        var pathResolver = hub.ServiceProvider.GetRequiredService<IPathResolver>();
        return pathResolver.ResolveNavigationPath(resolvedPath)
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(10))
            .SelectMany(resolution => resolution is null
                ? Observable.Return($"Not found: {resolvedPath}")
                // Also surface the node's configured "if no access ⇒ redirect here" target
                // (PartitionAccessPolicy.RedirectOnDenied — nearest ancestor wins) so a remote shell can
                // do the SAME access-denied redirect the Blazor NamedAreaView does: a not-yet-enrolled
                // visitor who hits a gated course lands on its public paywall / {course}/Overview instead
                // of a dead-end "Access denied" card. Best-effort + bounded — on error/timeout the field
                // is null and the shell falls through to the honest error. The loop-guard (IsSafeRedirect)
                // and the navigation itself live client-side, exactly as they do in NamedAreaView.
                : hub.GetRedirectOnDenied(resolution.Prefix)
                    .Take(1)
                    .Timeout(TimeSpan.FromSeconds(5))
                    .Catch((Exception _) => Observable.Return<string?>(null))
                    .Select(redirect => ToolAnswerJson.Write(new JsonObject
                    {
                        ["prefix"] = resolution.Prefix,
                        ["remainder"] = resolution.Remainder,
                        ["redirectOnDenied"] = redirect,
                    })))
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Resolve failed for {Path}", resolvedPath);
                return Observable.Return($"Error: {ex.Message}");
            });
    }

    /// <summary>
    /// The string-content contract of <paramref name="nodeType"/>'s declared content type — the same
    /// rule the write boundary applies (<see cref="MeshWeaver.Graph.Security.StringifiedContent.Contract"/>),
    /// so a type whose content reads from a string keeps a JSON-shaped string body here too.
    /// </summary>
    private MeshWeaver.Graph.Security.StringifiedContent.Contract StringContentContract(string? nodeType)
        => MeshWeaver.Graph.Security.StringifiedContent.ContractOf(
            hub.ServiceProvider.GetService<IMeshContentTypeRegistry>(), hub.JsonSerializerOptions, nodeType, logger, out _);

    /// <summary>
    /// Deserialises a single MeshNode from JSON (repairing common LLM JSON defects), validates its
    /// identity and content schema, then creates it in the mesh.
    /// </summary>
    /// <param name="node">The JSON MeshNode to create (requires id, name, nodeType, namespace).</param>
    /// <returns>A cold observable emitting <c>"Created: {path}"</c> or a descriptive error string.</returns>
    public IObservable<string> Create(string node)
    {
        logger.LogInformation("Create called");

        // The link check below runs after the write, on the thread that delivered its verdict; whose
        // links they are is decided now (MeshWeaver#6570).
        var caller = CaptureCaller();
        return Observable.Defer(() =>
        {
            MeshNode? meshNode;
            // The caller's RAW content too: the typed deserialisation drops every content member
            // the bound type does not declare, and only the raw JSON still names what was dropped
            // — or what `$type` the caller claimed (see ValidateCreatedContent).
            JsonObject? rawContent;
            JsonNode? rawNode;
            try
            {
                var sanitized = RepairJson(node);
                meshNode = JsonSerializer.Deserialize<MeshNode>(sanitized, hub.JsonSerializerOptions);
                // The same JSON syntax the typed read above accepted (comments, trailing commas): adding
                // validation must not narrow what the verb takes.
                rawNode = JsonNode.Parse(
                    sanitized,
                    documentOptions: new JsonDocumentOptions
                    {
                        CommentHandling = hub.JsonSerializerOptions.ReadCommentHandling,
                        AllowTrailingCommas = hub.JsonSerializerOptions.AllowTrailingCommas,
                    });
                rawContent = (rawNode as JsonObject)?["content"] as JsonObject;
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "Create: invalid JSON, length={Length}", node.Length);
                return Observable.Return(
                    $"Invalid JSON: {ex.Message}. Tip: ensure all quotes and special characters in markdown content are properly escaped for JSON strings.");
            }

            if (meshNode == null)
                return Observable.Return("Invalid node: deserialized to null.");

            // A record sent as a JSON STRING has no members for any check below to see (#9514).
            if (MeshWeaver.Graph.Security.StringifiedContent.Refusal("create", rawNode, StringContentContract) is { } stringified)
                return Observable.Return(stringified);

            // 🚨 The id is written AS GIVEN — slashes included. See NormalizeNamespace's note.
            meshNode = NormalizeNamespace(meshNode);

            var identityError = ValidateNodeIdentity(meshNode, "create");
            if (identityError != null)
                return Observable.Return(identityError);

            // 🚨 Same silent drop Patch and Update refuse: a content member the bound type does
            // not declare is lost by the typed deserialisation above, and Create answered
            // "Created:" over it (Systemorph/MeshWeaver.Plugins#3042 — `description` and an
            // unknown `status` on a Feedback filing vanished without a word). Refuse it here when
            // this hub has typed the content; the probe below judges the in-mesh case, where the
            // content is still a JsonElement on this hub.
            if (meshNode.Content is { } typedContent
                && UnknownContentMembers(rawContent, typedContent, hub.JsonSerializerOptions, honourRoundTripBuffer: false)
                    is { Count: > 0 } unknownMembers)
                return Observable.Return(UnknownContentMembersMessage(
                    "create", meshNode.Path, meshNode.NodeType, typedContent.GetType(), unknownMembers));

            // Validate content against schema when content is provided.
            var validationObs = meshNode.Content != null
                ? ValidateContentWithSchema(meshNode, rawContent)
                : Observable.Return<string?>(null);

            return validationObs.SelectMany(validationError =>
                validationError != null
                    ? Observable.Return(validationError)
                    : mesh.CreateNode(meshNode)
                .Select(created =>
                {
                    OnNodeChange?.Invoke(new NodeChangeEntry
                    {
                        Path = created.Path,
                        Operation = "Created",
                        VersionBefore = null,
                        VersionAfter = created.Version,
                        NodeType = created.NodeType,
                        NodeName = created.Name
                    });
                    return created;
                })
                .SelectMany(created => WithDeadLinks($"Created: {created.Path}", created, before: null, caller))
                .Catch((Exception ex) =>
                {
                    logger.LogWarning(ex, "Error creating node");
                    return Observable.Return($"Error: creating node: {ex.Message}");
                }));
        });
    }

    /// <summary>
    /// Judges the stringified items of an <see cref="Update"/> batch against what each node ALREADY
    /// stores, and answers exactly once: the first refusal, or <c>null</c> when every item re-sends
    /// its stored string (the boundary's own exemption, <c>StringifiedContent.ReassertsStored</c>).
    ///
    /// <para>🚨 FAIL-CLOSED on every shape of the pre-read (MeshWeaver#9713). The verdict of an item
    /// whose read faults — synchronously while composing it or as an <c>OnError</c> — or answers
    /// UNAVAILABLE is "unknown whether this node exists", answered with the retryable unavailable
    /// message and never written; an item whose read completes WITHOUT an outcome keeps its refusal.
    /// Before this, a faulting read faulted the whole <see cref="Update"/> (no per-item string), and
    /// an empty read contributed no verdict, so the batch proceeded to the write with that item
    /// unjudged.</para>
    /// </summary>
    internal static IObservable<string?> JudgeStringifiedItems(
        IReadOnlyList<(MeshNode Node, string Refusal)> items,
        Func<MeshNode, IObservable<NodeReadOutcome>> readStored,
        Func<MeshNode, string> pathOf,
        ILogger logger)
    {
        return items
            .Select(candidate => Observable.Defer(() => readStored(candidate.Node))
                .Take(1)
                .Select(outcome => outcome.IsUnavailable
                    ? UnavailableMessage(SafePath(candidate.Node), outcome.UnavailableReason ?? "the read reached no verdict")
                    : MeshWeaver.Graph.Security.StringifiedContent.ReassertsStored(
                        outcome.Node?.Content, candidate.Node.Content)
                        ? null
                        : candidate.Refusal)
                // Completed with no outcome: nothing proves the item re-asserts its stored string.
                .DefaultIfEmpty(candidate.Refusal)
                .Catch((Exception ex) =>
                {
                    logger.LogWarning(ex,
                        "Update pre-read for a stringified item at {Path} faulted — the item is answered UNAVAILABLE, nothing is written",
                        SafePath(candidate.Node));
                    return Observable.Return<string?>(UnavailableMessage(
                        SafePath(candidate.Node), $"the pre-read faulted: {ex.GetType().Name}: {ex.Message}"));
                }))
            .ToObservable()
            .Concat()
            .ToList()
            .Select(verdicts => verdicts.FirstOrDefault(v => v is not null));

        string SafePath(MeshNode node)
        {
            try { return pathOf(node); }
            catch (Exception) { return node.Id ?? "(unnamed)"; }
        }
    }

    /// <summary>
    /// Full-replacement update of one or more existing nodes from a JSON array. Each node is validated and
    /// written independently (results combine in input order); a read-your-writes barrier ensures a
    /// following read sees the reconciled state.
    ///
    /// <para>🚨 This is the FULL-ENTITY shape (pattern 3 of <c>Doc/Architecture/ExpressingAWrite</c>), and
    /// it is only correct when the caller is the sole authority for the node's content — a one-way sync
    /// source, or a buffer that IS the new content. Every field the supplied node does not mention is
    /// still WRITTEN, so a concurrent writer's field is reverted rather than preserved. To change some
    /// fields and leave the rest alone use <see cref="Patch"/>; to edit text inside a long body use
    /// <see cref="EditContent"/>. Neither this verb nor <see cref="Patch"/> can express a FOLD
    /// ("bump this counter") — both require the caller to know the current value, which is a stale read
    /// the moment a second writer exists (#4928).</para>
    /// </summary>
    /// <param name="nodes">A JSON array of complete MeshNode objects to write.</param>
    /// <returns>A cold observable emitting a newline-joined per-node result/error summary.</returns>
    public IObservable<string> Update(string nodes)
    {
        logger.LogInformation("Update called");

        // The read-for-claim below runs when the Defer is subscribed; the identity is the caller's,
        // captured now (MeshWeaver#6570).
        var caller = CaptureCaller();
        return Observable.Defer(() =>
        {
            List<MeshNode>? nodeList;
            // The caller's RAW array too, element for element: the typed deserialisation below drops
            // every content member the bound type does not declare, and only the raw JSON still
            // names what was dropped (see UnknownContentMembers).
            JsonArray? rawArray;
            try
            {
                var sanitized = RepairJson(nodes);
                nodeList = JsonSerializer.Deserialize<List<MeshNode>>(sanitized, hub.JsonSerializerOptions);
                rawArray = JsonNode.Parse(sanitized) as JsonArray;
            }
            catch (JsonException ex)
            {
                return Observable.Return($"Invalid JSON: {ex.Message}");
            }
            // A record sent as a JSON STRING has no members for any check below to see (#9514). The
            // whole batch is refused before anything is written — EXCEPT an item that re-sends the
            // string its node ALREADY stores (StringifiedContent.ReassertsStored, the boundary's own
            // exemption): a node stored that way before this rule existed must stay updatable in its
            // other fields. Only items the rule would refuse are read; a batch without one reads nothing.
            // Each candidate carries its node and its own refusal, bound by pattern match — no index
            // back into a nullable list.
            var stringifiedItems = rawArray is { } raw && nodeList is { } list
                ? Enumerable.Range(0, Math.Min(raw.Count, list.Count))
                    .SelectMany(index => raw[index] is JsonObject item && list[index] is { } candidate
                        && MeshWeaver.Graph.Security.StringifiedContent.Refusal("update", item, StringContentContract) is { } refusal
                            ? [(Node: candidate, Refusal: refusal)]
                            : Array.Empty<(MeshNode Node, string Refusal)>())
                    .ToImmutableList()
                : ImmutableList<(MeshNode Node, string Refusal)>.Empty;
            if (stringifiedItems.IsEmpty)
                return Write();
            return JudgeStringifiedItems(
                    stringifiedItems,
                    node => FetchNode(NormalizeNamespace(node).Path, caller)
                        .CarryAccessContext(hub.ServiceProvider, caller),
                    node => NormalizeNamespace(node).Path ?? node.Id ?? "(unnamed)",
                    logger)
                .SelectMany(refused => refused is not null
                    ? Observable.Return(refused)
                    : Write());

            IObservable<string> Write()
            {
                if (nodeList == null || nodeList.Count == 0)
                    return Observable.Return("No nodes provided.");

                // Validate each node up-front and spawn per-node UpdateNode observables for the rest.
                // Per-node outputs combine in input order via Concat so the caller sees a deterministic
                // result string even for batches.
                var perNode = ImmutableList<IObservable<string>>.Empty;
                for (var index = 0; index < nodeList.Count; index++)
                {
                    var rawNode = nodeList[index];
                    if (rawNode == null)
                    {
                        perNode = perNode.Add(Observable.Return(
                            "Error: array contained a null entry. Each array element must be a complete MeshNode JSON object."));
                        continue;
                    }

                    // 🚨 The id is written AS GIVEN — slashes included. See NormalizeNamespace's note.
                    var meshNode = NormalizeNamespace(rawNode);

                    var identityError = ValidateNodeIdentity(meshNode, "update");
                    if (identityError != null)
                    {
                        perNode = perNode.Add(Observable.Return(identityError));
                        continue;
                    }

                    if (meshNode.Content == null)
                    {
                        perNode = perNode.Add(BuildNullContentError(meshNode.Path, meshNode.NodeType!));
                        continue;
                    }

                    // 🚨 Same silent drop as Patch: a content member the bound type does not declare is
                    // lost by the typed deserialisation above, and the landed-write check could never
                    // see it, so "Updated:" was reported for a field that was never written. Refuse it.
                    if ((rawArray is not null && index < rawArray.Count ? rawArray[index] : null) is JsonObject rawElement
                        && rawElement["content"] is JsonObject rawContent
                        && UnknownContentMembers(rawContent, meshNode.Content, hub.JsonSerializerOptions)
                            is { Count: > 0 } unknownMembers)
                    {
                        perNode = perNode.Add(Observable.Return(UnknownContentMembersMessage(
                            "update", meshNode.Path, meshNode.NodeType, meshNode.Content.GetType(), unknownMembers)));
                        continue;
                    }

                    var versionBefore = meshNode.Version;
                    var currentPath = meshNode.Path;
                    var nodeForCapture = meshNode;
                    // 🚨 The sync CLAIM is ownership metadata, not authorable content: a caller that
                    // does not NAME `syncBehavior` has not decided it. Deserialising the omitted key
                    // yields the default (Include), so a full-entity update by an agent that sent
                    // back the content it meant to change silently RELEASED the node's claim — and
                    // the next static-repo import pruned a runtime record as "absent from the repo"
                    // (MeshWeaver.Plugins#2803: a triage item's verdict write, v3 of
                    // Hosting/Triage/ci-failure/systemorph-meshweaver-36988365138). Carry the live
                    // node's claim unless the caller states one; an explicit value — including
                    // Include, the "resume sync" decision — is written as given.
                    var claimRead = NamesSyncBehavior(
                            rawArray is not null && index < rawArray.Count ? rawArray[index] as JsonObject : null)
                        ? null
                        : FetchNode(currentPath, caller);
                    perNode = perNode.Add(
                        ValidateContentWithSchema(nodeForCapture).SelectMany(validationError =>
                            validationError != null
                                ? Observable.Return(validationError)
                                : (claimRead is null
                                    ? Observable.Return(NodeReadOutcome.Found(nodeForCapture))
                                    : claimRead.Take(1).Select(outcome => outcome.IsUnavailable || outcome.Node is not { } live
                                        ? outcome
                                        : NodeReadOutcome.Found(nodeForCapture with { SyncBehavior = live.SyncBehavior })))
                                .SelectMany(claimed => claimed.IsUnavailable
                                    ? Observable.Return(UnavailableMessage(currentPath, claimed.UnavailableReason!))
                                    : mesh.UpdateNode(claimed.Node ?? nodeForCapture)
                                    // UpdateNode emits only on the owner's commit verdict and faults
                                    // on every refusal — that IS the confirmation (#6635; see
                                    // ConfirmCommitted). Never re-read the caller's values from the
                                    // live node: a field another writer consumes is not a lost write.
                                    .SelectMany(committed => ConfirmCommitted(currentPath, committed)
                                        .Select(after =>
                                        {
                                            OnNodeChange?.Invoke(new NodeChangeEntry
                                            {
                                                Path = after.Path,
                                                Operation = "Updated",
                                                VersionBefore = versionBefore,
                                                VersionAfter = after.Version,
                                                NodeType = after.NodeType,
                                                NodeName = after.Name
                                            });
                                            return after;
                                        }))
                                    .SelectMany(after => WithDeadLinks($"Updated: {after.Path}", after, before: null, caller))
                                    .Catch((Exception ex) =>
                                        Observable.Return($"Error: updating {currentPath}: {ex.Message}")))));
                }

                return perNode
                    .ToObservable()
                    .Concat()
                    .ToList()
                    .Select(lines => string.Join("\n", lines))
                    .Catch((Exception ex) =>
                    {
                        logger.LogWarning(ex, "Error updating nodes");
                        return Observable.Return($"Error: {ex.Message}");
                    });
            }
        });
    }

    /// <summary>
    /// Pretty-prints a MeshNode for inclusion in diff output. Indented JSON keeps each
    /// field on its own line so the unified diff shows field-level changes rather than
    /// one massive minified line.
    /// </summary>
    private string SerialisePretty(MeshNode node) =>
        ToolAnswerJson.Serialize(node, new JsonSerializerOptions(hub.JsonSerializerOptions) { WriteIndented = true });

    /// <summary>
    /// Partial update of a single node: only the keys present in <paramref name="fields"/> change, with
    /// <c>content</c> deep-merged per RFC 7396 (omitted keys preserved, a null member deletes that key).
    /// Merged content is schema-validated before the write.
    ///
    /// <para>This is the PATCH shape (pattern 2 of <c>Doc/Architecture/ExpressingAWrite</c>) and it is the
    /// right default for "change these fields, leave the rest alone". Two limits worth knowing: it replaces
    /// a text field WHOLESALE (for an edit inside a long markdown body or code source use
    /// <see cref="EditContent"/>, which splices), and it cannot express a FOLD — <c>count + 1</c> has to be
    /// computed by the caller from a read that a second writer can invalidate before the patch lands
    /// (#4928).</para>
    /// </summary>
    /// <param name="path">The exact path of the node to patch.</param>
    /// <param name="fields">A JSON object holding only the fields to change.</param>
    /// <returns>A cold observable emitting <c>"Patched: {path}"</c> (with version delta) or a descriptive error string.</returns>
    public IObservable<string> Patch(string path, string fields)
    {
        logger.LogInformation("Patch called for path={Path}", path);

        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return("Error: path is required.");

        // The node read and schema check answer on later reactive callbacks. Capture the tool's
        // authenticated writer at CALL time, not from whichever identity happens to be ambient
        // when those callbacks eventually issue UpdateNode. Without this, an agent's System write
        // can arrive with no writer (or inherit another circuit user) even though the patch lands.
        var access = hub.ServiceProvider.GetService<AccessService>();
        var caller = CaptureCaller();
        return Observable.Defer(() =>
        {
            using var callerScope = access?.SwitchAccessContext(caller);
            var resolvedPath = ResolvePath(path);
            if (string.IsNullOrWhiteSpace(resolvedPath))
                return Observable.Return("Error: path is required.");

            // Validate fields is a JSON object client-side. The actual merge happens
            // on the node hub via PatchDataRequest — no need to fetch the existing
            // MeshNode here, the hub applies the delta to its own workspace state.
            JsonObject? jsonObj;
            try
            {
                var sanitized = RepairJson(fields);
                jsonObj = JsonNode.Parse(sanitized) as JsonObject;
            }
            catch (JsonException ex)
            {
                return Observable.Return($"Invalid JSON: {ex.Message}");
            }

            if (jsonObj == null)
                return Observable.Return("Error: fields must be a JSON object");

            if (jsonObj.ContainsKey("name") && string.IsNullOrWhiteSpace(jsonObj["name"]?.ToString()))
                return Observable.Return(
                    $"Error: cannot patch {resolvedPath}: 'name' is empty. " +
                    "Provide a non-empty human-readable display name, or omit the 'name' key.");

            // Read-merge-write via DataChangeRequest. FetchNode returns null when the
            // path doesn't resolve (now with path-match verification so we don't
            // accidentally patch an ancestor hub).
            return FetchNode(resolvedPath, caller)
                .CarryAccessContext(hub.ServiceProvider, caller)
                .SelectMany(outcome =>
            {
                // 🚨 The read-before-write MUST NOT report a stall as "node not found" (#974) —
                // that message tells the caller to go create the node instead, which duplicates a
                // node that already exists. An unavailable read means the write cannot proceed and
                // should be RETRIED, not converted into a create.
                if (outcome.IsUnavailable)
                    return Observable.Return(UnavailableMessage(resolvedPath, outcome.UnavailableReason!));

                var existing = outcome.Node;
                if (existing == null)
                    return Observable.Return(
                        $"Error: node not found at {resolvedPath}. The path must be the node's exact 'path' property " +
                        "(never its display name). Locate it with Search (e.g. Search('name:\"…the name…\"')) and " +
                        "retry with the 'path' value from the match; to create a new node instead, use Create.");

                // Content-specific rejections carry the expected schema so agents
                // can recover on the next call without guessing.
                if (jsonObj.ContainsKey("content") && jsonObj["content"] is null)
                    return BuildNullContentError(existing.Path, existing.NodeType!);

                // A record sent as a JSON STRING (#9514), judged against the type the node will have:
                // the patched nodeType when the fields name one, else the stored node's.
                // Re-sending the string ALREADY stored is not a new write of it (the boundary's own
                // exemption, StringifiedContent.ReassertsStored): a node stored that way before this
                // rule existed must stay patchable in its other fields.
                if (!MeshWeaver.Graph.Security.StringifiedContent.ReassertsStored(existing.Content, jsonObj["content"])
                    && MeshWeaver.Graph.Security.StringifiedContent.Refusal(
                        "patch", jsonObj, nodeType => StringContentContract(nodeType ?? existing.NodeType)) is { } stringified)
                    return Observable.Return(stringified);

                // 🚨 REFUSE what we cannot apply — never report success for a field that was
                // dropped. The merge below reads a FIXED set of keys off the payload; anything else
                // the caller sent was parsed into `partial` and then silently discarded while the
                // tool still answered "Patched: {path}".
                //
                // Measured 2026-08-05: seven `{"mainNode":"AgenticPension"}` patches against
                // root-scoped AccessAssignment nodes on a customer mesh each returned "Patched" and
                // changed nothing — version stayed 1, the June timestamp stayed. Those grants were
                // scoped to ROOT (every partition), so the "fix" that reported success left a
                // mesh-wide privilege escalation exactly where it was. A write that lies about
                // having happened is worse than one that fails: the failure gets retried.
                if (UnapplicableFields(jsonObj) is { Count: > 0 } unapplicable)
                    return Observable.Return(
                        $"Error: cannot patch {resolvedPath}: {string.Join(", ", unapplicable.Select(f => $"'{f}'"))} "
                        + $"{(unapplicable.Count == 1 ? "is" : "are")} not patchable. "
                        + $"Patchable fields: {string.Join(", ", PatchableFields.Order())}. "
                        + "Identity and audit fields (id, path, namespace, version, created*, lastModified*) are "
                        + "owned by the mesh; to change a node's shape beyond these, use Update with the full node.");

                // What the patch makes of the node as READ: judged by the checks below. What is WRITTEN is the
                // same delta applied to the LIVE node, inside the write (see the UpdateWithValidation call).
                var merged = ApplyDelta(existing, jsonObj);

                // 🚨 REFUSE content members the bound type does not declare. The merged content was
                // deserialised into the TYPE this portal has bound for the NodeType, and System.Text.Json
                // drops a member that type does not declare without a word — the owner then commits a
                // node without it, and the tool answered "Patched:" for a write that changed
                // nothing of what the caller asked. Measured on a Crm/Counterparty node whose NodeType had just gained
                // aliases/domains/matchCaseSensitive: "Patched" twice, version unchanged, keys absent on
                // read-back — because the running type was the one compiled BEFORE the fields existed.
                if (jsonObj["content"] is JsonObject callerContent
                    && merged.Content is { } typedContent
                    && UnknownContentMembers(callerContent, typedContent, hub.JsonSerializerOptions, honourRoundTripBuffer: false)
                        is { Count: > 0 } unknownMembers)
                    return Observable.Return(UnknownContentMembersMessage(
                        "patch", resolvedPath, existing.NodeType, typedContent.GetType(), unknownMembers));

                // 🚨 A patch that changes NOTHING is not "Patched". Compare what would be stored with
                // what is stored; equal ⇒ say so and write nothing, so a caller can tell "my value is
                // already there" from "my value landed" (the version tells the second story).
                // 🚨 AUTHORIZED FIRST: this answer skips mesh.UpdateNode, which is where the owner's
                // Update check runs, so without its own check a caller holding Read but not Update
                // would be told "No change" where every other patch of theirs is refused. Ask the
                // SAME question the owner asks — the raw (path, Update) fold, re-decided through the
                // node's INodeTypeAccessRule on a definitive denial — and fail closed otherwise.
                if (JsonNode.DeepEquals(
                        JsonSerializer.SerializeToNode(existing, hub.JsonSerializerOptions),
                        JsonSerializer.SerializeToNode(merged, hub.JsonSerializerOptions)))
                    return CheckUpdateOutcome(resolvedPath, "Patch", caller)
                        .Select(outcome => outcome.IsGranted
                            ? $"No change: {existing.Path} (v{existing.Version}) — every field in the patch "
                                + "already holds that value, so nothing was written."
                            : outcome.IsUndetermined
                                ? $"Error: patching {resolvedPath}: the permission check did not complete "
                                    + $"({outcome.UndeterminedReason}). Nothing was written; retry."
                                : $"Error: patching {resolvedPath}: access denied — Update permission on this "
                                    + "node is required. Nothing was written.");

                // Validate merged content against the NodeType's schema when the
                // caller touched content. Surface the schema in the error so an
                // agent can fix its payload on the retry.
                var validationObs = (jsonObj.ContainsKey("content") && !string.IsNullOrEmpty(merged.NodeType) && merged.Content != null)
                    ? ValidateContentWithSchema(merged)
                    : Observable.Return<string?>(null);

                var versionBefore = existing.Version;
                return validationObs
                    .CarryAccessContext(hub.ServiceProvider, caller)
                    .SelectMany(validationError =>
                    validationError != null
                        ? Observable.Return(validationError)
                        // 🚨 THE DELTA IS APPLIED TO THE LIVE NODE, INSIDE THE WRITE. `merged` was composed
                        // from a read that is older than the write by a schema check and the validators.
                        // Written as a full node it put that older state back: a member (or a name) another
                        // writer had added meanwhile was deleted, and both callers were told "Patched"
                        // (Plugins#6864: two verifiers, one verdict left). Only the caller's keys are the
                        // caller's to write.
                        : Observable.Defer(() => NodeUpdatePipeline.UpdateWithValidation(hub, merged, live =>
                                string.Equals(live.NodeType, existing.NodeType, StringComparison.Ordinal)
                                    ? ApplyDelta(live, jsonObj)
                                    : throw new InvalidOperationException(
                                        $"the node's type changed from '{existing.NodeType}' to '{live.NodeType}' while the patch was "
                                        + "checked, so the check no longer covers it. Nothing was written; read the node and retry.")))
                            .CarryAccessContext(hub.ServiceProvider)
                            // 🚨 The success string is gated on the OWNER'S COMMIT VERDICT, which
                            // is what UpdateNode emits (#2661) — a late Conflict/AccessDenied NACK
                            // faults it and lands in the Catch below. Never on re-reading the
                            // caller's own leaves from the live node: an intent field another
                            // writer consumes right after it lands (a control plane clearing
                            // `requestedAction`) made that read report a landed write as NOT landed
                            // and tell the caller to retry a non-idempotent request (#6635). See
                            // ConfirmCommitted.
                            .SelectMany(committed => ConfirmCommitted(resolvedPath, committed)
                                .Select(after =>
                                {
                                    OnNodeChange?.Invoke(new NodeChangeEntry
                                    {
                                        Path = after.Path,
                                        Operation = "Updated",
                                        VersionBefore = versionBefore,
                                        VersionAfter = after.Version,
                                        NodeType = after.NodeType,
                                        NodeName = after.Name
                                    });
                                    var versionText = after.Version > versionBefore
                                        ? $" (v{versionBefore} → v{after.Version})"
                                        : "";
                                    return (Answer: $"Patched: {after.Path}{versionText}", After: after);
                                }))
                            .SelectMany(patched => WithDeadLinks(patched.Answer, patched.After, existing, caller))
                            .Catch((Exception ex) =>
                                Observable.Return($"Error: patching {merged.Path}: {ex.Message}")));
            })
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Error patching node at {Path}", path);
                return Observable.Return($"Error: {ex.Message}");
            });
        });
    }

    /// <summary>
    /// Anchored text edit on a node's primary text content (Markdown body or Code source).
    /// Replaces an exact substring, so the agent supplies just the snippet to change plus
    /// enough surrounding context to make it unique — instead of re-emitting the whole
    /// document through Patch (token cost + truncation corruption on long files).
    /// Same read-your-writes semantics as Patch. Every failure mode returns a descriptive
    /// error telling the agent how to recover.
    /// <para>🚨 ATOMIC (#1716): the anchor check-and-replace runs INSIDE
    /// <c>GetMeshNodeStream(path).Update(...)</c> against the LIVE node — not against a
    /// pre-read snapshot. A content-only edit ships as a base-fingerprinted splice the
    /// owner applies only when its live text provably matches the base; a Conflict NACK
    /// re-enqueues the lambda, which re-verifies the anchor against fresh state. The
    /// success string is additionally gated on the edit provably landing in the live
    /// mirror, so an exhausted late-NACK retry surfaces as an error, never "Edited:".</para>
    ///
    /// <para>🚨 ANCHORED, not POSITIONAL, and that is the design (pattern 2 of
    /// <c>Doc/Architecture/ExpressingAWrite</c>). An offset or a (row, column) is meaningless the moment
    /// another writer inserts a character above it, and a splice aimed at a stale position lands in the
    /// WRONG PLACE without erroring — the one silent-corruption shape in the write design. An anchor is
    /// re-verified against live text, so the same race surfaces as
    /// <see cref="AnchorNotFoundException"/> instead. A positional splice is legal only when it carries a
    /// base fingerprint the owner checks, which is what the content-only splice path already does.</para>
    /// </summary>
    public IObservable<string> EditContent(string path, string oldText, string newText, bool replaceAll = false)
    {
        logger.LogInformation("EditContent called for path={Path}", path);

        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return("Error: path is required.");
        if (string.IsNullOrEmpty(oldText))
            return Observable.Return(
                "Error: oldText is required — Get the node and copy the exact text to replace, including whitespace.");
        if (oldText == newText)
            return Observable.Return("Error: oldText and newText are identical — nothing to change.");

        var caller = CaptureCaller();
        return Observable.Defer(() =>
        {
            var resolvedPath = ResolvePath(path);
            return FetchNode(resolvedPath, caller).SelectMany(outcome =>
            {
                // Same read-before-write rule as Patch: a stall must never be reported as a
                // missing node, because that steers the caller into creating a duplicate (#974).
                if (outcome.IsUnavailable)
                    return Observable.Return(UnavailableMessage(resolvedPath, outcome.UnavailableReason!));

                var existing = outcome.Node;
                if (existing == null)
                    return Observable.Return(
                        $"Error: node not found at {resolvedPath}. The path must be the node's exact 'path' property — " +
                        "locate it with Search and retry with the 'path' value from the match.");

                // Pre-flight ONLY (#1716): this snapshot supplies the friendly not-text error
                // and the pre-write version for the read-your-writes barrier. The authoritative
                // anchor check runs inside the write lambda below — a snapshot-verified anchor
                // can be gone by the time the write applies.
                if (ExtractEditableText(existing) is null)
                    return Observable.Return(
                        $"Error: cannot edit {resolvedPath}: its content is " +
                        $"{existing.Content?.GetType().Name ?? "empty"}, not editable text. EditContent works on " +
                        "Markdown and Code nodes and on the body of a Space that has one; for structured content use Patch with the full 'content' object.");

                var versionBefore = existing.Version;
                var appliedCount = 0;
                string? expectedText = null;
                return hub.GetWorkspace().GetMeshNodeStream(resolvedPath)
                    // The anchored check-and-replace runs against the LIVE node the framework
                    // hands the lambda (the CollaborationPlugin.SuggestEdit shape). On a
                    // Conflict NACK the re-enqueued lambda re-counts against fresh state, so
                    // the uniqueness check and the replacement always see the same text the
                    // write applies to. The lambda records the EXACT post-edit text it
                    // produced (a re-run overwrites it) — the landed-write gate below compares
                    // against that, never against bare newText presence: newText can occur
                    // elsewhere in the document BEFORE the edit, which would satisfy a
                    // presence check even for a write that never applied.
                    .Update(live =>
                    {
                        var updated = ApplyAnchoredEdit(live, oldText, newText, replaceAll, out var count);
                        appliedCount = count;
                        expectedText = ExtractEditableText(updated);
                        return updated;
                    })
                    .Take(1)
                    .DefaultIfEmpty()
                    // Same read-your-writes barrier as Patch — see comment there.
                    .SelectMany(_ => WaitForReadYourWrites(resolvedPath, versionBefore))
                    // 🚨 Gate the success string on the edit provably landing (#1716):
                    // UpdateRemote emits OPTIMISTICALLY after its short owner-response bound,
                    // and an exhausted late-NACK retry only logs LATE_NACK_TERMINAL. Wait
                    // (bounded) until the live mirror provably reflects OUR edit; name the
                    // conflict when it never does, instead of lying "Edited:". The expected
                    // text is read per emission (Func) so a Conflict re-enqueue's re-run —
                    // which rewrites expectedText — is picked up by the live predicate.
                    .SelectMany(_ => WaitForEditApplied(resolvedPath, oldText, newText, () => expectedText))
                    .SelectMany(after =>
                    {
                        if (after is null)
                            return Observable.Return($"Error: the edit did not land on {resolvedPath} — a concurrent " +
                                   "change conflicted with it. Get the node to see its current " +
                                   "content and retry with a fresh oldText.");
                        OnNodeChange?.Invoke(new NodeChangeEntry
                        {
                            Path = after.Path,
                            Operation = "Updated",
                            VersionBefore = versionBefore,
                            VersionAfter = after.Version,
                            NodeType = after.NodeType,
                            NodeName = after.Name
                        });
                        var plural = appliedCount == 1 ? "" : "s";
                        return WithDeadLinks(
                            $"Edited: {after.Path} ({appliedCount} replacement{plural})", after, existing, caller);
                    })
                    .Catch((Exception ex) =>
                        Observable.Return(TranslateAnchoredEditError(ex, resolvedPath)));
            })
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Error editing node at {Path}", path);
                return Observable.Return($"Error: {ex.Message}");
            });
        });
    }

    /// <summary>
    /// Maps the anchored-edit exception types thrown inside the write lambda back to the
    /// tool's contract error strings — byte-identical to the messages the pre-#1716
    /// snapshot check produced, so agents see an unchanged contract.
    /// </summary>
    private static string TranslateAnchoredEditError(Exception ex, string resolvedPath) => ex switch
    {
        AnchorNotFoundException notFound =>
            $"Error: the text to replace was not found in {resolvedPath}. Get the node and copy the " +
            "exact text — including whitespace and line breaks — then retry. " +
            $"(Current content is {notFound.ContentLength} chars.)",
        AmbiguousAnchorException ambiguous =>
            $"Error: the text to replace occurs {ambiguous.OccurrenceCount} times in {resolvedPath}. Include more " +
            "surrounding context to make the match unique, or set replaceAll=true to change every occurrence.",
        _ => $"Error: editing {resolvedPath}: {ex.Message}"
    };

    /// <summary>
    /// Bounded wait for the anchored edit to be OBSERVABLE in the live mirror: emits the
    /// first node state that provably reflects the edit (see <see cref="IsEditApplied"/>),
    /// or <c>null</c> when it never appears within the budget (the write was NACKed away
    /// or lost). <paramref name="expectedText"/> is a live read of the post-edit text the
    /// update lambda produced — a Func, not a snapshot, because a Conflict re-enqueue
    /// re-runs the lambda and rewrites the expectation. Subscribes the cache mirror's
    /// READ stream — same non-deadlocking shape as <see cref="WaitForReadYourWrites"/>.
    /// </summary>
    private IObservable<MeshNode?> WaitForEditApplied(
        string path, string oldText, string newText, Func<string?> expectedText) =>
        hub.GetWorkspace().GetMeshNodeStream(path)
            .Where(n => n is not null
                && expectedText() is { } expected
                && IsEditApplied(n, oldText, newText, expected))
            .Take(1)
            .Select(n => (MeshNode?)n)
            .Timeout(TimeSpan.FromSeconds(5))
            .Catch<MeshNode?, Exception>(_ => Observable.Return<MeshNode?>(null));

    /// <summary>
    /// Whether <paramref name="node"/>'s text provably reflects the applied edit, given
    /// <paramref name="expectedText"/> — the EXACT post-edit text the update lambda produced.
    /// 🚨 STRUCTURAL, never a bare "contains newText" probe: <paramref name="newText"/> can
    /// occur elsewhere in the document BEFORE the edit, so presence alone would report a lost
    /// write as landed. Exact equality with the expectation is the primary check; the fallback
    /// tolerates a concurrent writer landing AFTER our edit (so the mirror never shows exactly
    /// our expected text) by requiring the occurrence structure the edit produced: at least the
    /// expectation's count of <paramref name="newText"/>, and no more than the expectation's
    /// count of <paramref name="oldText"/> (0 unless <paramref name="newText"/> re-contains it).
    /// For a deletion (empty <paramref name="newText"/>) only the anchor-count bound applies.
    /// </summary>
    internal static bool IsEditApplied(MeshNode node, string oldText, string newText, string expectedText)
    {
        var text = ExtractEditableText(node);
        if (text is null)
            return false;
        if (string.Equals(text, expectedText, StringComparison.Ordinal))
            return true;
        var anchorGone = CountOccurrences(text, oldText) <= CountOccurrences(expectedText, oldText);
        return newText.Length > 0
            ? anchorGone && CountOccurrences(text, newText) >= CountOccurrences(expectedText, newText)
            : anchorGone;
    }

    /// <summary>
    /// Rebuilds the derived markdown artefacts (prerendered HTML, code submissions) after a
    /// text edit, preserving the record's other fields (authors, tags, thumbnail, abstract).
    /// Without this, the portal would keep rendering the stale pre-edit HTML.
    /// </summary>
    private static MeshNode WithRerenderedMarkdown(MeshNode node, MarkdownContent md, string newText)
    {
        var parsed = MarkdownContent.Parse(newText, node.Namespace, node.Path);
        return node with
        {
            Content = md with
            {
                Content = newText,
                PrerenderedHtml = parsed.PrerenderedHtml,
                CodeSubmissions = parsed.CodeSubmissions
            },
            PreRenderedHtml = parsed.PrerenderedHtml,
        };
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            count++;
            i += needle.Length;
        }
        return count;
    }

    /// <summary>
    /// Extracts the node's primary editable text — the Markdown body, the Code source, a Space's
    /// body, or a raw string — or <c>null</c> when the content is not editable text (structured content, a
    /// degraded <c>JsonElement</c>, empty).
    /// </summary>
    internal static string? ExtractEditableText(MeshNode node) => node.Content switch
    {
        MarkdownContent md => md.Content,
        CodeConfiguration code => code.Code,
        Space space => space.Body,
        string s => s,
        _ => UntypedMarkdownSource(node)?.Text ?? UntypedSpaceBody(node)?.Text
    };

    /// <summary>
    /// Reads the body of a Space whose content arrived UNTYPED. A Space's page is its
    /// <see cref="Space.Body"/> (Systemorph/MeshWeaver#9331). Answers null for any other node type
    /// and when no body is stored: the welcome text shown then is not the Space's own.
    /// </summary>
    private static (string Key, string Text, JsonObject Payload)? UntypedSpaceBody(MeshNode node)
    {
        if (!string.Equals(node.NodeType, SpaceNodeType.NodeType, StringComparison.OrdinalIgnoreCase))
            return null;
        var raw = node.Content switch
        {
            JsonElement { ValueKind: JsonValueKind.Object } element => element.GetRawText(),
            JsonObject obj => obj.ToJsonString(),
            _ => null
        };
        if (raw is null || JsonNode.Parse(raw) is not JsonObject payload)
            return null;
        // The member keeps its stored spelling, so the edit replaces it instead of adding a second one.
        var key = payload.Select(member => member.Key)
            .FirstOrDefault(name => string.Equals(name, nameof(Space.Body), StringComparison.OrdinalIgnoreCase));
        return key is not null && payload[key] is JsonValue value && value.TryGetValue<string>(out var text)
            ? (key, text, payload)
            : null;
    }

    /// <summary>The untyped Space with its body replaced; every other member stays as it was stored.</summary>
    private static JsonElement WithUntypedSpaceBody((string Key, string Text, JsonObject Payload) source, string text)
    {
        source.Payload[source.Key] = text;
        return JsonSerializer.SerializeToElement(source.Payload);
    }

    /// <summary>
    /// The keys an untyped Markdown payload has been measured to carry its text under when it lacks
    /// the declared <c>content</c> member. <see cref="MarkdownContent"/> refuses to bind such a payload
    /// (Systemorph/MeshWeaver#4600), so the node stays an untyped <see cref="JsonElement"/> for good.
    /// </summary>
    private static readonly string[] LegacyMarkdownBodyKeys = ["body", "markdown", "text"];

    /// <summary>
    /// Reads the text of a Markdown node whose content arrived UNTYPED — a <see cref="JsonElement"/>
    /// or <see cref="JsonObject"/> written without <c>$type</c> (Systemorph/MeshWeaver#9331). Such a
    /// node read as "not editable text" and EditContent refused it, although its text was right there:
    /// the stored <c>content</c> member, or — for a page created before create refused it — exactly one
    /// of <see cref="LegacyMarkdownBodyKeys"/>. Answers null for any other node type, for a payload
    /// that is not an object, and when no key or more than one legacy key carries a string (which one
    /// is the body would be a guess).
    /// </summary>
    /// <param name="node">The node as read.</param>
    /// <returns>The member that holds the text, the text, and the payload as a mutable object.</returns>
    internal static (string Key, string Text, JsonObject Payload)? UntypedMarkdownSource(MeshNode node)
    {
        if (!string.Equals(node.NodeType, MarkdownNodeType.NodeType, StringComparison.OrdinalIgnoreCase))
            return null;
        // Case-insensitive, like the write-back's binding (UntypedMarkdownReadOptions): a member
        // the binder would accept is found here too, and Remove drops it whatever its casing.
        var raw = node.Content switch
        {
            JsonElement { ValueKind: JsonValueKind.Object } element => element.GetRawText(),
            JsonObject obj => obj.ToJsonString(),
            _ => null
        };
        if (raw is null
            || JsonNode.Parse(raw, UntypedMarkdownNodeOptions) is not JsonObject payload)
            return null;
        if (TextMember(payload, "content") is { } declared)
            return ("content", declared, payload);
        var legacy = LegacyMarkdownBodyKeys
            .SelectMany(key => TextMember(payload, key) is { } text ? [(Key: key, Text: text)] : Array.Empty<(string Key, string Text)>())
            .ToArray();
        return legacy is [var only] ? (only.Key, only.Text, payload) : null;

        static string? TextMember(JsonObject obj, string key)
            => obj.TryGetPropertyValue(key, out var value)
               && value is JsonValue v && v.TryGetValue<string>(out var text)
                ? text
                : null;
    }

    /// <summary>
    /// Types an untyped Markdown payload to <see cref="MarkdownContent"/> with <paramref name="text"/>
    /// as its source: the member that held the text is replaced by the declared <c>content</c>, every
    /// declared member the payload carried (authors, tags, abstract, …) is kept, and anything that
    /// still does not bind falls back to a record holding only the text — the text is what the edit
    /// is about, and it must never be lost to a stray member.
    /// </summary>
    private static MarkdownContent TypeUntypedMarkdown((string Key, string Text, JsonObject Payload) source, string text)
    {
        var payload = source.Payload;
        payload.Remove(source.Key);
        payload.Remove("$type");
        payload["content"] = text;
        try
        {
            return payload.Deserialize<MarkdownContent>(UntypedMarkdownReadOptions)
                   ?? new MarkdownContent { Content = text };
        }
        catch (JsonException)
        {
            return new MarkdownContent { Content = text };
        }
    }

    private static readonly JsonSerializerOptions UntypedMarkdownReadOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The parse options of <see cref="UntypedMarkdownSource"/>: case-insensitive like <see cref="UntypedMarkdownReadOptions"/>. Read-only to the parser, so one instance is shared.</summary>
    private static readonly JsonNodeOptions UntypedMarkdownNodeOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// The pure anchored-edit transition (#1716): extracts the text from the LIVE node, verifies
    /// the anchor there (0 matches ⇒ <see cref="AnchorNotFoundException"/>; several without
    /// <paramref name="replaceAll"/> ⇒ <see cref="AmbiguousAnchorException"/>), replaces
    /// (ordinal), and rebuilds the node — re-rendering the derived markdown artefacts exactly as
    /// before. Designed to run INSIDE <c>GetMeshNodeStream(path).Update(...)</c> so the check and
    /// the replacement see the same state the write applies to; a Conflict re-enqueue re-runs it
    /// against fresh state.
    /// </summary>
    internal static MeshNode ApplyAnchoredEdit(MeshNode live, string oldText, string newText, bool replaceAll)
        => ApplyAnchoredEdit(live, oldText, newText, replaceAll, out _);

    /// <summary>
    /// <see cref="ApplyAnchoredEdit(MeshNode, string, string, bool)"/> with the number of
    /// replacements made, for the caller's success message.
    /// </summary>
    internal static MeshNode ApplyAnchoredEdit(
        MeshNode live, string oldText, string newText, bool replaceAll, out int replacements)
    {
        var text = ExtractEditableText(live)
            ?? throw new InvalidOperationException(
                $"content is {live.Content?.GetType().Name ?? "empty"}, not editable text");
        var newFull = AnchoredReplace(text, oldText, newText, replaceAll, out replacements);
        return live.Content switch
        {
            MarkdownContent md => WithRerenderedMarkdown(live, md, newFull),
            CodeConfiguration code => live with { Content = code with { Code = newFull } },
            Space space => live with { Content = space with { Body = newFull } },
            // An untyped Markdown payload (#9331) is written back TYPED, its text under the declared
            // member — so the edit also repairs the page the portal could not display.
            _ when UntypedMarkdownSource(live) is { } untyped
                => WithRerenderedMarkdown(live, TypeUntypedMarkdown(untyped, newFull), newFull),
            _ when UntypedSpaceBody(live) is { } space
                => live with { Content = WithUntypedSpaceBody(space, newFull) },
            _ => live with { Content = newFull },
        };
    }

    /// <summary>
    /// The ONE anchored text replace (#1716) — shared by <see cref="ApplyAnchoredEdit(MeshNode,
    /// string, string, bool)"/> and <c>CollaborationPlugin.Splice</c> so the uniqueness contract
    /// cannot drift between the two edit surfaces. Throws <see cref="AnchorNotFoundException"/>
    /// on 0 matches and <see cref="AmbiguousAnchorException"/> on an ambiguous match without
    /// <paramref name="replaceAll"/>.
    /// </summary>
    /// <param name="text">The live content to edit.</param>
    /// <param name="oldText">The anchor — the exact text to replace.</param>
    /// <param name="newText">The replacement text.</param>
    /// <param name="replaceAll">When true, every occurrence is replaced instead of refusing an ambiguous match.</param>
    /// <param name="replacements">Receives the number of occurrences actually replaced.</param>
    /// <returns>The edited content.</returns>
    public static string AnchoredReplace(
        string text, string oldText, string newText, bool replaceAll, out int replacements)
    {
        var count = CountOccurrences(text, oldText);
        if (count == 0)
            throw new AnchorNotFoundException(text.Length);
        if (count > 1 && !replaceAll)
            throw new AmbiguousAnchorException(count);
        replacements = count;
        return text.Replace(oldText, newText, StringComparison.Ordinal);
    }

    /// <summary>
    /// Up-front identity validation shared by Create and Update. Returns a descriptive,
    /// actionable error string when the node is missing 'id', 'nodeType', or 'name', or when
    /// the namespace is malformed — or null when the node is sound enough to attempt the write.
    /// Validating BEFORE posting to the mesh turns a routed-to-nowhere grain call (opaque
    /// timeout, silent no-op) into an immediate, specific answer the agent can act on.
    /// </summary>
    private static string? ValidateNodeIdentity(MeshNode node, string operation)
    {
        if (string.IsNullOrWhiteSpace(node.Id))
            // 🚨 "no slashes" was a FALSE rule (#3894): an id may contain '/', and several node
            // families rely on it (every LanguageModel id is the provider's wire id, e.g.
            // "z-ai/glm-5.3"). Say what the id IS — the remainder of the path below the namespace
            // — rather than forbidding a separator the store accepts and the keying depends on.
            return $"Error: cannot {operation}: 'id' is not set. The id is the node's own key below its " +
                   "namespace — usually the final path segment (e.g. \"PricingTool\"), but it MAY contain " +
                   "slashes where that is the node's real key (e.g. \"z-ai/glm-5.3\"). Put the parent path in " +
                   "'namespace' (e.g. \"ACME/Projects\"); the node's path is derived as {namespace}/{id}. " +
                   "When a node already exists, keep its 'id' and 'namespace' EXACTLY as read back — " +
                   "re-splitting a path across the two changes the node's identity and creates a duplicate.";

        if (string.IsNullOrWhiteSpace(node.NodeType))
            return $"Error: cannot {operation} '{node.Path}': 'nodeType' is not set. Every node must declare a nodeType — " +
                   "it is the path of the type definition that gives the node its shape, views, and behaviour " +
                   "(e.g. \"Markdown\", \"Code\", \"Organization\"). Discover available types with " +
                   "Search('nodeType:NodeType partitions:all') and retry with nodeType set." +
                   (operation == "update"
                       ? " If you only meant to change a few fields, use Patch instead — it preserves all fields you don't mention."
                       : "");

        if (string.IsNullOrWhiteSpace(node.Name))
            return $"Error: cannot {operation} '{node.Path}': 'name' is not set. Provide a non-empty, human-readable " +
                   "display name — it is shown as the node's title in the navigator and page heading.";

        var ns = node.Namespace;
        if (!string.IsNullOrEmpty(ns) && (ns.EndsWith('/') || ns.Contains("//")))
            return $"Error: cannot {operation} '{node.Id}': namespace '{ns}' is malformed. The namespace is the parent " +
                   "path, segments separated by single slashes, no trailing slash (e.g. \"ACME/Projects\", \"User/rbuergi\").";

        return null;
    }

    /// <summary>
    /// Normalizes agent-emitted namespace noise the same way <see cref="ResolvePath"/> does for
    /// path arguments: strips a leading '@' / '/' and surrounding whitespace. Models routinely
    /// copy the namespace out of an absolute reference ("@/ACME/Projects") — that intent is
    /// unambiguous, so fix it instead of failing the write.
    ///
    /// <para>🚨 THE NAMESPACE IS NORMALISED; THE ID IS NOT TOUCHED. An id may contain '/', and
    /// re-keying one is DATA LOSS — do not reintroduce a "SanitizeNodeId" here or anywhere else
    /// (issue #3894, the mirror of the adapter's own "THERE IS NO POSITIONAL (namespace, id) SPLIT
    /// OF A PATH" note, issue #2212).</para>
    ///
    /// <para>Until #3894 this pair ran behind a <c>SanitizeNodeId</c> that split a slash-bearing id
    /// at its LAST slash, on the stated premise that "the DB has a CHECK constraint blocking
    /// slashes in id". There is no such constraint — every <c>mesh_nodes</c> DDL declares plain
    /// <c>id TEXT NOT NULL</c>. What the split actually did was re-key the node: the PRIMARY KEY is
    /// <c>(namespace, id)</c> while <c>path</c> is a GENERATED column, and moving a slash across
    /// the two leaves <c>path</c> IDENTICAL while changing the key. Writes upsert
    /// <c>ON CONFLICT (namespace, id)</c>, so the re-keyed write found no conflict and INSERTED a
    /// SECOND row at the same path; reads and deletes address <c>WHERE path = $1</c>, so the read
    /// then resolved an arbitrary one of the two and a delete removed BOTH. That is how
    /// <c>Provider/OpenRouter</c> + <c>z-ai/glm-5.3</c> — a LanguageModel node whose id is the
    /// provider's wire id, like every one of its siblings — was split across two rows and then
    /// vanished from production.</para>
    /// </summary>
    private static MeshNode NormalizeNamespace(MeshNode node)
    {
        var ns = node.Namespace;
        if (string.IsNullOrEmpty(ns))
            return node;

        var normalized = ResolvePath(ns).TrimStart('/');
        // WithNamespace, not `with { Namespace = … }`: MainNode is a STORED default and would keep
        // the un-normalised "@/ACME/Projects/x" while Path became "ACME/Projects/x" (#2939).
        return normalized == ns ? node : node.WithNamespace(normalized);
    }

    /// <summary>
    /// <paramref name="target"/> with the caller's <paramref name="delta"/> applied: only the keys the delta names
    /// change. Pure — it runs again on the live node inside the write.
    ///
    /// <para>🚨 Content is deep-merged (RFC 7396), never replaced wholesale. The delta's <c>content</c> carries ONLY
    /// the keys the caller sent, so deserialising it straight into <see cref="MeshNode.Content"/> would DROP every
    /// field the caller omitted — the 2026-06-13 logo patch (<c>{"content":{"logo":…}}</c>) clobbered
    /// name/description/body exactly this way. The target's content is serialised via the FULL node so the
    /// polymorphic <c>$type</c> discriminator is present. A null member deletes that key; arrays and scalars
    /// replace wholesale.</para>
    /// </summary>
    private MeshNode ApplyDelta(MeshNode target, JsonObject delta)
    {
        var fields = delta.DeepClone().AsObject();
        if (fields["content"] is JsonObject contentPatch
            && (JsonSerializer.SerializeToNode(target, hub.JsonSerializerOptions) as JsonObject)?["content"] is JsonObject current)
            fields["content"] = MergePatch(current, contentPatch);

        var partial = fields.Deserialize<MeshNode>(hub.JsonSerializerOptions)
            ?? new MeshNode(target.Id, target.Namespace);
        return target with
        {
            Name = fields.ContainsKey("name") ? partial.Name : target.Name,
            Description = fields.ContainsKey("description") ? partial.Description : target.Description,
            Icon = fields.ContainsKey("icon") ? partial.Icon : target.Icon,
            Category = fields.ContainsKey("category") ? partial.Category : target.Category,
            Order = fields.ContainsKey("order") ? partial.Order : target.Order,
            Content = fields.ContainsKey("content") ? partial.Content : target.Content,
            PreRenderedHtml = fields.ContainsKey("preRenderedHtml") ? partial.PreRenderedHtml : target.PreRenderedHtml,
            // MainNode is the SCOPE of a grant, not decoration: AccessAssignmentGuard reads
            // it to decide what an _Access node actually confers, and the write boundary
            // re-validates it, so a bad value is refused rather than stored.
            MainNode = fields.ContainsKey("mainNode") ? partial.MainNode : target.MainNode,
        };
    }

    /// <summary>
    /// RFC 7396 JSON Merge Patch: recursively merges <paramref name="patch"/> onto
    /// <paramref name="target"/>. Object members merge recursively; a <c>null</c>
    /// member deletes that key; any non-object (scalar or array) replaces wholesale.
    /// Returns a fresh, detached node — neither argument is mutated, so callers can
    /// keep using <paramref name="target"/>/<paramref name="patch"/> afterwards.
    /// </summary>
    internal static JsonNode? MergePatch(JsonNode? target, JsonNode? patch)
    {
        // Non-object patch (scalar, array, or null literal) replaces the target.
        if (patch is not JsonObject patchObj)
            return patch?.DeepClone();

        var result = target is JsonObject targetObj
            ? (JsonObject)targetObj.DeepClone()
            : new JsonObject();

        foreach (var (key, value) in patchObj)
        {
            if (value is null)
                result.Remove(key);            // RFC 7396: null deletes the member
            else
                result[key] = MergePatch(result[key], value);  // recurse; result[key] is null when absent
        }

        return result;
    }

    /// <summary>
    /// Repairs the two JSON defects model-written tool payloads actually carry, and nothing else:
    /// <list type="number">
    /// <item><b>Missing closers at the END.</b> A payload one or two <c>}</c>/<c>]</c> short
    /// (<c>{"content":{"policy":"None"}</c>) fails <c>System.Text.Json</c> with
    /// <i>"Expected depth to be zero at the end of the JSON payload"</i>. The containers still open
    /// when the text ends — counted OUTSIDE string literals, honouring <c>\"</c> and <c>\\</c>
    /// escapes — are closed in reverse order of opening.</item>
    /// <item><b>Trailing junk after a complete value</b> (a stray fence or a sentence): the longest
    /// prefix ending in a closer that parses.</item>
    /// </list>
    /// <para><b>It never changes what a parseable payload means</b>, and never guesses inside one:
    /// valid JSON is returned untouched; text that ends INSIDE a string (a truncated value), has a
    /// closer of the wrong kind or one too many, is left alone by the closer step. A candidate is
    /// accepted only when it parses; otherwise the ORIGINAL text is returned, so the caller's parse
    /// reports the original error, never one about a repair the caller did not write.</para>
    /// <para>Internal (not private) so the repair rules are measured directly
    /// (<c>RepairJsonTest</c>); every JSON-taking tool body — <c>create</c>, <c>update</c>,
    /// <c>patch</c>, <c>delete</c> — routes its payload through it, whether it arrived over MCP or
    /// as an agent tool call.</para>
    /// </summary>
    internal static string RepairJson(string json)
    {
        if (string.IsNullOrEmpty(json))
            return json;

        if (Parses(json))
            return json;

        var closed = AppendMissingClosers(json);
        if (closed is not null && Parses(closed))
            return closed;

        for (var i = json.Length - 1; i > 0; i--)
        {
            if (json[i] is '}' or ']')
            {
                var candidate = json[..(i + 1)];
                if (Parses(candidate))
                    return candidate;
            }
        }

        return json;
    }

    /// <summary>
    /// Scans <paramref name="json"/> outside string literals and returns it with the closers of the
    /// containers still open at the end appended (innermost first), or <c>null</c> when nothing is
    /// open or the text cannot be balanced by appending alone — it ends inside a string, a closer
    /// does not match its opener, or there are more closers than openers.
    /// </summary>
    private static string? AppendMissingClosers(string json)
    {
        var open = ImmutableStack<char>.Empty;
        var inString = false;
        var escaped = false;

        foreach (var c in json)
        {
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (c == '\\')
                    escaped = true;
                else if (c == '"')
                    inString = false;
                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    open = open.Push('}');
                    break;
                case '[':
                    open = open.Push(']');
                    break;
                case '}' or ']':
                    if (open.IsEmpty || open.Peek() != c)
                        return null;
                    open = open.Pop();
                    break;
            }
        }

        if (inString || open.IsEmpty)
            return null;

        var builder = new System.Text.StringBuilder(json.TrimEnd());
        foreach (var closer in open)
            builder.Append(closer);
        return builder.ToString();
    }

    private static bool Parses(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes raw bytes into a content collection on the node addressed by <paramref name="path"/>.
    /// Transport-agnostic: callers (MCP base64, REST multipart, CLI HTTP) decode at the boundary
    /// and hand off the <paramref name="bytes"/> here.
    ///
    /// <para>Path shape: <c>{nodePath}/{collection}/{filePath}</c> — e.g. <c>Systemorph/content/logo.png</c>
    /// or <c>Doc/Architecture/content/diagrams/flow.svg</c>. The collection must exist on the node
    /// and be <c>IsEditable = true</c>.</para>
    ///
    /// <para>Returns a JSON string <c>{"status":"Uploaded","path":"…","bytes":N}</c> on success, or an
    /// <c>"Error: …"</c> string on any validation/resolution failure (mirrors the other tool methods).</para>
    /// </summary>
    public IObservable<string> Upload(string path, byte[] bytes)
    {
        logger.LogInformation("Upload path={Path} bytes={Bytes}", path, bytes?.Length ?? 0);

        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return("Error: path is required.");
        if (bytes is null || bytes.Length == 0)
            return Observable.Return("Error: content is required.");
        // The one ceiling every transport derives its body limit from (#5135). A transport that
        // admits more than this — the in-process sidecar has no Kestrel limit at all — still meets
        // the same refusal, by name, instead of a size-dependent failure deeper in the save.
        if (bytes.Length > UploadLimits.MaxUploadBytes)
            return Observable.Return(UploadLimits.TooLarge(bytes.Length));

        var resolvedPath = ResolvePath(path).TrimStart('/');
        if (string.IsNullOrWhiteSpace(resolvedPath))
            return Observable.Return("Error: path is required.");

        var pathResolver = hub.ServiceProvider.GetRequiredService<IPathResolver>();
        // 🚨 Captured HERE: the collection lookup below is posted inside the path resolution's
        // continuation, where the ambient identity is the delivering thread's — the owner then
        // decided the [RequiresPermission(Read)] lookup for that identity instead of the caller's
        // (MeshWeaver#6570). The post states the caller explicitly.
        var caller = CaptureCaller();
        return pathResolver.ResolvePath(resolvedPath).SelectMany(resolution =>
        {
            if (resolution == null)
                return Observable.Return(NoMatchingNodeAnswer(resolvedPath));
            if (string.IsNullOrEmpty(resolution.Remainder))
                return Observable.Return("Error: path must include '{collection}/{filePath}' after the node path (e.g. 'Systemorph/content/logo.png').");

            var remainderParts = resolution.Remainder.Split('/');
            if (remainderParts.Length < 2)
                return Observable.Return($"Error: expected '{{collection}}/{{filePath}}' in remainder '{resolution.Remainder}'.");

            var collectionName = remainderParts[0];
            var filePath = string.Join("/", remainderParts.Skip(1));
            if (string.IsNullOrEmpty(Path.GetFileName(filePath)))
                return Observable.Return($"Error: missing filename in path '{filePath}'.");

            var targetAddress = (Address)resolution.Prefix;
            var qualifiedCollectionName = $"{resolution.Prefix}/{collectionName}";

            // 🚨 AN UPLOAD IS A WRITE, so it is authorized as one — Update on the node that owns the
            // collection, the permission every content edit of that node requires. This pre-flight
            // is the EARLY answer (it names the missing permission, and spares staging bytes for a
            // caller who will be refused); the decision that admits the write is the owning hub's
            // gate on the delivery that carries the bytes (SaveUpload, #6585). Asked for the caller
            // captured at entry, fail-closed on every non-granted verdict.
            return AuthorizeUpload(resolution.Prefix, resolvedPath, caller)
                .SelectMany(refusal => refusal is not null
                    ? Observable.Return(refusal)
                    : SaveUpload(resolution, resolvedPath, collectionName, filePath, targetAddress, qualifiedCollectionName, bytes, caller));
        })
        .Catch((Exception ex) =>
        {
            logger.LogWarning(ex, "Upload failed for {Path}", path);
            return Observable.Return($"Error: {UploadFailureMessage(path, bytes.Length, ex)}");
        });
    }

    /// <summary>
    /// The step of <see cref="Upload"/> that timed out. 🚨 The two awaited legs to the owning node are
    /// different facts with different remedies: a LOOKUP that never answered means the node is not
    /// content-enabled (or not reachable) and nothing was written; a WRITE that never answered means
    /// the lookup DID answer — the collection exists and is editable — and the bytes may have landed.
    /// </summary>
    internal enum UploadStep
    {
        /// <summary>The collection-config <c>GetDataRequest</c> to the owning node.</summary>
        CollectionLookup,

        /// <summary>The <c>SaveContentFileRequest</c> that carries the bytes (inline or as a staged handle).</summary>
        Write,
    }

    /// <summary>A <see cref="TimeoutException"/> that knows which <see cref="UploadStep"/> it ended.</summary>
    internal sealed class UploadStepTimeoutException(UploadStep step, TimeoutException inner)
        : TimeoutException(inner.Message, inner)
    {
        /// <summary>The step that timed out.</summary>
        public UploadStep Step { get; } = step;
    }

    /// <summary>Re-raises a timeout of <paramref name="source"/> as one that names <paramref name="step"/>.</summary>
    private static IObservable<T> NamingTimeoutAs<T>(IObservable<T> source, UploadStep step)
        => source.Catch((TimeoutException timeout) => Observable.Throw<T>(
            timeout as UploadStepTimeoutException ?? new UploadStepTimeoutException(step, timeout)));

    /// <summary>
    /// What <see cref="Upload"/> answers for a fault, after <c>Error: </c>. Until 2026-11-14 every
    /// <see cref="TimeoutException"/> read "did not respond to the content-collection lookup in time"
    /// — including a write the owner never answered, which on the control instance sent the
    /// investigation of a 4.9 MB save to a collection the web UI was writing to fine. Pure.
    /// </summary>
    internal static string UploadFailureMessage(string path, int byteCount, Exception ex) => ex switch
    {
        UploadStepTimeoutException { Step: UploadStep.CollectionLookup } =>
            $"the node for '{path}' did not respond to the content-collection lookup in time — "
            + "confirm the path resolves to a content-enabled node (one configured with AddContentCollections). "
            + "Nothing was written.",
        UploadStepTimeoutException { Step: UploadStep.Write } timeout =>
            $"the owning node of '{path}' answered the content-collection lookup (the collection exists and is "
            + $"editable) but did not answer the write of {byteCount:N0} bytes, sent {DescribeTransport(path, byteCount)}, "
            + $"in time ({timeout.Message}). It may or may not have been written; read the target back before saving again.",
        TimeoutException timeout =>
            $"the upload to '{path}' timed out ({timeout.Message}). It may or may not have been written; "
            + "read the target back before saving again.",
        _ => ex.Message,
    };

    /// <summary>How the write carried <paramref name="byteCount"/> bytes — the first thing to know about a stalled one.</summary>
    private static string DescribeTransport(string path, int byteCount)
        => ContentDeliveryBudget.PackagedCost(path, byteCount) <= ContentDeliveryBudget.BudgetBytes
            ? "inline on the write delivery"
            : $"out of band (over one delivery's {ContentDeliveryBudget.BudgetBytes:N0}-byte budget, so the bytes "
              + "were staged in the collection's staging folder and the delivery carried a handle)";

    /// <summary>
    /// The write pre-flight of <see cref="Upload"/>: <c>null</c> when <paramref name="caller"/> holds
    /// Update on <paramref name="nodePath"/>, otherwise the refusal to answer. Asks the same question
    /// as every other write pre-flight (<see cref="CheckUpdateOutcome"/> — the raw fold, re-decided
    /// through the node's access rule on a definitive denial).
    ///
    /// <para>🚨 A caller who may not even READ the node gets the answer an absent path gets — naming
    /// "access denied" there would tell them a node exists at that path. A reader who lacks Update
    /// already knows the node exists, so they are told which permission is missing.</para>
    /// </summary>
    private IObservable<string?> AuthorizeUpload(string nodePath, string resolvedPath, AccessContext caller) =>
        CheckUpdateOutcome(nodePath, "Upload", caller)
            .SelectMany(outcome =>
            {
                if (outcome.IsGranted)
                    return Observable.Return<string?>(null);
                if (outcome.IsUndetermined)
                    return Observable.Return<string?>(
                        $"Error: uploading to {nodePath}: the permission check did not complete "
                        + $"({outcome.UndeterminedReason}). Nothing was written; retry.");
                return hub.CheckPermissionOutcome(nodePath, UserIdOf(caller), MeshWeaver.Mesh.Security.Permission.Read)
                    .Take(1)
                    .Timeout(TimeSpan.FromSeconds(10))
                    .Catch((Exception _) => Observable.Return(MeshWeaver.Mesh.Security.PermissionCheckOutcome.Denied))
                    .Select(read => read.IsGranted
                        ? (string?)$"Error: Access denied: user '{UserIdOf(caller)}' lacks Update permission on "
                            + $"'{nodePath}'. Nothing was written."
                        : NoMatchingNodeAnswer(resolvedPath));
            });

    /// <summary>The answer <see cref="Upload"/> and <see cref="ContentList"/> give for a path that
    /// resolves to no node — and, identically, for one the caller may not read.</summary>
    private static string NoMatchingNodeAnswer(string resolvedPath)
        => $"Error: no matching node for path '{resolvedPath}'";

    /// <summary>
    /// The write half of <see cref="Upload"/>: looks the collection up on the owning node hub and
    /// posts the bytes to THAT hub, which decides Update for the caller and writes them. Reached only
    /// after <see cref="AuthorizeUpload"/> granted, but not admitted by it (#6585).
    /// </summary>
    private IObservable<string> SaveUpload(
        AddressResolution resolution, string resolvedPath, string collectionName, string filePath,
        Address targetAddress, string qualifiedCollectionName, byte[] bytes, AccessContext caller)
    {
            // Ask the owning node hub for its collection config — exact same mechanism
            // the static GET endpoint uses (see BlazorHostingExtensions.ResolveStatic).
            // 🚨 .Timeout is mandatory: HandleCollectionConfigRequest is registered ONLY by
            // AddContentCollections(). A target node hub WITHOUT it never answers this
            // GetDataRequest, so an un-timed Take(1) hangs FOREVER — and since the MCP/REST
            // boundary does ops.Upload(...).FirstAsync().ToTask(), that wedges the calling
            // request (the 2026-06-14 prod upload wedge). On timeout the TimeoutException
            // falls through to the .Catch below and surfaces as a clean "Error: …" string.
            // 🚨 ISSUED OFF THE ROUTER (#1140) — see ReadHub. The read runs on the TARGET node hub;
            // this hub is only the reply mailbox, so it is the read seam, not the write one.
            return NamingTimeoutAs(ReadHub.Observe(
                    new GetDataRequest(new ContentCollectionReference([collectionName])),
                    o => o.WithTarget(targetAddress).WithAccessContext(caller))
                    .Take(1)
                    .Timeout(TimeSpan.FromSeconds(30)), UploadStep.CollectionLookup)
                .Select(collectionResponse =>
                {
                    // Deserialize via the hub's JSON options so the naming policy (camelCase)
                    // and all fields — including IsEditable — round-trip correctly. The
                    // ContentCollectionConfig bools default to false (matching bool's
                    // type-default) so writable / visible callsites must set them
                    // explicitly; that keeps WhenWritingDefault from silently dropping
                    // meaningful state across the wire.
                    IReadOnlyCollection<ContentCollectionConfig>? configs = collectionResponse?.Message switch
                    {
                        GetDataResponse { Data: JsonElement je } =>
                            JsonSerializer.Deserialize<ContentCollectionConfig[]>(je, hub.JsonSerializerOptions),
                        GetDataResponse { Data: IReadOnlyCollection<ContentCollectionConfig> direct } => direct,
                        _ => null
                    };
                    var sourceConfig = configs?.FirstOrDefault(c => c.Name == collectionName);
                    if (sourceConfig == null) return (Config: (ContentCollectionConfig?)null, Owner: resolution.Prefix);
                    // The node the collection BELONGS to — an inherited Space collection reports the
                    // Space, whose folders the listing paths are relative to (MeshWeaver#9602).
                    return (Config: sourceConfig.Borrowed(qualifiedCollectionName, targetAddress),
                        Owner: sourceConfig.Address?.ToString() ?? resolution.Prefix);
                })
                .SelectMany(resolved =>
                {
                    var (collectionConfig, collectionOwner) = resolved;
                    if (collectionConfig == null)
                        return Observable.Return($"Error: collection '{collectionName}' not found on '{resolution.Prefix}'.");
                    if (!collectionConfig.IsEditable)
                        return Observable.Return($"Error: collection '{collectionName}' on '{resolution.Prefix}' is read-only.");

                    var contentService = hub.ServiceProvider.GetService<IContentService>();
                    if (contentService == null)
                        return Observable.Return("Error: content service not configured on the hub.");

                    // 🚨 MeshWeaver#9602: a folder that names a node is THAT node's content. Update on the
                    // collection's owner does not license writing into a child the caller may not edit (or
                    // not even read) — every node the file's folders name must grant Update too. A folder
                    // that names no node inherits the owner's grants, which the pre-flight already decided.
                    return NodeFolderAccess.MayWrite(hub, collectionOwner, filePath, NodeFolderAccess.ViewerOf(hub, caller))
                        .SelectMany(mayWrite => mayWrite
                            ? WriteUpload(resolution, collectionName, filePath, collectionConfig, contentService, resolvedPath, bytes, caller)
                            : Observable.Return(
                                $"Error: Access denied: the folder of '{filePath}' in collection '{collectionName}' on "
                                + $"'{resolution.Prefix}' is not writable for you. Nothing was written."));
                });
    }

    /// <summary>The committing half of <see cref="SaveUpload"/>, reached once every gate admitted the write.</summary>
    private IObservable<string> WriteUpload(
        AddressResolution resolution, string collectionName, string filePath, ContentCollectionConfig collectionConfig,
        IContentService contentService, string resolvedPath, byte[] bytes, AccessContext caller)
    {
        // Registered on this hub under the qualified name for the readers that follow the upload —
        // this hub never WRITES through it.
        contentService.AddConfiguration(collectionConfig);
        // 🚨 THE WRITE IS DECIDED WHERE IT IS COMMITTED (#6585). The bytes go to the
        // OWNING node's hub as the caller, and that hub's inbound gate evaluates Update
        // for the caller on the delivery that carries them — the gate every node write
        // passes. AuthorizeUpload above is an early answer only: a grant revoked after
        // it is refused here, and no path can store bytes without passing the owner.
        // A timeout from here on is the WRITE's, never the lookup's — the lookup has answered.
        return NamingTimeoutAs(hub.SaveContentFile(resolution.Prefix)
                .To(collectionName, filePath)
                .WithAccessContext(caller)
                .Post(bytes), UploadStep.Write)
            .Catch((DeliveryFailureException refused) =>
                refused.Failure?.ErrorType == ErrorType.Unauthorized
                    ? OwnerRefusal(resolution.Prefix, resolvedPath, caller)
                        .Select(message => ImportContentResponse.Fail(message))
                    : Observable.Throw<ImportContentResponse>(refused))
            .Select(answer =>
            {
                if (!answer.Success)
                    return answer.Error!.StartsWith("Error:", StringComparison.Ordinal)
                        ? answer.Error
                        : $"Error: {answer.Error}";

                // No post-upload raise here: the OWNING hub announces the committed write to the
                // content observers itself (SaveContentFile → ContentCollection.AnnounceWritten), for
                // every writer of the verb alike. Raising it again from this caller indexed the same
                // file twice (MeshWeaver.Plugins#7873).

                return ToolAnswerJson.Serialize(new
                {
                    status = "Uploaded",
                    path = $"{resolution.Prefix}/{collectionName}/{filePath}",
                    bytes = bytes.Length,
                }, hub.JsonSerializerOptions);
            });
    }

    /// <summary>
    /// The answer for a write the OWNING hub's gate refused (#6585) — the caller's grant was revoked
    /// after <see cref="AuthorizeUpload"/> admitted it, or it never held one. Re-asked for the caller
    /// now, so it reads exactly as the pre-flight's refusal would (a non-reader gets the absent-path
    /// answer); should the re-ask grant (the grant came back), the refusal still stands, named plainly.
    /// </summary>
    private IObservable<string> OwnerRefusal(string nodePath, string resolvedPath, AccessContext caller)
        => AuthorizeUpload(nodePath, resolvedPath, caller)
            .Select(refusal => refusal
                ?? $"Error: Access denied: the write to '{nodePath}' was refused by the node. Nothing was written.");

    /// <summary>
    /// Lists a content collection directory — the read half of the file browser. Path shape is
    /// <c>{node}/{collection}[/{dir}]</c> (e.g. <c>Systemorph/content</c> or
    /// <c>Systemorph/content/images</c>). Mirrors <see cref="Upload"/>'s resolve → collection-config →
    /// IoPool flow, then enumerates <c>GetCollectionItems</c>. Returns JSON
    /// <c>{ collection, path, editable, items: [{ kind, name, path, itemCount?, lastModified? }] }</c>
    /// or a descriptive <c>Error: …</c> string.
    /// </summary>
    public IObservable<string> ContentList(string path)
    {
        logger.LogInformation("ContentList path={Path}", path);
        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return("Error: path is required.");
        var resolvedPath = ResolvePath(path).TrimStart('/');
        if (string.IsNullOrWhiteSpace(resolvedPath))
            return Observable.Return("Error: path is required.");

        var pathResolver = hub.ServiceProvider.GetRequiredService<IPathResolver>();
        // 🚨 Captured HERE: the collection lookup below is posted inside the path resolution's
        // continuation, where the ambient identity is the delivering thread's — the owner then
        // decided the [RequiresPermission(Read)] lookup for that identity instead of the caller's
        // (MeshWeaver#6570). The post states the caller explicitly.
        var caller = CaptureCaller();
        return pathResolver.ResolvePath(resolvedPath).SelectMany(resolution =>
        {
            if (resolution == null)
                return Observable.Return(NoMatchingNodeAnswer(resolvedPath));
            if (string.IsNullOrEmpty(resolution.Remainder))
                return Observable.Return("Error: path must include '{collection}[/{dir}]' after the node path (e.g. 'Systemorph/content').");

            var remainderParts = resolution.Remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var collectionName = remainderParts[0];
            var dirParts = remainderParts.Skip(1).ToArray();
            // The FileSystem provider resolves the listing dir with an unguarded Path.Combine(basePath, dir),
            // so a '..' (or a backslash-embedded) segment would traverse OUTSIDE the collection scope. Reject
            // traversal at the boundary — the listing contract is strictly "within this collection".
            if (dirParts.Any(p => p is "." or ".." || p.Contains('\\') || p.Contains("..")))
                return Observable.Return("Error: the directory path must not contain '.', '..', or backslash segments.");
            var dir = string.Join("/", dirParts);
            var qualifiedCollectionName = $"{resolution.Prefix}/{collectionName}";

            return CollectionConfigOf(resolution.Prefix, collectionName, caller)
                .SelectMany(resolved =>
                {
                    var (_, collectionConfig, collectionOwner) = resolved;
                    if (collectionConfig == null)
                        return Observable.Return($"Error: collection '{collectionName}' not found on '{resolution.Prefix}'.");

                    var contentService = hub.ServiceProvider.GetService<IContentService>();
                    if (contentService == null)
                        return Observable.Return("Error: content service not configured on the hub.");

                    contentService.AddConfiguration(collectionConfig);
                    // Pure composition — the listing leaf runs on the collection's own IIoPool.
                    return contentService.GetCollection(qualifiedCollectionName)
                        .SelectMany(collection =>
                        {
                            if (collection == null)
                                return Observable.Return($"Error: failed to initialize collection '{qualifiedCollectionName}'.");
                            // 🚨 The staging folder is framework state, never content (#6585): an
                            // oversized upload's bytes sit there BEFORE the owner has decided Update
                            // for them. It is never listed, and listing it answers like an absent folder.
                            if (ContentStaging.IsStagingPath(dir))
                                return Observable.Return($"Error: Folder not found: {dir}");

                            // 🚨 MeshWeaver#9602: a folder named after a node the caller may not read is
                            // not listed, and listing INSIDE one answers like an absent folder — the
                            // owner's Read decides only the folders that are not nodes.
                            var viewer = NodeFolderAccess.ViewerOf(hub, caller);
                            return NodeFolderAccess.IsReadable(hub, collectionOwner, dir, viewer)
                                .SelectMany(readable => !readable
                                    ? Observable.Return($"Error: Folder not found: {dir}")
                                    : collection.GetCollectionItems(dir)
                                .Where(item => !ContentStaging.IsStagingPath(item.Path?.TrimStart('/')))
                                .ToList()
                                .SelectMany(listed => NodeFolderAccess.Filter(hub, collectionOwner,
                                    listed.ToList(), item => item.Path, viewer, item => item is FileItem))
                                .SelectMany(listed => listed)
                                .Select(item => item switch
                                {
                                    FolderItem f => (object)new { kind = "folder", name = f.Name, path = f.Path, itemCount = f.ItemCount },
                                    FileItem fi => new { kind = "file", name = fi.Name, path = fi.Path, lastModified = fi.LastModified },
                                    _ => new { kind = "unknown", name = item.Name, path = item.Path },
                                })
                                .ToArray()
                                .Select(items => ToolAnswerJson.Serialize(new
                                {
                                    collection = qualifiedCollectionName,
                                    path = dir,
                                    editable = collectionConfig.IsEditable,
                                    items,
                                }, hub.JsonSerializerOptions)));
                        });
                });
        })
        .Catch((Exception ex) =>
        {
            // 🚨 A REFUSED lookup answers exactly what an absent path answers: "access denied"
            // naming the path would tell a caller who may not read it that a node exists there.
            if (IsAccessDenial(ex))
            {
                logger.LogInformation("ContentList DENIED for {Path} — answered as absent", resolvedPath);
                return Observable.Return(NoMatchingNodeAnswer(resolvedPath));
            }
            logger.LogWarning(ex, "ContentList failed for {Path}", path);
            var message = ex is TimeoutException
                ? "the node did not respond to the content-collection lookup in time — confirm the path resolves to a content-enabled node."
                : ex.Message;
            return Observable.Return($"Error: {message}");
        });
    }

    /// <summary>
    /// The configuration of <paramref name="nodePath"/>'s collection <paramref name="collectionName"/>, as that
    /// node answers it, named for use from here (<c>{node}/{collection}</c>). <c>Answered</c> tells "the node has
    /// no such collection" (true, no config) from a reply that settles nothing.
    /// </summary>
    private IObservable<(bool Answered, ContentCollectionConfig? Config, string Owner)> CollectionConfigOf(
        string nodePath, string collectionName, AccessContext caller) =>
        // Same collection-config lookup the static GET endpoint + Upload use — .Timeout is
        // mandatory (a node hub without AddContentCollections never answers this).
        // 🚨 ISSUED OFF THE ROUTER (#1140) — see ReadHub.
        ReadHub.Observe(
            new GetDataRequest(new ContentCollectionReference([collectionName])),
            o => o.WithTarget((Address)nodePath).WithAccessContext(caller))
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(30))
            .Select(collectionResponse =>
            {
                IReadOnlyCollection<ContentCollectionConfig>? configs = collectionResponse?.Message switch
                {
                    GetDataResponse { Data: JsonElement je } =>
                        JsonSerializer.Deserialize<ContentCollectionConfig[]>(je, hub.JsonSerializerOptions),
                    GetDataResponse { Data: IReadOnlyCollection<ContentCollectionConfig> direct } => direct,
                    _ => null
                };
                var sourceConfig = configs?.FirstOrDefault(c => c.Name == collectionName);
                // The node the collection BELONGS to — an inherited Space collection reports the
                // Space, whose folders the listing paths are relative to (MeshWeaver#9602).
                return (
                    Answered: configs is not null,
                    Config: sourceConfig?.Borrowed($"{nodePath}/{collectionName}", (Address)nodePath),
                    Owner: sourceConfig?.Address?.ToString() ?? nodePath);
            });

    /// <summary>
    /// Deletes one or more nodes (and their descendants) given a JSON array of path strings.
    /// </summary>
    /// <param name="paths">A JSON array of node paths to delete.</param>
    /// <returns>A cold observable emitting the per-path deletion result or a descriptive error string.</returns>
    public IObservable<string> Delete(string paths)
    {
        logger.LogInformation("Delete called");

        return Observable.Defer(() =>
        {
            List<string>? pathList;
            try
            {
                pathList = JsonSerializer.Deserialize<List<string>>(RepairJson(paths), hub.JsonSerializerOptions);
            }
            catch (JsonException ex)
            {
                return Observable.Return($"Invalid JSON: {ex.Message}");
            }

            if (pathList == null || pathList.Count == 0)
                return Observable.Return("No paths provided.");

            // Captured HERE, on the caller's thread: the content-file fallback posts from a
            // continuation, where the ambient identity is the delivering thread's (MeshWeaver#6570).
            var caller = CaptureCaller();
            var perPath = ImmutableList<IObservable<string>>.Empty;
            foreach (var rawPath in pathList)
            {
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    perPath = perPath.Add(Observable.Return("Error: deleting: empty path"));
                    continue;
                }

                string resolvedPath;
                try
                {
                    resolvedPath = ResolvePath(rawPath);
                }
                catch (Exception ex)
                {
                    perPath = perPath.Add(Observable.Return($"Error: deleting '{rawPath}': {ex.Message}"));
                    continue;
                }

                var capturedPath = resolvedPath;
                perPath = perPath.Add(
                    mesh.DeleteNode(capturedPath)
                        // 🚨 READ THE VALUE — `false` means the node was ALREADY gone and this call
                        // removed nothing (#4668). Deleting what is already absent is a success (the
                        // verb's postcondition holds either way), but reporting it as "Deleted:" would
                        // tell an agent that a path it mistyped had been cleaned up. The honest line
                        // is what lets the caller tell a completed delete from a no-op.
                        // 🚨 No node is not yet "absent": the path may name a FILE of a node's content
                        // collection ({node}/{collection}/{file}), which is not a node. Until
                        // MeshWeaver#9394 such a file was reported "already absent" while it stayed,
                        // so an agent's clean-up left duplicates behind and believed it had removed them.
                        .SelectMany(removed => removed
                            ? Observable.Return($"Deleted: {capturedPath}")
                            : DeleteContentPath(capturedPath, caller)
                                .Select(answer => answer
                                    ?? $"Nothing to delete at {capturedPath}: it was already absent."))
                        .Catch((Exception ex) =>
                        {
                            logger.LogWarning(ex, "Error deleting {Path}", capturedPath);
                            return Observable.Return(DeleteErrorLine(capturedPath, ex));
                        }));
            }

            return perPath
                .ToObservable()
                .Concat()
                .ToList()
                .Select(lines => string.Join("\n", lines));
        });
    }

    /// <summary>
    /// The content-file half of <see cref="Delete(string)"/>, asked only once no NODE was at
    /// <paramref name="path"/>: when the path resolves to <c>{node}/{collection}/{file-or-folder}</c>,
    /// the delete is posted to the OWNING node as <see cref="DeleteContentRequest"/>, whose gate decides
    /// Delete for <paramref name="caller"/>. Emits the answer line, or <c>null</c> when there was
    /// nothing there either (the caller then reports the path absent).
    /// </summary>
    private IObservable<string?> DeleteContentPath(string path, AccessContext caller)
    {
        var pathResolver = hub.ServiceProvider.GetService<IPathResolver>();
        if (pathResolver is null)
            return Observable.Return<string?>(null);
        return pathResolver.ResolvePath(path.TrimStart('/')).SelectMany(resolution =>
        {
            var parts = ContentDeleteTarget(resolution?.Remainder);
            if (resolution is null || parts is null)
                return Observable.Return<string?>(null);
            var (collection, filePath) = parts.Value;
            var target = $"{resolution.Prefix}/{collection}/{filePath}";
            // 🚨 Issued OFF THE ROUTER, as the caller, like Upload's write (#1140, #6585). The timeout
            // is mandatory: a node hub without content collections never answers.
            return hub.NodeOperationIssuingHub()
                .Observe(new DeleteContentRequest(collection, filePath),
                    o => o.WithTarget((Address)resolution.Prefix).WithAccessContext(caller))
                .Select(d => d.Message)
                .Take(1)
                .Timeout(ContentDeleteTimeout)
                .Select(answer => answer switch
                {
                    DeleteContentResponse { Success: true, ItemsDeleted: > 0 } => $"Deleted content: {target}",
                    DeleteContentResponse { Success: true } => null,
                    DeleteContentResponse failed => $"Error: deleting '{target}': {failed.Error}",
                    _ => null,
                })
                .Catch((Exception ex) => ex switch
                {
                    // No content collections on that node: no handler answers, so nothing was there.
                    DeliveryFailureException { Failure.ErrorType: not ErrorType.Unauthorized } => Observable.Return<string?>(null),
                    // An owner without content collections never answers a content request: there is
                    // no file there to delete, so the path reads as absent — and the wait is logged.
                    TimeoutException => Observable.Return<string?>(null)
                        .Do(_ => logger.LogInformation(
                            "Delete: {Prefix} did not answer a content delete of {Target} in time; reported absent",
                            resolution.Prefix, target)),
                    // 🚨 A refusal names the node only to a caller who may READ it; to anyone else
                    // the path answers exactly as an absent one does (as Upload's refusal does).
                    _ when IsAccessDenial(ex) => hub.CheckPermissionOutcome(resolution.Prefix, UserIdOf(caller), MeshWeaver.Mesh.Security.Permission.Read)
                        .Take(1)
                        .Timeout(TimeSpan.FromSeconds(10))
                        .Catch((Exception _) => Observable.Return(MeshWeaver.Mesh.Security.PermissionCheckOutcome.Denied))
                        .Select(read => read.IsGranted
                            ? DeleteErrorLine(target, ex as UnauthorizedAccessException
                                ?? new UnauthorizedAccessException($"user '{UserIdOf(caller)}' lacks Delete permission on '{resolution.Prefix}'", ex))
                            : null),
                    _ => Observable.Return<string?>($"Error: deleting '{target}': {ex.Message}"),
                });
        });
    }

    /// <summary>How long the owner of a non-node path gets to answer a content delete.</summary>
    private static readonly TimeSpan ContentDeleteTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The collection and the path within it that a resolution remainder names for a content
    /// delete — <c>{collection}/{path}</c> with a non-empty path — or <c>null</c>. Pure.
    /// </summary>
    internal static (string Collection, string Path)? ContentDeleteTarget(string? remainder)
    {
        if (string.IsNullOrWhiteSpace(remainder))
            return null;
        var parts = remainder.Trim('/').Split('/', 2);
        if (parts.Length < 2 || parts[0].Length == 0 || string.IsNullOrWhiteSpace(parts[1].Trim('/')))
            return null;
        return (parts[0], parts[1].Trim('/'));
    }

    /// <summary>
    /// One per-path failure line for <see cref="Delete(string)"/>. A REFUSED delete is not a broken
    /// one: agent identities routinely hold no Delete on shared or system-synced spaces, and the
    /// server is the authority. So the line tells the agent what to do instead of inviting a retry:
    /// present the user with the node's Delete page URL, where they review the node (and its
    /// descendant count) and confirm under their OWN identity. Pure — pinned in unit tests.
    /// </summary>
    /// <param name="path">The resolved path whose delete failed.</param>
    /// <param name="ex">The failure.</param>
    /// <returns>The result line for this path.</returns>
    internal static string DeleteErrorLine(string path, Exception ex) =>
        ex is UnauthorizedAccessException
            ? $"Refused deleting {path}: {ex.Message}. The current identity does not hold Delete here — " +
              "do not retry. Present the user with this link so they can review and delete it themselves " +
              $"in the GUI, under their own identity: /{path}/Delete " +
              "(a whole query result set can be offered the same way: /{anchorPath}/Delete?q=<url-encoded mesh query>, " +
              "multiple queries newline-separated inside the one encoded parameter)."
            : $"Error: deleting {path}: {ex.Message}";

    /// <summary>
    /// Builds the standard "content is null" rejection message for Update/Patch,
    /// embedding the JSON schema for the node's content type when available so the
    /// agent can fill content correctly on the next call. Reactive: schema lookup
    /// may need a workspace round-trip for dynamic NodeTypes.
    /// </summary>
    internal IObservable<string> BuildNullContentError(string path, string nodeType)
    {
        var msg = $"Error: cannot write {path}: 'content' is null. " +
                  "Fetch the node first with Get, modify the returned content in-place, " +
                  "and resend the complete node. Never send null content.";
        return GetContentSchema(nodeType)
            .Select(schema => schema != null
                ? msg + $" Expected content schema for NodeType '{nodeType}': {schema}"
                : msg);
    }

    /// <summary>
    /// Runs schema validation for <paramref name="meshNode"/> and, when invalid,
    /// appends the expected JSON schema to the error so the agent can recover.
    /// Emits null when content is valid (or when no schema is available).
    /// </summary>
    /// <remarks>
    /// Validation and the recovery schema are read off the SAME probe hub. They want the same
    /// <see cref="ITypeDefinition"/>, so resolving twice meant building — and immediately tearing
    /// down — two full hubs for one failed agent write.
    /// </remarks>
    internal IObservable<string?> ValidateContentWithSchema(MeshNode meshNode)
        => ValidateContentWithSchema(meshNode, createdContent: null);

    /// <summary>
    /// <see cref="ValidateContentWithSchema(MeshNode)"/>, plus — when
    /// <paramref name="createdContent"/> is given, i.e. on CREATE — the two checks that need the
    /// bound content type, which only the probe hub knows for an in-mesh NodeType (see
    /// <see cref="ValidateCreatedContent"/>).
    /// </summary>
    private IObservable<string?> ValidateContentWithSchema(MeshNode meshNode, JsonObject? createdContent)
    {
        if (string.IsNullOrEmpty(meshNode.NodeType))
            return Observable.Return<string?>(null);

        return ReadFromContentType(
            meshNode.NodeType!,
            TransientProbeAddresses.SchemaValidationProbePrefix,
            (probeHub, contentType, exact) =>
            {
                // ValidateAgainst keeps its historical reach — only a type registered under the
                // NodeType's own name (see ReadFromContentType) — so this change does not start
                // refusing, on Update and Patch, the partial-content shapes the write boundary
                // deliberately admits (#4648). The create-only checks use the bound type however
                // it was resolved.
                var validationError = (createdContent is null
                        ? null
                        : ValidateCreatedContent(meshNode, createdContent, contentType, probeHub))
                    ?? (exact ? ValidateAgainst(meshNode, contentType) : null);
                if (validationError == null)
                    return null;
                // A schema is a NICE-TO-HAVE on top of the error the agent must see: never let a
                // schema-generation failure swallow the validation error itself.
                try
                {
                    return validationError
                        + $" Expected content schema for NodeType '{meshNode.NodeType}': "
                        + GenerateSchema(probeHub, contentType);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex,
                        "Schema retrieval skipped for NodeType {NodeType}", meshNode.NodeType);
                    return validationError;
                }
            },
            "Schema validation");
    }

    /// <summary>
    /// Resolves the HubConfiguration delegate for <paramref name="nodeType"/>:
    /// fast path — static NodeType registered via <c>AddMeshNodes</c> in
    /// <c>meshConfiguration.Nodes</c>; slow path — read the NodeType MeshNode
    /// via <c>workspace.GetMeshNodeStream</c> and recover the delegate from the
    /// already-cached DLL via
    /// <see cref="IMeshNodeCompilationService.GetConfigurationsFromExistingAssembly"/>.
    /// Single emission; emits null when neither path can produce a delegate.
    /// </summary>
    private IObservable<Func<MessageHubConfiguration, MessageHubConfiguration>?>
        ResolveHubConfigForSchema(string nodeType)
    {
        var staticNode = hub.ServiceProvider.FindStaticNode(nodeType);
        if (staticNode is { HubConfiguration: { } cfg })
        {
            return Observable.Return<Func<MessageHubConfiguration, MessageHubConfiguration>?>(cfg);
        }

        var compilationService = hub.ServiceProvider.GetService<IMeshNodeCompilationService>();
        if (compilationService == null)
            return Observable.Return<Func<MessageHubConfiguration, MessageHubConfiguration>?>(null);

        return hub.GetWorkspace().GetMeshNodeStream(nodeType)
            // 🚨 ContentAs in the FILTER, not only below it. A NodeType node whose Content
            // arrived un-materialized — the per-node hub's TypeRegistry lacked the $type, which is
            // the ordinary shape on a cross-hub sync stream — IS a NodeType node, and
            // `is NodeTypeDefinition` answers "no" for it. Such a node was filtered out here, so
            // the stream never emitted, the read hung out its whole 5 s budget, and the schema
            // then reported no configuration for a type that has one. A ContentAs further down
            // could never have rescued that: nothing reached it.
            //
            // 🚨 A SETTLED record decides at once — Error included (#6635). The wait exists for a
            // compile still in flight (Pending / Compiling / Unknown), which may yet publish a
            // build. A record at Error has finished: its compile failed and nothing more is coming
            // on this stream, so waiting for Ok burned the whole 5 s on every MCP write to an
            // instance of that type (measured: two writes landing at exactly +5.008 s). And a failed
            // compile leaves the LAST GOOD BUILD named on the record (LatestAssemblyPath /
            // LatestAssemblyMvid) — the build every activation of the type keeps binding until a
            // newer one exists (Doc/Architecture/StaleStateUntilRecycle) — so the schema is read
            // from that build, the same bytes the type's instances are running. Error with no build
            // named answers "no configuration" immediately.
            .Where(n => n.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions) is { } d
                        && (d.CompilationStatus == CompilationStatus.Error
                            || (d.CompilationStatus == CompilationStatus.Ok && NamesABuild(d))))
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(5))
            .SelectMany(node =>
            {
                // Re-read rather than carry the filter's value: the predicate above ran on an
                // earlier emission of the same stream in principle, and ContentAs is the only
                // reading of Content this method makes.
                var def = node.ContentAs<NodeTypeDefinition>(hub.JsonSerializerOptions);
                if (def is null || !NamesABuild(def))
                    return Observable.Return<NodeCompilationResult?>(null);
                // 🚨 ADOPT-TIME IDENTITY GATE (#3472). One of the six load paths that gated on
                // CompilationStatus == Ok alone. Ok is a claim SCOPED to CompiledFrameworkVersion,
                // and reading only the verdict is what let two CRM types report green through a
                // two-and-a-half-hour outage. Refusing answers as a store miss does — no hub
                // configuration, so the schema falls back to the node's own registrations.
                // The REPORT is classified, not the verdict (#5066): Error only where nothing
                // heals it (Modules:RequirePrebuilt), and once per (type, record identity) — this
                // probe runs on every schema read, and at Error per probe one unconverged roll
                // wrote 507 identical incident-grade lines an hour on one pod.
                if (NodeTypeBuildIdentity.Refuses(def))
                {
                    hub.ServiceProvider.GetRequiredService<NodeTypeAdoptionRefusalLog>().Report(
                        logger, "SchemaProbe", node!.Path, def,
                        "No hub configuration is recovered from those bytes for the schema probe.");
                    return Observable.Return<NodeCompilationResult?>(null);
                }
                var version = def.LastCompiledVersion ?? node.Version;
                var store = string.Equals(def.LatestAssemblyCollection, FrameworkAssemblyStore.CollectionName, StringComparison.Ordinal)
                    ? (IAssemblyStore)FrameworkAssemblyStore.Instance
                    : hub.ServiceProvider.GetService<IAssemblyStore>() ?? NullAssemblyStore.Instance;
                // 🚨 Both leaves are blocking file I/O — the store probes its directory when
                // SUBSCRIBED, and the load reads and reflection-scans the assembly when CALLED — so
                // both run on the file-system pool, never on this stream's signalling thread, which
                // can be a hub's scheduler (the DynamicContentTypeRegistrar shape).
                var pool = hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.FileSystem)
                           ?? IoPool.Unbounded;
                return pool.InvokeObservable(_ => store.TryGetBuildPath(node.Path, version, def.LatestAssemblyPath, def.LatestAssemblyMvid).Take(1))
                    .SelectMany(localPath => string.IsNullOrEmpty(localPath)
                        ? Observable.Return<NodeCompilationResult?>(null)
                        // atomic-blocking-leaf: one assembly load of one local file, a single call
                        : pool.InvokeBlocking(_ => compilationService.GetConfigurationsFromExistingAssembly(localPath!, nodeType))
                            .SelectMany(load => load.Take(1)));
            })
            .Select(result =>
            {
                var matching = result?.NodeTypeConfigurations
                    .FirstOrDefault(c => string.Equals(c.NodeType, nodeType, StringComparison.OrdinalIgnoreCase))
                    ?? result?.NodeTypeConfigurations.FirstOrDefault();
                return matching?.HubConfiguration;
            })
            .Catch<Func<MessageHubConfiguration, MessageHubConfiguration>?, Exception>(_ =>
                Observable.Return<Func<MessageHubConfiguration, MessageHubConfiguration>?>(null));

        static bool NamesABuild(NodeTypeDefinition d)
            => !string.IsNullOrEmpty(d.LatestAssemblyCollection) && !string.IsNullOrEmpty(d.LatestAssemblyPath);
    }

    /// <summary>
    /// Applies <paramref name="nodeType"/>'s hub configuration to a SHORT-LIVED PROBE HUB,
    /// resolves the content type registered under <paramref name="nodeType"/>, and hands the
    /// probe hub + type definition to <paramref name="read"/>. Emits null when the NodeType has
    /// no configuration, no registered content type, or the read throws.
    ///
    /// <para>🚨 The probe hub is created <see cref="MeshDataSourceExtensions.AsTransientNodeProbe"/>,
    /// so it gets the data context (which carries the type registrations this method reads) but
    /// NOT the per-node control plane — no own-node subscription, no persistence sampler, no
    /// compile / release-request / sources watcher, no compile-state mirror. Those exist to serve a
    /// node for months; on a hub that lives microseconds they only opened <c>sync/</c> sub-hubs and
    /// then faulted as the hub was disposed out from under them, which is where this path's entire
    /// production log volume came from (~22 error lines per probe, none actionable).</para>
    ///
    /// <para>This is also the ONE place a probe hub is built, so a caller that needs both the
    /// validation result and the schema (see <see cref="ValidateContentWithSchema(MeshNode)"/>) pays for one
    /// probe, not two.</para>
    /// </summary>
    /// <param name="nodeType">NodeType path whose content type is being resolved.</param>
    /// <param name="addressPrefix">Address prefix for the probe hub, INCLUDING its trailing
    /// slash — always one of the <see cref="TransientProbeAddresses"/> constants, never a literal.
    /// Kept distinct per call site so a log line still names which path created it, and taken from
    /// the shared constants so <see cref="TransientProbeAddresses.IsProbeAddress"/> stays
    /// exhaustive: a probe minted under a prefix the predicate does not know is a probe whose
    /// own-address reads are gated and routed like a real node's (#2894).</param>
    /// <param name="read">Reads the answer off the probe hub, given the content type and whether it
    /// was resolved by the historical NodeType-name lookup (<c>true</c>) or only by the mesh-wide
    /// NodeType → content-type map (<c>false</c>). Runs before the probe is disposed.</param>
    /// <param name="skipLogContext">What is being skipped, for the debug log on failure.</param>
    private IObservable<string?> ReadFromContentType(
        string nodeType,
        string addressPrefix,
        Func<IMessageHub, Type, bool, string?> read,
        string skipLogContext)
    {
        return ResolveHubConfigForSchema(nodeType)
            .Select(hubConfig =>
            {
                if (hubConfig == null) return null;
                try
                {
                    var probeAddress = new Address($"{addressPrefix}{Guid.NewGuid():N}");
                    // Stamp the NodeType path so a WithContentType reached from this probe records
                    // an EXACT registry entry rather than a bare-name one (see NodeTypePathHolder).
                    // startDataSources: false — this probe reads NOTHING but the type registry,
                    // which Initialize fills inside Build; starting sources would open a sync/
                    // stream whose creation races the probeHub.Dispose() below (the CD-killing
                    // ProbeHubCostTest flake). Probes that snapshot data keep the default.
                    var probeHub = hub.GetHostedHub(
                        probeAddress,
                        c => hubConfig(c.WithNodeTypePath(nodeType))
                            .AsTransientNodeProbe(startDataSources: false));
                    if (probeHub == null) return null;
                    try
                    {
                        // 🚨 TWO resolutions, and `read` is told which one answered. The historical
                        // one looks the NodeType PATH up as a `$type` name, which hits only when the
                        // content record happens to be named like the NodeType (`Story` → `Story`):
                        // `WithContentType` registers the CLR NAME, never the path. For every other
                        // NodeType — `Feedback/Feedback` binds `FeedbackContent` — it missed, the
                        // probe answered null, and Create's schema check passed content it never
                        // looked at (Systemorph/MeshWeaver.Plugins#3042). The exact answer is the
                        // mesh-wide NodeType → content-type map, which `WithContentType` fills on
                        // THIS probe under the path stamped above.
                        var typeRegistry = probeHub.ServiceProvider.GetService<ITypeRegistry>();
                        if (typeRegistry != null
                            && typeRegistry.TryGetType(nodeType, out var typeDefinition)
                            && typeDefinition?.Type is { } byName)
                            return read(probeHub, byName, true);
                        return probeHub.ServiceProvider.GetService<IMeshContentTypeRegistry>() is { } contentTypes
                               && contentTypes.TryResolveByNodeType(nodeType, out var byNodeType)
                            ? read(probeHub, byNodeType, false)
                            : null;
                    }
                    finally
                    {
                        probeHub.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "{Context} skipped for NodeType {NodeType}", skipLogContext, nodeType);
                    return null;
                }
            });
    }

    /// <summary>
    /// Generates the JSON schema for <paramref name="contentType"/> using
    /// <paramref name="probeHub"/>'s options.
    /// <para>
    /// The schema MUST be generated with the probe hub's options, NOT the parent hub's. The
    /// compiled content type (and its nested types) is registered in the probe's TypeRegistry
    /// under its clean short name. The parent hub's PolymorphicTypeInfoResolver is bound to the
    /// parent's registry, which does not own the type — so GetOrAddType would fall back to
    /// TypeRegistry.FormatType and leak the fully-qualified, capitalized CLR FullName into every
    /// $type reference. Use the type-owning hub's options so the schema references resolve to the
    /// registered name.
    /// </para>
    /// </summary>
    private static string GenerateSchema(IMessageHub probeHub, Type contentType)
        => ToolAnswerJson.Write(probeHub.JsonSerializerOptions.GetJsonSchemaAsNode(contentType));

    /// <summary>
    /// The CREATE-only checks against the BOUND content type, run on the probe hub — the one place
    /// an in-mesh NodeType's content type is known to this facade (on the facade's own hub such
    /// content is an untyped <see cref="JsonElement"/>, so judging typed content can say nothing
    /// about it).
    ///
    /// <para>🚨 <b>The defect</b> (Systemorph/MeshWeaver.Plugins#3042). An agent created
    /// <c>Feedback/Feedback</c> nodes with content <c>{"$type":"Feedback","status":…,"category":…,"description":…}</c>.
    /// No type named <c>Feedback</c> exists — the NodeType binds <c>FeedbackContent</c> — and
    /// <see cref="ValidateAgainst"/> could not see it: deserialising into the concrete bound type
    /// ignores a foreign <c>$type</c> and skips unmapped members, so it bound to a record with an
    /// empty message and the create answered <c>Created:</c>. The owning hub's handover watcher then
    /// found nothing to hand over and returned; the filings were dead letters. The reverse shape —
    /// the right <c>$type</c> plus a member the type lacks — dropped that member silently, which
    /// Patch and Update already refuse.</para>
    ///
    /// <list type="number">
    ///   <item>A <c>$type</c> that names a different record than the bound one AND resolves to no
    ///     type on the NodeType's own registry (full name, then short name) nor in the bound type's
    ///     own assembly (where a polymorphic subtype would live) is refused. A <c>$type</c> that
    ///     resolves to a real type is left alone — judging it would be reshaping it.</item>
    ///   <item>A top-level member the bound type does not declare is refused, naming it — the
    ///     same rule and message as <see cref="Patch"/> and <see cref="Update"/>. Not asked of
    ///     content whose <c>$type</c> resolves to a DIFFERENT record: its members are that
    ///     record's, and the write boundary admits it.</item>
    /// </list>
    /// </summary>
    private string? ValidateCreatedContent(
        MeshNode meshNode, JsonObject createdContent, Type contentType, IMessageHub probeHub)
    {
        if (createdContent["$type"] is JsonValue typeValue
            && typeValue.TryGetValue<string>(out var discriminator)
            && !string.IsNullOrEmpty(discriminator)
            && !ContentDiscriminator.Admits(createdContent, contentType))
            // A foreign discriminator that RESOLVES is a different record: its members are that
            // record's, so judging them against the declared type would refuse here what the write
            // boundary (ContentSchemaValidator) admits — the verb and the boundary must agree
            // (review on #6231).
            return DiscriminatorResolves(discriminator, contentType, probeHub)
                ? (IsMarkdownFallback(discriminator, probeHub)
                    // Skill and Agent ARE markdown files by design (their parser fills MarkdownContent).
                    && !ParserBoundNodeTypes.IsParserBound(meshNode.NodeType)
                    // 🚨 The ONE resolving discriminator this verb refuses: MarkdownContent is what a
                    // prose-shaped writer produces when it could not produce the record. Admitted, it
                    // stored ~235 agent-filed Feedback/Feedback nodes as MarkdownContent that read as no
                    // feedback record at all — their hand-over never ran and nothing said so. A caller
                    // that truly wants a markdown body creates a Markdown node.
                    ? $"Error: refused create of {meshNode.Path}: the content's \"$type\" is '{discriminator}' "
                    + $"(a markdown body), but NodeType '{meshNode.NodeType}' stores {contentType.Name}. "
                    + "Stored, the node would read as no record to every consumer and anything that reacts "
                    + "to this NodeType would skip it without a word. Send the content as "
                    + $"\"$type\": \"{contentType.Name}\" with its declared members (get @<path>/schema/); "
                    + "put prose in the type's own text member. Nothing was written."
                    : null)
                : $"Error: refused create of {meshNode.Path}: the content's \"$type\" is '{discriminator}', "
                + $"but no type of that name exists for NodeType '{meshNode.NodeType}' — its content type is "
                + $"{contentType.Name}. Stored, the node would read as empty to every consumer and anything "
                + "that reacts to this NodeType would skip it without a word. Send the content as "
                + $"\"$type\": \"{contentType.Name}\" with its declared members (get @<path>/schema/). "
                + "Nothing was written.";

        // The PROBE's options: the bound type and its serialization configuration (NodeType-specific
        // converters, naming, extension data) belong to the probe hub, not to this facade.
        return UnknownContentMembersOfType(createdContent, contentType, probeHub.JsonSerializerOptions, honourRoundTripBuffer: false) is { Count: > 0 } unknown
            ? UnknownContentMembersMessage("create", meshNode.Path, meshNode.NodeType, contentType, unknown)
            : null;
    }

    /// <summary>Whether <paramref name="discriminator"/> names <c>MarkdownContent</c>, full or short name.</summary>
    /// <remarks>
    /// By NAME first, then by IDENTITY: when the probe hub's registry resolves the discriminator to a
    /// type, it must be the framework's own <see cref="MarkdownContent"/> — a different record that
    /// merely shares the short name stays admitted. (Never reached for a NodeType that declares
    /// MarkdownContent itself: <c>ContentDiscriminator.Admits</c> admits that earlier.)
    /// </remarks>
    private static bool IsMarkdownFallback(string discriminator, IMessageHub probeHub)
    {
        var shortName = discriminator[(discriminator.LastIndexOf('.') + 1)..];
        if (!string.Equals(shortName, "MarkdownContent", StringComparison.Ordinal))
            return false;
        var registry = probeHub.ServiceProvider.GetService<ITypeRegistry>();
        if (registry is not null
            && ((registry.TryGetType(discriminator, out var def) && def?.Type is not null)
                || (registry.TryGetType(shortName, out def) && def?.Type is not null)))
            return def.Type == typeof(MarkdownContent);
        return true;
    }

    /// <summary>
    /// Whether <paramref name="discriminator"/> names a type the NodeType's own hub, the mesh-wide
    /// content-type map, or the bound type's own assembly knows. The full-name → short-name fallback is the load path's
    /// (<c>MeshNodeTypeSource.ResolveJsonElementContent</c>).
    /// </summary>
    private bool DiscriminatorResolves(string discriminator, Type contentType, IMessageHub probeHub)
    {
        var shortName = discriminator.Contains('.')
            ? discriminator[(discriminator.LastIndexOf('.') + 1)..]
            : discriminator;
        var registry = probeHub.ServiceProvider.GetService<ITypeRegistry>();
        if (registry is not null
            && ((registry.TryGetType(discriminator, out var def) && def?.Type is not null)
                || (registry.TryGetType(shortName, out def) && def?.Type is not null)))
            return true;
        // The mesh-wide content-type map too — the same instruments, in the same order, as the
        // write-boundary validator (ContentSchemaValidator): a discriminator belonging to another
        // activated runtime NodeType may be known ONLY there, and the verb must not refuse what
        // the write boundary admits.
        if (probeHub.ServiceProvider.GetService<IMeshContentTypeRegistry>() is { } contentTypes
            && (contentTypes.TryResolveByDiscriminator(discriminator, out _)
                || contentTypes.TryResolveByDiscriminator(shortName, out _)))
            return true;
        try
        {
            return contentType.Assembly.GetTypes()
                .Any(t => string.Equals(t.Name, shortName, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is System.Reflection.ReflectionTypeLoadException or NotSupportedException)
        {
            // Cannot enumerate here — a fact about this process, not the content: do not refuse on it.
            logger.LogDebug(ex, "Create: could not enumerate the assembly of {ContentType}", contentType.Name);
            return true;
        }
    }

    /// <summary>
    /// Deserializes <paramref name="meshNode"/>'s content into <paramref name="contentType"/> and
    /// reports the mismatch, or null when the content is valid.
    /// </summary>
    private string? ValidateAgainst(MeshNode meshNode, Type contentType)
    {
        var contentJson = JsonSerializer.Serialize(meshNode.Content, hub.JsonSerializerOptions);
        try
        {
            var deserialized = JsonSerializer.Deserialize(contentJson, contentType, hub.JsonSerializerOptions);
            return deserialized == null
                ? $"Error: Content is null after deserialization for NodeType '{meshNode.NodeType}'."
                : null;
        }
        catch (JsonException ex)
        {
            return $"Error: Content does not match the schema for NodeType '{meshNode.NodeType}'. {ex.Message}";
        }
    }

    /// <summary>
    /// Returns the JSON schema string for the content type registered against
    /// <paramref name="nodeType"/>, or null if no schema can be derived.
    /// </summary>
    internal IObservable<string?> GetContentSchema(string nodeType)
        => ReadFromContentType(
            nodeType,
            TransientProbeAddresses.SchemaLookupProbePrefix,
            (probeHub, contentType, exact) => exact ? GenerateSchema(probeHub, contentType) : null,
            "Schema retrieval");

    /// <summary>
    /// Validates node content against the content type for its NodeType.
    /// Resolves the registered content type on a transient probe hub, then attempts to
    /// deserialize the content into that type.
    /// Emits an error message if invalid, or null if valid/no schema available.
    /// </summary>
    internal IObservable<string?> ValidateContentAgainstSchema(MeshNode meshNode)
    {
        if (string.IsNullOrEmpty(meshNode.NodeType))
            return Observable.Return<string?>(null);

        return ReadFromContentType(
            meshNode.NodeType!,
            TransientProbeAddresses.SchemaValidationProbePrefix,
            (_, contentType, exact) => exact ? ValidateAgainst(meshNode, contentType) : null,
            "Schema validation");
    }

    /// <summary>
    /// Moves a node and its descendants to a new path. Posts <see cref="MoveNodeRequest"/>
    /// and subscribes via <c>hub.Observe(...)</c> — no <c>await</c>
    /// on the hub scheduler.
    /// </summary>
    public IObservable<string> Move(string sourcePath, string targetPath)
    {
        logger.LogInformation("Move called: {Source} -> {Target}", sourcePath, targetPath);

        if (string.IsNullOrWhiteSpace(sourcePath))
            return Observable.Return("Error: sourcePath is required.");
        if (string.IsNullOrWhiteSpace(targetPath))
            return Observable.Return("Error: targetPath is required.");

        var resolvedSource = ResolvePath(sourcePath);
        var resolvedTarget = ResolvePath(targetPath);

        if (resolvedSource == resolvedTarget)
            return Observable.Return($"Error: target path is the same as source ({resolvedSource}).");

        return Observable.Create<string>(observer =>
        {
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            // 🚨 Capture inner Subscribe for proper teardown.
            IDisposable? innerSubscription = null;
            try
            {
                // 🚨 Pre-registering Observe(request, options) — subject registered
                // BEFORE the post. The old Post-then-Observe(delivery) shape lost the
                // DELETED-source case's immediate DeliveryFailure whenever it was pumped
                // before Observe registered the subject: the caller then waited out the
                // hub's 60s RequestTimeout while the test's 45s bound fired first — the
                // McpNegativeOperationsTest.DeletedNode_EveryVerb_FailsCleanly (line 105,
                // the MOVE verb) CI flake on PR #500 (run 29571004819 shard 0; locally
                // the round-trip never beat the registration, hence 646ms green).
                // 🚨 Off-router ISSUING (#1140). The target below is already the source node's own
                // hub, so the move never executed on the router — but the request left stamped
                // `Sender = mesh/{id}` whenever this facade was constructed with the DI-injected
                // root hub, and its MoveNodeResponse was addressed straight back at it. That is the
                // "sender"/"target" pair the ROUTER_TRAFFIC detector reports. The target is
                // deliberately unchanged: retargeting would move the permission check.
                innerSubscription = hub.NodeOperationIssuingHub().Observe(
                        new MoveNodeRequest(resolvedSource, resolvedTarget),
                        o => o.WithTarget(new Address(resolvedSource)))
                    .Subscribe(
                        d =>
                        {
                            try
                            {
                                if (d.Message is MoveNodeResponse msg)
                                {
                                    if (msg.Success)
                                        observer.OnNext($"Moved: {resolvedSource} -> {resolvedTarget}");
                                    else
                                        observer.OnNext(
                                            $"Error moving {resolvedSource} -> {resolvedTarget}: {msg.Error ?? "unknown error"}"
                                            + (msg.RejectionReason is { } r ? $" ({r})" : ""));
                                }
                                else
                                {
                                    observer.OnNext(
                                        $"Error moving {resolvedSource} -> {resolvedTarget}: unexpected response {d.Message?.GetType().Name}");
                                }
                                observer.OnCompleted();
                            }
                            catch (Exception ex)
                            {
                                logger.LogWarning(ex, "Error moving {Source} -> {Target}", resolvedSource, resolvedTarget);
                                observer.OnNext($"Error: {ex.Message}");
                                observer.OnCompleted();
                            }
                        },
                        ex =>
                        {
                            observer.OnNext(
                                $"Error moving {resolvedSource} -> {resolvedTarget}: {ex.Message ?? "delivery failed"}");
                            observer.OnCompleted();
                        });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error moving {Source} -> {Target}", resolvedSource, resolvedTarget);
                observer.OnNext($"Error: {ex.Message}");
                observer.OnCompleted();
            }

            return () =>
            {
                innerSubscription?.Dispose();
                cts.Dispose();
            };
        });
    }

    /// <summary>
    /// Copies a node and all its descendants to a target namespace. Delegates to
    /// <see cref="NodeCopyHelper.CopyNodeTree"/> — fully reactive, no <c>await</c> anywhere.
    ///
    /// <para>🚨 The helper REFUSES rather than half-landing a tree: it establishes how big the
    /// source subtree is independently of what this caller may read, and writes nothing at all when
    /// the two disagree. A copy that ran and fell short reports every path that did not land. Both
    /// arrive here as an <c>OnError</c> and are rendered as the <c>Error:</c> answer below —
    /// deliberately, because a partial copy used to arrive as a COUNT. See
    /// <c>Doc/Architecture/CopyCompleteness</c>.</para>
    /// </summary>
    public IObservable<string> Copy(string sourcePath, string targetNamespace, bool force = false)
    {
        logger.LogInformation("Copy called: {Source} -> {Target}, force={Force}", sourcePath, targetNamespace, force);

        if (string.IsNullOrWhiteSpace(sourcePath))
            return Observable.Return("Error: sourcePath is required.");
        if (string.IsNullOrWhiteSpace(targetNamespace))
            return Observable.Return("Error: targetNamespace is required.");

        var resolvedSource = ResolvePath(sourcePath);
        var resolvedTarget = ResolvePath(targetNamespace);

        return NodeCopyHelper.CopyNodeTree(mesh, mesh, hub, resolvedSource, resolvedTarget, force, logger)
            .Select(copied => $"Copied {copied} node(s): {resolvedSource} -> {resolvedTarget}")
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Error copying {Source} -> {Target}", resolvedSource, resolvedTarget);
                return Observable.Return($"Error: {ex.Message}");
            });
    }

    /// <summary>
    /// Exports the subtree rooted at <paramref name="path"/> as a self-contained ZIP archive: a
    /// <c>manifest.json</c> (the export-root path plus every descendant <see cref="MeshNode"/>'s full
    /// JSON — Code source and Markdown bodies ride inside each node's Content) plus a <c>files/</c>
    /// tree holding the raw bytes of every editable content-collection file. The exact inverse of
    /// <see cref="Import"/>.
    ///
    /// <para>Subtree traversal reuses the same snapshot query <see cref="Copy"/> uses
    /// (<c>path:{root} scope:subtree</c>). Each node's content collections are discovered exactly as
    /// <see cref="Upload"/> resolves a write target (a <see cref="GetDataRequest"/> for a
    /// <see cref="ContentCollectionReference"/> against the owning node hub), and the files are read +
    /// zipped on the file-system <see cref="IIoPool"/> — never on the hub action block, never via
    /// <c>Observable.FromAsync</c>.</para>
    /// </summary>
    /// <param name="path">The subtree root to export.</param>
    /// <returns>A cold observable emitting the ZIP bytes. Nodes the caller lacks the
    /// <see cref="Permission.Export"/> permission on are silently skipped (partial access → subset;
    /// no access → an empty-manifest ZIP). A non-existent path resolves to an empty-manifest ZIP too.</returns>
    public IObservable<byte[]> Export(string path)
    {
        logger.LogInformation("Export called: {Path}", path);

        if (string.IsNullOrWhiteSpace(path))
            return Observable.Throw<byte[]>(new ArgumentException("path is required.", nameof(path)));

        var root = ResolvePath(path).Trim('/');
        if (string.IsNullOrWhiteSpace(root))
            return Observable.Throw<byte[]>(new ArgumentException("path is required.", nameof(path)));

        var pool = hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.FileSystem)
                   ?? IoPool.Unbounded;

        // Access control: Export is its OWN permission (granted by Editor + Admin). Enforce it per
        // node against the caller's real effective permissions — never bypass as system. When RLS is
        // not configured the evaluator returns Permission.All, so an unsecured host exports
        // everything. The caller identity is captured here, on the calling thread, before any Rx
        // scheduler hop.
        //
        // 🚨 THIS RESOLVES THE HUB THE OPERATION RUNS ON, NOT THE MESH HUB, and the comment here
        // claimed otherwise until #3121 measured it: on a session surface it hands back the SESSION
        // hub (`portal/mcp-…`). That mattered, because a hub's configuration inherits nothing and
        // HubPermissionExtensions.ResolveEvaluator falls back to DefaultEvaluator ⇒ Permission.All —
        // so this per-node filter, the one thing standing between an MCP `export` and a subtree the
        // caller may not read, answered GRANTED for every node. SessionHubFactory now copies the
        // mesh's evaluator into every session hub, which is what makes this line correct rather than
        // merely well-intentioned; the resolution is left as it is because "the hub this operation
        // runs on" is the right question to ask, once every such hub can answer it.
        var permissionHub = hub.ServiceProvider.GetRequiredService<IMessageHub>();
        var callerUserId = ResolveCallerUserId();

        // 1. Snapshot the subtree (root + descendants) — the same query Copy traverses. Ancestor-first
        //    ordering so an inherited collection is attributed to its owning ancestor on dedup.
        //    Bounded fail-loud: this was the ONE stage of the chain with no bound, so a stalled query
        //    provider (see MeshQuery's Initial stall probe) hung the whole Export in total silence —
        //    for an agent tool call that is a forever-hung round. The timeout converts the invisible
        //    hang into a named error; the ROOT CAUSE of any stall is the provider (fix there), never
        //    this bound.
        return mesh.Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{root} scope:subtree"))
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(60))
            .Catch((TimeoutException _) => Observable.Throw<QueryResultChange<MeshNode>>(
                new TimeoutException(
                    $"Export: the subtree snapshot query for '{root}' produced no result within 60s — "
                    + "a query provider stalled (check the 'has not emitted an Initial' warnings in the log).")))
            .Select(change => change.Items
                .Where(n => !string.IsNullOrEmpty(n.Path))
                .ToList())
            .SelectMany(allNodes =>
                // 2. Access filter: keep only nodes the caller may Export. PARTIAL access → subset;
                //    NO access → empty. Bounded parallel; fail-closed on error (never leak a node).
                allNodes
                    .Select(n => permissionHub
                        .CheckPermissionOutcome(n.Path, callerUserId, Permission.Export)
                        // 🚨 TakeDecisionOutsideGate, NOT a bare Take(1) — issue #899/#978. Everything
                        //    downstream of this decision is REAL WORK: stage 3 posts GetDataRequest to
                        //    each permitted node's address (ACTIVATING those hubs), mutates the shared
                        //    IContentService config registry, reads files and builds the zip. A bare
                        //    Take(1) runs all of that inside PermissionEvaluator's CombineLatest gate —
                        //    which, on a warm cache, emits synchronously during Subscribe — and inside
                        //    Rx Merge's own _gate, taken while subscribing each inner. Two hubs entering
                        //    {own fold gate, shared gate} in opposite orders wedge with NO error and NO
                        //    emission, and the sibling Timeout timers' OnError block on the same Merge
                        //    gate, so not even the bounds can report. That is exactly the observed
                        //    ExportImportAccessControlTest signature: "emitted nothing at all" for 60s
                        //    with not one log line — and it only ever hit the tests with at least one
                        //    PERMITTED node, because the zero-permitted path short-circuits below into
                        //    pool.InvokeBlocking and hops off the gate before doing any work.
                        .TakeDecisionOutsideGate()
                        .Timeout(TimeSpan.FromSeconds(30))
                        // 🚨 The tri-state, not a swallow (#2901). The verdict path is unchanged —
                        // a node is exported only on a positive Export grant — but "we could not
                        // find out" no longer looks like "you may not": it is logged as the
                        // degraded dependency it is, and `.Timeout` alone could never have caught
                        // the fold that COMPLETES without emitting (#2742), which
                        // CheckPermissionOutcome materialises. A silently dropped node in an
                        // export the user believes is complete is a data-completeness lie, so the
                        // omission has to be attributable.
                        .Catch((Exception ex) => Observable.Return(
                            PermissionCheckOutcome.Undetermined(
                                $"the Export permission check for '{n.Path}' did not complete: "
                                + $"{ex.GetType().Name}")))
                        .Select(outcome =>
                        {
                            if (outcome.IsUndetermined)
                                logger.LogWarning(
                                    "Export: the permission fold for {Path} reached NO verdict — the "
                                    + "node is omitted (fail closed), but this is a degraded "
                                    + "dependency, not a refusal: {Reason}",
                                    n.Path, outcome.UndeterminedReason);
                            return (Node: n, Allowed: outcome.IsGranted);
                        }))
                    .ToObservable()
                    .MergeBounded(NodeCopyHelper.DefaultBatchSize)
                    .Where(x => x.Allowed)
                    .Select(x => x.Node)
                    .ToList())
            .SelectMany(permitted =>
            {
                // Ancestor-first so an inherited collection is attributed to its owning ancestor.
                var nodes = permitted
                    .OrderBy(n => n.Segments.Count)
                    .ThenBy(n => n.Path, StringComparer.Ordinal)
                    .ToList();

                // No permitted nodes (no access, or nothing at the path) → a valid empty-manifest ZIP.
                if (nodes.Count == 0)
                    return pool.InvokeBlocking(ct => BuildExportZip(root, nodes, new List<ExportedFile>(), ct));

                // 3. Discover each permitted node's content collections (tolerant, bounded, parallel).
                return nodes
                    .Select(n => GetNodeCollectionConfigs(n.Path)
                        .Select(configs => (NodePath: n.Path, Configs: configs)))
                    .ToObservable()
                    .MergeBounded(NodeCopyHelper.DefaultBatchSize)
                    .ToList()
                    .SelectMany(nodeConfigs =>
                    {
                        // Re-establish ancestor-first order (Merge reorders) and flatten to targets.
                        var targets = nodeConfigs
                            .OrderBy(nc => nc.NodePath.Count(c => c == '/'))
                            .ThenBy(nc => nc.NodePath, StringComparer.Ordinal)
                            .SelectMany(nc => nc.Configs
                                .Where(c => c.IsEditable && !string.IsNullOrEmpty(c.Name))
                                .Select(c => (nc.NodePath, Config: c)))
                            .ToList();

                        // 4. Gather file bytes OFF the hub (the collections' own IO pools), then
                        //    5. build the ZIP on the pool (pure CPU/memory) — never on the action block.
                        return GatherContentFiles(targets, callerUserId)
                            .SelectMany(files =>
                                pool.InvokeBlocking(ct => BuildExportZip(root, nodes, files, ct)));
                    });
            });
    }

    /// <summary>
    /// Who the caller is AND what they may do AT <paramref name="path"/> — MeshWeaver#5189. Access
    /// is per node, so the question is always asked at an address: the answer is the caller's
    /// effective permissions on that node, computed by the SAME evaluator every gate consults
    /// (<c>hub.GetEffectivePermissions(path, userId)</c>),
    /// plus the one platform predicate (<c>hub.IsGlobalAdmin(userId)</c>).
    ///
    /// <para>🚨 Derived at read time, never stored: a stored "you are an admin" is a second verdict
    /// free to drift from the assignments, and a display that disagrees with the gate is worse than
    /// no display. And it answers for the CALLER only — never a listing of anyone's assignments —
    /// so it discloses nothing the caller could not learn by trying the operation.</para>
    ///
    /// <para>A caller with no resolved identity is answered as <see cref="WellKnownUsers.Anonymous"/>
    /// (identity fields null), which is exactly what every gate evaluates such a request as.</para>
    /// </summary>
    /// <param name="path">The node to evaluate the caller's access at (required).</param>
    /// <returns>A cold observable emitting
    /// <c>{userId,name,email,path,permissions:[…],isGlobalAdmin}</c> or an <c>Error: …</c> string.</returns>
    public IObservable<string> WhoAmI(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return("Error: path is required — access is evaluated per node.");
        var resolvedPath = ResolvePath(path).Trim('/');
        if (string.IsNullOrWhiteSpace(resolvedPath))
            return Observable.Return("Error: path is required — access is evaluated per node.");

        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var ctx = accessService?.Context ?? accessService?.CircuitContext;
        var userId = ResolveCallerUserId();
        // An email-shaped id is not a mesh User id (see the whoami endpoint): it is answered as
        // the anonymous caller the gates would also treat it as, never echoed as an identity.
        var identified = userId != WellKnownUsers.Anonymous && !userId.Contains('@');
        var evaluateAs = identified ? userId : WellKnownUsers.Anonymous;

        // 🚨 A fold can COMPLETE WITHOUT A VERDICT (AccessControl → "the fold can produce NO
        // answer"), and Zip over an empty leg completes empty. That is not "no permission": it is
        // "not evaluated", so it is answered as Unavailable (503 on the REST surface) — never folded
        // to Permission.None / false, which would tell a caller they hold nothing when nobody decided.
        var permissions = hub.GetEffectivePermissions(resolvedPath, evaluateAs).TakeDecisionOutsideGate()
            .Select(p => (Permission?)p).DefaultIfEmpty(null);
        var globalAdmin = identified
            ? hub.IsGlobalAdmin(evaluateAs).TakeDecisionOutsideGate().Select(b => (bool?)b).DefaultIfEmpty(null)
            : Observable.Return<bool?>(false);

        return permissions
            .Zip(globalAdmin, (granted, isGlobalAdmin) => granted is not { } g || isGlobalAdmin is not { } admin
                ? $"Unavailable: access at '{resolvedPath}' reached no verdict (the permission fold completed without an answer) — ask again."
                : ToolAnswerJson.Serialize(new
            {
                userId = identified ? userId : null,
                name = identified ? ctx?.Name : null,
                email = identified ? ctx?.Email : null,
                path = resolvedPath,
                permissions = PermissionNames(g),
                isGlobalAdmin = admin,
                // Web defaults, not the hub's options: the hub omits default values, and an
                // absent `isGlobalAdmin` / `userId` is exactly the "not measured" that must never
                // read like "false" / "nobody" in an answer about access.
            }, JsonSerializerOptions.Web))
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "WhoAmI could not evaluate access at {Path}", resolvedPath);
                return Observable.Return($"Error: could not evaluate access at '{resolvedPath}': {ex.Message}");
            });
    }

    /// <summary>The node types a visit is never recorded for — identity and access records, the same
    /// set the Blazor navigation tracker skips.</summary>
    private static readonly FrozenSet<string> UntrackedVisitTypes = new[]
    {
        "User", "Role", "Group", "AccessAssignment",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records that the CALLER opened <paramref name="path"/> — the access log
    /// (<c>{user}/_UserActivity</c>) that "last used" orders by: the home Apps grid
    /// (<c>SortByAccess</c>), "recently viewed", the search box's recent pages. The Blazor portal
    /// records a visit inside its own navigation; a client that navigates on its own (the native
    /// app) had no way to, so on a phone every app stayed "never opened" (2026-10-08).
    ///
    /// <para>The same request and the same skips as that tracker: never for an anonymous, system
    /// or email-shaped caller (an unprovisioned partition), never for a satellite or an
    /// identity/access node. The path is recorded AS GIVEN — an app tile's target can be a route
    /// (<c>{user}/Chat</c>), and the grid looks its tile up by exactly that path — with the node's
    /// name and type when a node answers there.</para>
    /// </summary>
    /// <returns>A cold observable emitting <c>{"recorded":true|false,"path":…}</c>.</returns>
    public IObservable<string> Visit(string path)
    {
        var resolvedPath = string.IsNullOrWhiteSpace(path) ? "" : ResolvePath(path).Trim('/');
        if (resolvedPath.Length == 0)
            return Observable.Return("Error: path is required.");
        var userId = ResolveCallerUserId();
        string Answer(bool recorded) => ToolAnswerJson.Serialize(new { recorded, path = resolvedPath }, JsonSerializerOptions.Web);
        if (userId == WellKnownUsers.Anonymous
            || string.Equals(userId, WellKnownUsers.System, StringComparison.OrdinalIgnoreCase)
            || userId.Contains('@')
            || resolvedPath.Contains('@')
            || resolvedPath.StartsWith('_')
            || resolvedPath.Contains("/_", StringComparison.Ordinal))
            return Observable.Return(Answer(false));

        // As the CALLER (ReadAs): the node's name is copied into the caller's own activity log, so
        // the read must be decided for them whatever thread subscribes it (MeshWeaver#6570).
        var caller = CaptureCaller();
        return ReadAs(caller, () => hub.GetWorkspace().GetMeshNodeStream(resolvedPath))
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(3))
            .Catch<MeshNode?, Exception>(_ => Observable.Return<MeshNode?>(null))
            .DefaultIfEmpty(null)
            .Select(node =>
            {
                if (node?.NodeType is { } type && UntrackedVisitTypes.Contains(type))
                    return Answer(false);
                var slash = resolvedPath.LastIndexOf('/');
                hub.GetMeshHub().Post(new TrackActivityRequest(
                    resolvedPath,
                    userId,
                    node?.Name ?? resolvedPath[(slash + 1)..],
                    node?.NodeType,
                    node?.Namespace ?? (slash < 0 ? "" : resolvedPath[..slash])));
                return Answer(true);
            });
    }

    /// <summary>The individual <see cref="Permission"/> flags set in <paramref name="granted"/>, by
    /// name, in declaration order — never the composite <c>All</c> or <c>None</c>, so a reader sees
    /// exactly which verbs are open.</summary>
    internal static ImmutableArray<string> PermissionNames(Permission granted) =>
        [.. Enum.GetValues<Permission>()
            .Where(flag => flag != Permission.None && flag != Permission.All
                           && (granted & flag) == flag)
            .Select(flag => flag.ToString())];

    /// <summary>
    /// Resolves the caller's user id from the hub's <see cref="AccessService"/> context (the same
    /// precedence <c>HubPermissionExtensions</c> uses), defaulting to
    /// <see cref="WellKnownUsers.Anonymous"/> when no real identity is present.
    /// </summary>
    private string ResolveCallerUserId() => UserIdOf(CaptureCaller());

    /// <summary>
    /// The user id a permission check is asked about for <paramref name="caller"/>:
    /// <see cref="WellKnownUsers.Anonymous"/> for a virtual or nameless context, its id otherwise.
    /// </summary>
    /// <param name="caller">The caller captured at a verb's public entry.</param>
    private static string UserIdOf(AccessContext caller)
        => string.IsNullOrEmpty(caller.ObjectId) || caller.IsVirtual
            ? WellKnownUsers.Anonymous
            : caller.ObjectId;

    /// <summary>
    /// Imports a ZIP produced by <see cref="Export"/> under <paramref name="targetNamespace"/>:
    /// unpacks the archive, recreates every MeshNode with its path rewritten from the export root to
    /// the target (via <see cref="IMeshService.CreateNode"/>, carrying the caller's AccessContext),
    /// then re-uploads every content-collection file through the standard <see cref="Upload"/> path.
    /// </summary>
    /// <param name="targetNamespace">The namespace to recreate the subtree under (the export root's
    /// path prefix is rewritten to this).</param>
    /// <param name="zipBytes">The ZIP archive bytes from <see cref="Export"/>.</param>
    /// <returns>A cold observable emitting a JSON summary
    /// <c>{status,exportRoot,targetNamespace,nodesImported,filesImported}</c> or an <c>Error: …</c>
    /// string.</returns>
    public IObservable<string> Import(string targetNamespace, byte[] zipBytes)
    {
        logger.LogInformation("Import called: target={Target} bytes={Bytes}",
            targetNamespace, zipBytes?.Length ?? 0);

        if (string.IsNullOrWhiteSpace(targetNamespace))
            return Observable.Return("Error: targetNamespace is required.");
        if (zipBytes is null || zipBytes.Length == 0)
            return Observable.Return("Error: zip content is required.");

        var target = ResolvePath(targetNamespace).Trim('/');
        if (string.IsNullOrWhiteSpace(target))
            return Observable.Return("Error: targetNamespace is required.");

        var pool = hub.ServiceProvider.GetService<IoPoolRegistry>()?.Get(IoPoolNames.FileSystem)
                   ?? IoPool.Unbounded;

        // 1. Parse the ZIP OFF the hub (pure CPU/memory on the IO pool).
        return pool.InvokeBlocking(ct => ParseExportZip(zipBytes, ct))
            .SelectMany(parsed =>
            {
                var (manifest, fileBytes) = parsed;
                var root = manifest.ExportRoot?.Trim('/') ?? string.Empty;
                var nodes = (manifest.Nodes ?? new List<MeshNode>())
                    .Where(n => !string.IsNullOrEmpty(n.Path))
                    // Parents first — deterministic, and lets a partition root land before children.
                    .OrderBy(n => n.Segments.Count)
                    .ThenBy(n => n.Path, StringComparer.Ordinal)
                    .ToList();

                // 2. Recreate nodes under the target, sequentially (parent-first order preserved).
                var createNodes = nodes
                    .Select(n => CreateRemappedNode(n, root, target))
                    .ToObservable()
                    .Concat()
                    .Sum();

                return createNodes.SelectMany(createdCount =>
                {
                    // 3. Re-upload every content-collection file into the rewritten target node.
                    var fileEntries = manifest.Files ?? new List<MeshExportFileEntry>();
                    return fileEntries
                        .Select(fe =>
                        {
                            var entryName = ExportFileEntryName(fe.NodePath, fe.Collection, fe.FilePath);
                            if (!fileBytes.TryGetValue(entryName, out var bytes))
                                return Observable.Return(0);
                            var newNodePath = RemapExportPath(fe.NodePath, root, target);
                            return Upload($"{newNodePath}/{fe.Collection}/{fe.FilePath}", bytes)
                                .Select(r => r.StartsWith("Error:", StringComparison.Ordinal) ? 0 : 1);
                        })
                        .ToObservable()
                        .Concat()
                        .Sum()
                        // Explicit JsonObject so the count keys are ALWAYS present — a 0 count (e.g.
                        // an access-denied import that wrote nothing) would otherwise be dropped by
                        // the hub serializer's WhenWritingDefault, breaking consumers that read them.
                        .Select(uploadedCount => ToolAnswerJson.Write(new JsonObject
                        {
                            ["status"] = "Imported",
                            ["exportRoot"] = root,
                            ["targetNamespace"] = target,
                            ["nodesImported"] = createdCount,
                            ["filesImported"] = uploadedCount,
                        }));
                });
            })
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Import failed for target {Target}", target);
                return Observable.Return($"Error: {ex.Message}");
            });
    }

    /// <summary>
    /// Discovers the content-collection configs on the node hub at <paramref name="nodePath"/>, unioned
    /// from two <see cref="GetDataRequest"/>s (by name):
    /// <list type="bullet">
    ///   <item>an EMPTY <see cref="ContentCollectionReference"/> → <c>GetAllCollectionConfigs</c>, which
    ///     returns only collections with <c>ExposeInChildren=true</c> (the memex portal sets this on its
    ///     <c>content</c> collection);</item>
    ///   <item>an explicit <see cref="ContentCollectionsExtensions.DefaultCollectionName"/> request →
    ///     <c>GetCollectionConfig</c>, which is UNFILTERED, so a node's own default <c>content</c> store
    ///     is captured even when <c>ExposeInChildren=false</c> (the Monolith portal leaves it false).</item>
    /// </list>
    /// Tolerant: a node hub without the content handler simply yields an empty list rather than faulting
    /// the export.
    /// </summary>
    private IObservable<IReadOnlyList<ContentCollectionConfig>> GetNodeCollectionConfigs(string nodePath)
    {
        var address = new Address(nodePath);
        return RequestCollectionConfigs(address, Array.Empty<string>())
            .CombineLatest(
                RequestCollectionConfigs(address, [ContentCollectionsExtensions.DefaultCollectionName]),
                (exposed, defaults) => (IReadOnlyList<ContentCollectionConfig>)exposed
                    .Concat(defaults)
                    .GroupBy(c => c.Name, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .ToList());
    }

    /// <summary>
    /// Single <see cref="GetDataRequest"/> for a node's content-collection configs (empty
    /// <paramref name="names"/> = all exposed; specific names = those configs, unfiltered). Tolerant:
    /// a missing content handler or a timeout yields an empty list.
    /// </summary>
    private IObservable<IReadOnlyList<ContentCollectionConfig>> RequestCollectionConfigs(
        Address address, IReadOnlyCollection<string> names)
    {
        // 🚨 ISSUED OFF THE ROUTER (#1140) — see ReadHub. `address` is always `new Address(nodePath)`
        // (GetNodeCollectionConfigs), never this hub's own, so the hop is unconditional here.
        return ReadHub.Observe(
                new GetDataRequest(new ContentCollectionReference(names)),
                o => o.WithTarget(address))
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(20))
            .Select(delivery =>
            {
                IReadOnlyCollection<ContentCollectionConfig>? configs = delivery?.Message switch
                {
                    GetDataResponse { Data: JsonElement je } =>
                        JsonSerializer.Deserialize<ContentCollectionConfig[]>(je, hub.JsonSerializerOptions),
                    GetDataResponse { Data: IReadOnlyCollection<ContentCollectionConfig> direct } => direct,
                    _ => null
                };
                return (IReadOnlyList<ContentCollectionConfig>)(configs?.ToList()
                    ?? new List<ContentCollectionConfig>());
            })
            .Catch((Exception ex) =>
            {
                logger.LogDebug(ex, "Export: content-collection lookup failed for {Address}", address);
                return Observable.Return(
                    (IReadOnlyList<ContentCollectionConfig>)new List<ContentCollectionConfig>());
            });
    }

    /// <summary>
    /// Reads every file from each (node, editable collection) target into memory — pure reactive
    /// composition; every read leaf runs on the owning collection's <see cref="IIoPool"/>. Targets
    /// are processed strictly sequentially (Concat) so the dedup-by-resolved-physical-location set
    /// attributes an inherited collection (reported by multiple descendants) to the first
    /// (ancestor) node that reported it.
    /// </summary>
    private IObservable<List<ExportedFile>> GatherContentFiles(
        IReadOnlyList<(string NodePath, ContentCollectionConfig Config)> targets, string callerUserId)
    {
        var contentService = hub.ServiceProvider.GetService<IContentService>();
        if (contentService is null || targets.Count == 0)
            return Observable.Return(new List<ExportedFile>());

        var seen = new HashSet<string>(StringComparer.Ordinal);
        return targets
            .Select(target => Observable.Defer(() =>
            {
                var (nodePath, config) = target;
                var collectionName = config.Name!;
                var qualified = $"{nodePath}/{collectionName}";
                // Register the config on this hub's content service (same mechanism as Upload) so the
                // collection resolves locally against its backing store (FileSystem BasePath, blob, …).
                contentService.AddConfiguration(config.Borrowed(qualified, new Address(nodePath)));
                return contentService.GetCollection(qualified)
                    .SelectMany(collection => collection is null
                        ? Observable.Empty<ExportedFile>()
                        : EnumerateAllFiles(collection, string.Empty)
                            // 🚨 MeshWeaver#9602: a folder of an inherited or nested collection can be a
                            // DESCENDANT NODE the caller may not read — its files are not exported with
                            // the owner's, exactly as the node itself is left out of the node list.
                            .ToList()
                            .SelectMany(all => NodeFolderAccess.Filter(hub,
                                config.Address?.ToString() ?? nodePath, all.ToList(), file => file.Path, callerUserId, _ => true))
                            .SelectMany(readable => readable)
                            .Where(file => seen.Add((config.BasePath ?? qualified) + "|" + file.Path.TrimStart('/')))
                            .Select(file => collection.GetContentBytes(file.Path)
                                .Where(bytes => bytes is not null)
                                .Select(bytes => new ExportedFile(
                                    nodePath, collectionName, file.Path.TrimStart('/'), bytes!)))
                            .Concat())
                    // Bounded fail-loud: GetCollection / the per-file reads had no bound, so one
                    // stalled backing store hung the whole Export in silence. Rx's relative Timeout
                    // bounds the GAP between emissions (subscribe→first, then file→file), so slow
                    // MANY-file collections are fine as long as individual reads respond. Real
                    // errors still propagate unchanged — only the silent stall becomes named.
                    .Timeout(TimeSpan.FromSeconds(120))
                    .Catch((TimeoutException _) => Observable.Throw<ExportedFile>(new TimeoutException(
                        $"Export: reading content files for '{nodePath}/{collectionName}' stalled "
                        + "(no progress for 120s) — the collection's backing store did not respond.")));
            }))
            .ToObservable()
            .Concat()
            .ToList()
            .Select(files => files.ToList());
    }

    /// <summary>Recursively enumerates every file under <paramref name="dir"/> in a collection
    /// (files first at each level, then recurse into sub-folders, strictly sequential).</summary>
    private static IObservable<FileItem> EnumerateAllFiles(ContentCollection collection, string dir)
        => collection.GetFiles(dir)
            .Concat(collection.GetFolders(dir)
                .Select(folder => EnumerateAllFiles(collection, folder.Path))
                .Concat());

    /// <summary>Builds the export ZIP (manifest.json + files/ tree) from the gathered nodes and file
    /// bytes. Pure CPU/memory — runs on the <see cref="IIoPool"/> blocking scheduler.</summary>
    private byte[] BuildExportZip(string root, List<MeshNode> nodes, List<ExportedFile> files, CancellationToken cancellationToken)
    {
        var manifest = new MeshExportManifest
        {
            ExportRoot = root,
            ExportedAt = DateTimeOffset.UtcNow,
            Nodes = nodes,
            Files = files
                .Select(f => new MeshExportFileEntry(f.NodePath, f.Collection, f.RelPath, f.Bytes.Length))
                .ToList(),
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using (var writer = new StreamWriter(manifestEntry.Open()))
                writer.Write(JsonSerializer.Serialize(manifest, hub.JsonSerializerOptions));

            foreach (var f in files)
            {
                // One compressed entry per exported file: the pool's token is checked between them.
                cancellationToken.ThrowIfCancellationRequested();
                var entry = zip.CreateEntry(
                    ExportFileEntryName(f.NodePath, f.Collection, f.RelPath), CompressionLevel.Optimal);
                using var es = entry.Open();
                es.Write(f.Bytes, 0, f.Bytes.Length);
            }
        }
        return ms.ToArray();
    }

    /// <summary>Parses an export ZIP into its manifest + a map of <c>files/…</c> entry name → bytes.
    /// Pure CPU/memory — runs on the <see cref="IIoPool"/> blocking scheduler.</summary>
    private (MeshExportManifest Manifest, Dictionary<string, byte[]> Files) ParseExportZip(byte[] zipBytes, CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream(zipBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var manifestEntry = zip.GetEntry("manifest.json")
            ?? throw new InvalidOperationException("Invalid export: manifest.json not found in the ZIP.");
        MeshExportManifest manifest;
        using (var reader = new StreamReader(manifestEntry.Open()))
            manifest = JsonSerializer.Deserialize<MeshExportManifest>(reader.ReadToEnd(), hub.JsonSerializerOptions)
                ?? throw new InvalidOperationException("Invalid export: manifest.json did not deserialize.");

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            // One decompressed entry per file: the pool's token is checked between them.
            cancellationToken.ThrowIfCancellationRequested();
            if (!entry.FullName.StartsWith("files/", StringComparison.Ordinal)
                || entry.FullName.EndsWith('/'))
                continue;
            using var es = entry.Open();
            using var mem = new MemoryStream();
            es.CopyTo(mem);
            files[entry.FullName] = mem.ToArray();
        }
        return (manifest, files);
    }

    /// <summary>Recreates one exported node under the target namespace with its path rewritten.
    /// Emits 1 on success, 0 on a per-node failure (logged) so one bad node doesn't abort the import.</summary>
    private IObservable<int> CreateRemappedNode(MeshNode node, string root, string target)
    {
        var newPath = RemapExportPath(node.Path, root, target);
        var newNode = MeshNode.FromPath(newPath) with
        {
            Name = node.Name,
            Description = node.Description,
            NodeType = node.NodeType,
            Icon = node.Icon,
            Category = node.Category,
            Order = node.Order,
            Content = node.Content,
            PreRenderedHtml = node.PreRenderedHtml,
            MainNode = RemapExportPath(node.MainNode, root, target),
            State = MeshNodeState.Active,
        };
        return mesh.CreateNode(newNode)
            .Select(_ => 1)
            // Bounded: a CreateNode that neither emits nor errors would stall the import's
            // sequential Concat forever in silence. The timeout routes into the existing
            // tolerant per-node catch below, so one stalled node logs and counts as failed
            // instead of hanging the whole import.
            .Timeout(TimeSpan.FromSeconds(30))
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex, "Import: create failed for {Path}", newPath);
                return Observable.Return(0);
            });
    }

    /// <summary>Rewrites a path from the export root prefix to the target namespace.
    /// <c>root</c>→<c>target</c>, <c>root/x</c>→<c>target/x</c>.</summary>
    private static string RemapExportPath(string path, string root, string target)
    {
        if (string.IsNullOrEmpty(path))
            return path;
        if (string.IsNullOrEmpty(root))
            return string.IsNullOrEmpty(target) ? path : $"{target}/{path}";
        if (string.Equals(path, root, StringComparison.Ordinal))
            return target;
        if (path.StartsWith(root + "/", StringComparison.Ordinal))
            return $"{target}/{path[(root.Length + 1)..]}";
        return path; // outside the export root — leave unchanged (defensive; shouldn't occur)
    }

    /// <summary>The ZIP entry name a content-collection file's bytes are stored at.</summary>
    private static string ExportFileEntryName(string nodePath, string collection, string relPath)
        => $"files/{nodePath}/{collection}/{relPath}";

    /// <summary>A gathered content-collection file held in memory during export.</summary>
    private sealed record ExportedFile(string NodePath, string Collection, string RelPath, byte[] Bytes);

    /// <summary>
    /// Recycles the hub at <paramref name="path"/> by posting a
    /// <see cref="DisposeRequest"/>. The next access re-initialises the hub — which
    /// means a fresh NodeType compile and fresh data loads. Useful after fixing a
    /// broken NodeType or when something is stuck in an inconsistent cached state.
    /// Returns a JSON <c>{status, path}</c> envelope. The caller should wait ~100ms
    /// before re-accessing so the grain teardown completes.
    /// </summary>
    public IObservable<string> Recycle(string path) => Recycle(path, reason: null);

    /// <summary>
    /// Recycles the hub at <paramref name="path"/>, carrying the operator's own
    /// <paramref name="reason"/> into the target's <c>DisposeRequest</c>.
    ///
    /// <para>🚨 An OVERLOAD, not a defaulted parameter, for the reason this file states elsewhere:
    /// a defaulted parameter REPLACES the signature a previously-built module calls. The one-argument
    /// form stays and forwards.</para>
    ///
    /// <para><paramref name="reason"/> is the half a reader of a <c>[QUIESCE-START]</c> cannot
    /// reconstruct. #3712 stopped this verb posting an anonymous teardown, so the line already names
    /// WHO tore the hub down and by which surface; what no framework string can supply is WHAT the
    /// operator was trying to fix. Null keeps exactly the #3712 sentence — the fallback is never
    /// replaced by a blank (#3510).</para>
    /// </summary>
    public IObservable<string> Recycle(string path, string? reason)
    {
        logger.LogInformation("Recycle called with path={Path}", path);

        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return(ToolAnswerJson.Serialize(
                new { status = "Error", message = "path is required" },
                hub.JsonSerializerOptions));

        var resolvedPath = ResolvePath(path);
        if (string.IsNullOrWhiteSpace(resolvedPath))
            return Observable.Return(ToolAnswerJson.Serialize(
                new { status = "Error", message = "path is required" },
                hub.JsonSerializerOptions));

        // Permission gate: recycling disposes the node's hub (DisposeRequest) and forces
        // re-initialization — operationally a write on that node. Require Update on the
        // target so a read-only caller can't bounce other partitions' hubs. With no RLS
        // wired, the default evaluator grants All and behavior is unchanged. Fail closed
        // on evaluator errors/timeouts.
        // 🚨 A bare Take(1) here, deliberately — do NOT "fix" it to TakeDecisionOutsideGate.
        //    Measured: that hop makes NodeTypeCompileParkTest.ParkedNodeType_RecycleRetry_
        //    AfterFix_SettlesOkAndUnparks fail 91s-timeout (7s pass without it). Leaving the
        //    fold's gate also leaves the HUB'S TURN — the caveat #899's own commit records for
        //    WorkspaceCacheEvictionTest — and RecycleCore's DisposeRequest + cache-invalidation
        //    broadcast must stay ordered against the caller's turn, or the recompile that
        //    follows re-runs its source query against a half-invalidated state and matches zero
        //    Code nodes. Export above is the opposite case: its continuation is genuinely
        //    detached work that must leave the gate.
        // 🚨 The tri-state, not a swallow (#2901). The refusal message below is ACTIONABLE — "ask
        // someone with write access" — and a swallow made the tool say it whenever the permission
        // fold merely hiccuped or timed out, sending a caller who already holds Update to go and
        // request it. `.Timeout` cannot help either: it faults on SILENCE, and a fold that
        // COMPLETES without emitting (#2742) sails past it. CheckPermissionOutcome classifies both
        // terminals, so "we could not find out" gets its own answer instead of borrowing the
        // denial's. Still fail-closed: nothing is recycled without a positive verdict.
        return CheckUpdateOutcome(resolvedPath, "Recycle", CaptureCaller())
            // 🚨 THE PRE-FLIGHT MUST ASK THE QUESTION THE OWNER WILL ASK — issue #3121. The check
            // above is a RAW (path, Update) fold, and the owner's delivery gate stopped being that
            // in #3061/#3100: on a definitive denial it re-decides through the node's registered
            // INodeTypeAccessRule, which for every satellite type says "a satellite's write is
            // Update on its MainNode". Until #3121 the disagreement was invisible here, because
            // this whole check was inert on a session hub. Making it live without this line would
            // have introduced a NEW false refusal — an editor entitled via a satellite's MainNode,
            // whom the owner grants, refused by a pre-flight that only knows the raw path.
            //
            // Reached ONLY on a definitive denial, exactly as in AccessControlPipeline, and for the
            // same two reasons: it costs nothing on the granted path (which never reads a node), and
            // it never turns an UNDETERMINED fold into a rule question — "we could not check" must
            // stay "we could not check".
            .SelectMany(outcome =>
            {
                // 🚨 THE LEASE GATE, AFTER THE PERMISSION VERDICT AND BEFORE THE FIRST WRITE
                // (#3510). An operator recycling a package root while that package's install is
                // writing under it strands the install: the root's per-node children go down with
                // it, the writes they owed acks for are never answered
                // (`ADVANCE_WITHOUT_HANDOFF`), the nodeops handler that owed its reply to one of
                // those acks never replies, and the install sits until its own ten-minute bound
                // reports `[FAIL] … install: TimeoutException`. Every automatic recycler has
                // consulted PackageRootInstallLeases since #4009; this verb was the one named hole
                // left open ("it posts directly, so an operator recycling a package root
                // mid-install can still strand that install").
                //
                // 🚨 ORDER IS LOAD-BEARING, both ways. AFTER the permission fold: a caller who may
                // not recycle gets their refusal immediately and never waits on somebody else's
                // install. BEFORE RecycleCore: the release-request stamp is already a WRITE into
                // the root the install is writing, so gating only the DisposeRequest would still
                // let the stamp race the install's own writes.
                //
                // It DEFERS, it does not refuse — the same contract HubRecycleExtensions states:
                // the wait ends on a state that always arrives (the lease is tied to the install's
                // own subscription), nothing is retried, and no bound is widened. The gate is the
                // ONE implementation in HubRecycleExtensions, never a second copy of the rule.
                if (outcome.IsGranted)
                    return hub.WhenNoInstallHoldsRoot(resolvedPath)
                        .SelectMany(_ => RecycleCore(resolvedPath, reason));

                if (outcome.IsUndetermined)
                {
                    logger.LogWarning(
                        "Recycle: the permission fold for {Path} reached NO verdict — reporting it "
                        + "as retryable, not as a denial: {Reason}",
                        resolvedPath, outcome.UndeterminedReason);
                    return Observable.Return(ToolAnswerJson.Serialize(
                        new { status = "Error", path = resolvedPath, message = RecycleUndeterminedMessage },
                        hub.JsonSerializerOptions));
                }

                return Observable.Return(ToolAnswerJson.Serialize(
                    new { status = "Error", path = resolvedPath, message = RecycleDeniedMessage },
                    hub.JsonSerializerOptions));
            });
    }

    /// <summary>
    /// "Reload module M on this instance" (<c>Doc/Architecture/ModuleReload</c>) — or every installed
    /// module when <paramref name="module"/> is blank. Files ONE durable request at
    /// <c>Admin/_ModuleReload/{id}</c>; the instance's executor resolves the newest COMPATIBLE
    /// published version (declared platform floor ≤ the running platform), lands it, activates it —
    /// live when the module can be swapped, otherwise exactly one automatic restart, no approval —
    /// and reports on the request node: the version found, what landed, how it was activated, what
    /// every replica loaded, or why it could not (RED, by name). Returns a JSON
    /// <c>{status, path, message}</c> envelope at once; read the request node for the outcome.
    ///
    /// <para>🚨 Global admins only (<c>IsGlobalAdmin</c> — a platform admin on the Admin partition):
    /// a reload restarts the instance when it cannot swap live. The request is written as System on
    /// the caller's behalf, carrying the caller as <c>RequestedBy</c>; the executor acts only on a
    /// request written that way.</para>
    /// </summary>
    /// <param name="module">The module's entry-assembly name (<c>MeshWeaver.AI</c>) or its package
    /// id; blank reloads every installed module.</param>
    /// <param name="reason">Why — required; carried into the restart announcement and every log line.</param>
    public IObservable<string> ReloadModule(string? module, string? reason)
    {
        logger.LogInformation("ReloadModule called with module={Module}", module ?? "(all)");
        if (string.IsNullOrWhiteSpace(reason))
            return Observable.Return(ToolAnswerJson.Serialize(
                new { status = "Error", message = "a reason is required — it is carried into the restart announcement and every log line" },
                hub.JsonSerializerOptions));
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var caller = (accessService?.Context ?? accessService?.CircuitContext)?.ObjectId;
        return hub.IsGlobalAdmin().Take(1)
            .Catch((Exception _) => Observable.Return(false))
            .SelectMany(admin => admin
                ? ModuleReload.Request(hub, new ModuleReloadRequest
                {
                    Module = module,
                    Reason = reason,
                    RequestedBy = string.IsNullOrWhiteSpace(caller) ? null : caller,
                })
                : Observable.Return(new ModuleReloadTicket(null,
                    "reloading a module requires a platform admin (an admin on the Admin partition) — it can restart this instance")))
            .Select(ticket => ToolAnswerJson.Serialize(ticket.Accepted
                    ? new
                    {
                        status = "Requested",
                        path = ticket.Path,
                        message = "Read the request node: status, items (found / landed / target version), "
                                  + "activation (Live / Restart / NotNeeded), replicas (what each process loaded) and failure.",
                    }
                    : new { status = "Error", path = (string?)null, message = ticket.Refusal ?? "refused" },
                hub.JsonSerializerOptions));
    }

    /// <summary>How long <see cref="UninstallPackage"/> waits for phase 1 to reach its preview.</summary>
    internal static readonly TimeSpan UninstallPreviewBudget = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Uninstalls a package from THIS instance (<c>Doc/Architecture/PackageUninstall</c>), in two
    /// phases. Called with <paramref name="package"/> and <paramref name="reason"/>: files the request
    /// and waits for phase 1 — module retired, hubs closed, install record removed, re-install blocked
    /// — then answers the PREVIEW of what phase 2 would destroy (partitions, store, rows per table,
    /// sync configuration, what cannot be counted) and the EXACT confirmation string. Called with
    /// <paramref name="requestPath"/> and <paramref name="confirmation"/>: records the confirmation;
    /// phase 2 drops the partition storage only when it matches and comes from the requester. No
    /// confirmation: the package stays uninstalled with its data retained.
    ///
    /// <para>🚨 Platform admins only (<c>IsGlobalAdmin</c>), both phases.</para>
    /// </summary>
    /// <param name="package">The package id (phase 1).</param>
    /// <param name="reason">Why — required for phase 1.</param>
    /// <param name="requestPath">The request to confirm (phase 2).</param>
    /// <param name="confirmation">The exact confirmation string the preview named (phase 2).</param>
    public IObservable<string> UninstallPackage(string? package, string? reason, string? requestPath = null, string? confirmation = null)
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var caller = (accessService?.Context ?? accessService?.CircuitContext)?.ObjectId;
        string Error(string message) => ToolAnswerJson.Serialize(new { status = "Error", message }, hub.JsonSerializerOptions);
        IObservable<string> Gate(Func<IObservable<string>> act) =>
            hub.IsGlobalAdmin().Take(1).Catch((Exception _) => Observable.Return(false))
                .SelectMany(admin => admin
                    ? act()
                    : Observable.Return(Error("uninstalling a package requires a platform admin (an admin on the Admin partition)")));

        if (!string.IsNullOrWhiteSpace(requestPath))
            return string.IsNullOrWhiteSpace(confirmation)
                ? Observable.Return(Error("a confirmation is required to drop the partition data — send the exact string the preview named"))
                : Gate(() => PackageUninstall.Confirm(hub, requestPath.Trim(), confirmation,
                        string.IsNullOrWhiteSpace(caller) ? null : caller)
                    .SelectMany(ticket => ticket is { Accepted: true, Path: { } confirmed }
                        ? AwaitUninstall(confirmed, r => PackageUninstallStatus.IsTerminal(r.Status) || r.ConfirmationRefusal is not null)
                        : Observable.Return(Error(ticket.Refusal ?? "refused"))));

        if (string.IsNullOrWhiteSpace(package) || string.IsNullOrWhiteSpace(reason))
            return Observable.Return(Error("a package id and a reason are required"));
        return Gate(() => PackageUninstall.Request(hub, new PackageUninstallRequest
            {
                Package = package,
                Reason = reason,
                RequestedBy = string.IsNullOrWhiteSpace(caller) ? null : caller,
            })
            .SelectMany(ticket => ticket is { Accepted: true, Path: { } filed }
                ? AwaitUninstall(filed, r => PackageUninstallStatus.IsTerminal(r.Status)
                                             || r.Status == PackageUninstallStatus.AwaitingConfirmation)
                : Observable.Return(Error(ticket.Refusal ?? "refused"))));
    }

    private IObservable<string> AwaitUninstall(string path, Func<PackageUninstallRequest, bool> until)
    {
        var access = hub.ServiceProvider.GetRequiredService<AccessService>();
        return access.RunAsSystem(() => hub.GetMeshNodeStream(path))
            .Select(n => n.ContentAs<PackageUninstallRequest>(hub.JsonSerializerOptions))
            .OfType<PackageUninstallRequest>()
            .Where(until)
            .Take(1)
            .Timeout(UninstallPreviewBudget)
            .Select(r => ToolAnswerJson.Serialize(new
            {
                status = r.Status,
                path,
                package = r.Package,
                module = r.Module,
                moduleOutcome = r.ModuleOutcome,
                partitions = r.Partitions,
                confirmationRequired = r.Status == PackageUninstallStatus.AwaitingConfirmation ? r.ConfirmationRequired : null,
                confirmationRefusal = r.ConfirmationRefusal,
                failure = r.Failure,
                message = r.Status switch
                {
                    PackageUninstallStatus.AwaitingConfirmation =>
                        $"UNINSTALLED, data RETAINED. To DROP the data listed in partitions (irreversible), call again with "
                        + $"requestPath='{path}' and confirmation='{r.ConfirmationRequired}'.",
                    PackageUninstallStatus.Done when r.Partitions.SelectMany(p => p.UnconfirmedProcesses ?? []).ToList() is { Count: > 0 } left =>
                        "uninstalled and its partition storage dropped, but NOT confirmed gone from memory on "
                        + $"{string.Join(", ", left)}: such a process may still show the deleted content until it restarts",
                    PackageUninstallStatus.Done when r.Partitions.All(p => p.UnconfirmedProcesses is not null) =>
                        "uninstalled and its partition storage dropped; every running process confirmed it is gone",
                    PackageUninstallStatus.Done =>
                        "uninstalled and its partition storage dropped; whether every process stopped serving it was not recorded",
                    _ => r.Failure ?? r.Status,
                },
            }, hub.JsonSerializerOptions))
            .Catch((Exception ex) => Observable.Return(ToolAnswerJson.Serialize(
                new { status = "Pending", path, message = $"the request is still running ({ex.Message}) — read {path}" },
                hub.JsonSerializerOptions)));
    }

    /// <summary>
    /// "Reboot this instance" (<c>Doc/Architecture/InstanceReboot</c>, policy <c>instance-reboot</c>) —
    /// bring it to a known-good, NEWEST state in one step. Files ONE durable request at
    /// <c>Admin/_Reboot/{id}</c>; the instance's executor then, in order and each step reported on the
    /// request with a named reason when skipped or failed: syncs every GitSynced module source to its
    /// branch HEAD, lands the newest compatible version of every installed module, picks the newest
    /// image its update policy admits, takes ONE roll/restart that activates all of it, and verifies
    /// every process booted after it (health readings plus a thread-start smoke check) — RED with the
    /// named failure otherwise. Returns a JSON <c>{status, path, message}</c> envelope at once.
    ///
    /// <para>🚨 Global admins only (<c>IsGlobalAdmin</c>). The caller's own call IS the signature — no
    /// second approver — and the request records who (<c>requestedBy</c>).</para>
    /// </summary>
    /// <param name="reason">Why — required; carried into the restart announcement and every log line.</param>
    /// <param name="wedged">The instance is wedged: the image step does not wait for a dependent-suite verdict (and says so).</param>
    public IObservable<string> RebootInstance(string? reason, bool wedged = false)
    {
        logger.LogInformation("RebootInstance called (wedged={Wedged})", wedged);
        if (string.IsNullOrWhiteSpace(reason))
            return Observable.Return(ToolAnswerJson.Serialize(
                new { status = "Error", message = "a reason is required — it is carried into the restart announcement and every log line" },
                hub.JsonSerializerOptions));
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var caller = (accessService?.Context ?? accessService?.CircuitContext)?.ObjectId;
        return hub.IsGlobalAdmin().Take(1)
            .Catch((Exception _) => Observable.Return(false))
            .SelectMany(admin => admin
                ? InstanceReboot.Request(hub, new InstanceRebootRequest
                {
                    Reason = reason,
                    RequestedBy = string.IsNullOrWhiteSpace(caller) ? null : caller,
                    Trigger = InstanceRebootTrigger.Person,
                    Wedged = wedged,
                })
                : Observable.Return(new InstanceRebootTicket(null,
                    "rebooting an instance requires a platform admin (an admin on the Admin partition) — it restarts this instance")))
            .Select(ticket => ToolAnswerJson.Serialize(ticket.Accepted
                    ? new
                    {
                        status = "Requested",
                        path = ticket.Path,
                        message = "Read the request node: status (Preparing / AwaitingRestart / Done / Failed), steps "
                                  + "(Sync, Modules, Image, Restart, Verify — each Ok / Skipped / Failed with its reason), "
                                  + "modules, targetImage, replicas (each booted process's checks) and failure.",
                    }
                    : new { status = "Error", path = (string?)null, message = ticket.Refusal ?? "refused" },
                hub.JsonSerializerOptions));
    }

    /// <summary>
    /// The Update pre-flight a verb takes on its own path — the raw <c>(path, Update)</c> fold, bounded,
    /// with an unfinished fold classified <see cref="PermissionCheckOutcome.Undetermined(string)"/>, and a
    /// DEFINITIVE denial re-decided through the node's <c>INodeTypeAccessRule</c> exactly as the owner's
    /// delivery gate does (#3121). One implementation, so Recycle and Patch's no-change answer cannot
    /// drift into asking different questions.
    /// </summary>
    /// <param name="resolvedPath">The target, already resolved.</param>
    /// <param name="verb">The verb asking, for the log and the undetermined reason.</param>
    /// <param name="caller">The caller captured at the verb's public entry — the identity the
    /// decision is about. Never re-read here: this is subscribed inside continuations, where the
    /// ambient identity is the delivering thread's (MeshWeaver#6570).</param>
    private IObservable<MeshWeaver.Mesh.Security.PermissionCheckOutcome> CheckUpdateOutcome(
        string resolvedPath, string verb, AccessContext caller) =>
        hub.CheckPermissionOutcome(resolvedPath, UserIdOf(caller), MeshWeaver.Mesh.Security.Permission.Update)
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(10))
            .Catch((Exception ex) => Observable.Return(
                MeshWeaver.Mesh.Security.PermissionCheckOutcome.Undetermined(
                    $"the permission check for {verb} on '{resolvedPath}' did not complete: "
                    + $"{ex.GetType().Name}")))
            .SelectMany(outcome => outcome.IsGranted || outcome.IsUndetermined
                ? Observable.Return(outcome)
                : ReconsiderUpdateThroughNodeTypeRule(resolvedPath, verb, caller));

    /// <summary>
    /// Re-decides a DENIED Update pre-flight (<see cref="Recycle(string)"/>, Patch's no-change answer) through the target node's own
    /// <c>INodeTypeAccessRule</c> — the same second opinion <c>AccessControlPipeline</c> takes since
    /// #3061, built from the same <c>NodeTypeAccessRuleGate</c> helpers so the two seams cannot
    /// drift into asking different questions.
    ///
    /// <para>Every terminal is the honest one: no rule governs the type (or nothing is served at the
    /// path) leaves the standard check's <see cref="PermissionCheckOutcome.Denied"/> standing, and a
    /// read that FAULTS is <see cref="PermissionCheckOutcome.Undetermined(string)"/> — a storage
    /// blip must not be reported as a refusal nobody established. Undetermined carries
    /// <c>IsGranted = false</c>, so the caller fails closed on every leg.</para>
    /// </summary>
    /// <param name="resolvedPath">The target, already resolved.</param>
    /// <param name="verb">The verb asking, for the log.</param>
    /// <param name="caller">The caller captured at the verb's public entry.</param>
    private IObservable<MeshWeaver.Mesh.Security.PermissionCheckOutcome> ReconsiderUpdateThroughNodeTypeRule(
        string resolvedPath, string verb, AccessContext caller)
    {
        // Update is in the CRUD set SubjectOperationFor maps, so this is never null in practice —
        // it is asked rather than assumed so that a change to that mapping cannot silently make
        // this seam decide an operation no rule can speak for.
        if (NodeTypeAccessRuleGate.SubjectOperationFor(MeshWeaver.Mesh.Security.Permission.Update)
            is not { } operation)
            return Observable.Return(MeshWeaver.Mesh.Security.PermissionCheckOutcome.Denied);

        return NodeTypeAccessRuleGate.ReadSubjectNode(hub, resolvedPath)
            .SelectMany(node =>
            {
                if (node is null
                    || NodeTypeAccessRuleGate.Find(hub, node.NodeType, operation) is not { } rule)
                    return Observable.Return(MeshWeaver.Mesh.Security.PermissionCheckOutcome.Denied);

                var context = new NodeValidationContext
                {
                    Operation = operation,
                    Node = node,
                    AccessContext = caller,
                };
                logger.LogDebug(
                    "{Verb}: Update on {Path} was denied by the standard check — re-deciding "
                    + "through the {NodeType} access rule, which governs this node type",
                    verb, resolvedPath, node.NodeType);
                return NodeTypeAccessRuleGate.EvaluateUnlessLocked(hub, rule, context, UserIdOf(caller), logger);
            })
            .Catch((Exception ex) =>
            {
                logger.LogWarning(ex,
                    "{Verb}: could not read the node at {Path} to apply its node-type access rule "
                    + "— reporting UNAVAILABLE rather than a denial nobody established",
                    verb, resolvedPath);
                return Observable.Return(MeshWeaver.Mesh.Security.PermissionCheckOutcome.Undetermined(
                    $"the node at '{resolvedPath}' could not be read to apply its node-type access "
                    + $"rule ({ex.GetType().Name})"));
            });
    }

    /// <summary>
    /// The one sentence <see cref="Recycle(string)"/> says when access was EVALUATED and the answer is "no"
    /// — whoever reached it, the caller's own pre-flight or the owning hub's delivery gate.
    ///
    /// <para>ONE constant, deliberately: those are two different evaluators at two different
    /// moments (see <see cref="IsWriteDenial"/>), and a caller who was refused should not be able
    /// to tell them apart, nor be told two different things about the same fact. It is actionable
    /// because a denial IS actionable — the caller cannot fix it themselves and the useful next
    /// step is to ask someone who can. Nothing else in this operation may reuse it: an
    /// unevaluated check gets <see cref="RecycleUndeterminedMessage"/>.</para>
    ///
    /// <para><b>i18n.</b> Deliberately NOT localised — this is a JSON envelope field on the machine
    /// tool surface (MCP / REST / CLI), consumed by an agent runtime that reasons about it and
    /// renders its own text to the human. Localising it here would translate a string on the model
    /// side of the line AGENTS.md draws around tool-facing text, and would make the answer depend
    /// on which locale happened to be attached to the session. The human-facing surfaces render
    /// their own refusal (the portal's typed error card, via <c>AreaErrorClassifier</c>), and that
    /// one IS localised.</para>
    /// </summary>
    /// <summary>
    /// What <see cref="Compile"/> says when the caller is definitively refused (issue #3128).
    /// Names the permission by the name it has in the role table, so the reader can ask for the
    /// right thing — <c>Compile</c> is what Editor carries and Viewer does not.
    /// </summary>
    internal const string CompileDeniedMessage =
        "Compile requires Compile permission on the target NodeType — it schedules a Roslyn build "
        + "and records an activity under the node. Ask someone with editor access to the node (or a "
        + "platform admin) to do it.";

    /// <summary>
    /// What <see cref="Compile"/> says when the permission check reached NO verdict. Says the
    /// opposite thing to <see cref="CompileDeniedMessage"/> on purpose: retry, do not go asking for
    /// a permission you may well already hold. Twin of <see cref="RecycleUndeterminedMessage"/>.
    /// </summary>
    internal const string CompileUndeterminedMessage =
        "Compile could not be authorized because the permission check did not complete — this is "
        + "not a statement about your access. Try again in a moment.";

    /// <summary>
    /// What <see cref="Recycle(string)"/> says on a definitive denial. It names who CAN act, and
    /// deliberately no longer offers "a platform admin": a global admin is a platform admin, not a
    /// data superuser, so it holds no standing Update on a space or on a system-owned partition
    /// such as <c>Hosting</c> — sending the caller there sent them to someone who is refused the
    /// same way. The platform's own recycles for those types are named instead.
    /// </summary>
    internal const string RecycleDeniedMessage =
        "Recycle requires Update permission on the target node — it disposes the node's hub and "
        + "forces re-initialization. Ask someone with write access to the node to do it. A platform "
        + "admin holds no standing write on a space or a system-owned partition (e.g. Hosting): "
        + "types there are recycled by the platform itself — on a package install or update, and "
        + "on a roll. See Doc/Architecture/StaleStateUntilRecycle.";

    /// <summary>
    /// What <see cref="Recycle(string)"/> says when the permission check reached NO verdict. Says the
    /// opposite thing to <see cref="RecycleDeniedMessage"/> on purpose: retry, do not go asking
    /// for rights you may already hold (#974).
    /// </summary>
    internal const string RecycleUndeterminedMessage =
        "Could not determine whether you may recycle this node — the permission check did not "
        + "complete. This is a temporary condition, not a refusal: try again in a moment.";

    /// <summary>
    /// Classifies a WRITE fault into "the mesh reached a verdict and it is no" versus everything
    /// else — the write-side twin of <see cref="NodeReadOutcome.FromReadFailure"/>, and decided on
    /// the TYPED failure, never by pattern-matching a message (which drifts the moment someone
    /// rewords a banner).
    ///
    /// <para><b>Why an exception type is a sound verdict test here.</b>
    /// <see cref="UnauthorizedAccessException"/> is minted on the write path in exactly one
    /// situation: a <see cref="DeliveryFailure"/> carrying <see cref="ErrorType.Unauthorized"/>,
    /// which <c>AccessControlPipeline</c> posts only after its permission fold reached a DECISIVE
    /// denial. The fold's other two terminals are deliberately NOT this type — an undetermined fold
    /// answers <see cref="ErrorType.Unavailable"/> and a hub that is going away answers
    /// <see cref="ErrorType.ShuttingDown"/> — and <c>MeshNodeStreamHandle.UpdateRemote</c> keeps
    /// that split, raising <c>MeshNodeStreamException</c> for them. So the tri-state survives the
    /// hop as a type distinction, and this predicate reads the verdict half of it.</para>
    ///
    /// <para>🚨 <b>The default is NOT a denial.</b> An unrecognised fault is by definition one we
    /// have not reasoned about, and the safe direction is the one that does not accuse: a false
    /// "transient" costs a retry, while a false "you lack permission" sends a correctly-entitled
    /// caller to request rights they already hold — the exact lie #974 removed from the pipeline
    /// and #2901 removed from this file's own pre-flight.</para>
    ///
    /// <para>The chain is walked because the write path wraps: a denial that arrives after
    /// <c>UpdateRemote</c>'s response bound is dispatched through
    /// <c>LatePatchResponseRegistry</c> and can reach the caller nested.</para>
    /// </summary>
    /// <param name="error">The fault the write terminated with.</param>
    /// <returns>True only when the mesh decided the caller may not write.</returns>
    internal static bool IsWriteDenial(Exception error)
    {
        for (var e = error; e is not null; e = e.InnerException)
        {
            if (e is UnauthorizedAccessException)
                return true;
            if (e is DeliveryFailureException { Failure.ErrorType: ErrorType.Unauthorized })
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="error"/> is the mesh's decided "no" for the caller — the same typed
    /// test as <see cref="IsWriteDenial"/>, read on the READ side: a caller-facing read that was
    /// refused answers what an absent path answers, so naming the refusal would disclose that
    /// something exists at the path.
    /// </summary>
    /// <param name="error">The fault the read terminated with.</param>
    internal static bool IsAccessDenial(Exception error) => IsWriteDenial(error);

    /// <summary>
    /// The <c>DisposeRequest.Reason</c> an operator recycle carries — the framework's own sentence
    /// (#3712), plus the operator's <paramref name="operatorReason"/> when they gave one.
    /// </summary>
    /// <remarks>
    /// 🚨 Pure and named so both directions are testable without driving the permission fold, the
    /// lease gate and the change feed: that a supplied reason SURVIVES, and that an absent one still
    /// produces the #3712 sentence rather than a blank. A blank is the exact failure #3510 measured
    /// at six occurrences and four bake seals, so "the fallback is not silently replaced" is the
    /// half that most needs a test.
    /// </remarks>
    internal static string RecycleReason(string resolvedPath, string? operatorReason)
    {
        var framework =
            $"MeshOperations.Recycle: an operator asked for '{resolvedPath}' "
            + "to be recycled (the Recycle tool / Compile button), which "
            + "stamps a release request and then tears the hub down so the "
            + "next access reactivates it";
        return string.IsNullOrWhiteSpace(operatorReason)
            ? framework
            : $"{framework}. The operator's reason: {SanitizeReason(operatorReason)}";
    }

    /// <summary>Longest operator reason carried onto the line. Generous for a sentence, short
    /// enough that one caller cannot push the framework's own text out of a reader's view.</summary>
    private const int MaxOperatorReasonLength = 300;

    /// <summary>
    /// Flattens an operator-supplied reason to something that can only ever contribute to the ONE
    /// log line it belongs on.
    /// </summary>
    /// <remarks>
    /// 🚨 A LOG-FORGERY PRIMITIVE, not a formatting nicety. This string is rendered into the
    /// target's <c>[QUIESCE-START]</c> line, and the log-incident filer fingerprints on the RENDERED
    /// line — so a reason of <c>"routine\nfail: MeshWeaver.Something[0] …"</c> appends a second
    /// entry that reads exactly like a real one from another component, and can mint an incident.
    /// Anything able to reach a recycle surface could write arbitrary lines into the log.
    /// <c>Trim()</c> alone does not touch embedded breaks, which is what made it insufficient.
    ///
    /// <para>Every line break AND every other control character collapses to a single space:
    /// a lone <c>\r</c>, a vertical tab and <c>\u0085</c> all start a new line in one renderer or
    /// another, so enumerating the ones that do would be a list to get wrong. Length is bounded for
    /// the same reason the masking exists — one caller must not be able to push the framework's own
    /// sentence out of view.</para>
    /// </remarks>
    internal static string SanitizeReason(string reason)
    {
        var flattened = new string(reason.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        // Collapse the runs the substitution just created, so a pasted block does not arrive as a
        // corridor of spaces.
        flattened = string.Join(' ', flattened.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return flattened.Length <= MaxOperatorReasonLength
            ? flattened
            : flattened[..MaxOperatorReasonLength] + "… (truncated)";
    }

    private IObservable<string> RecycleCore(string resolvedPath, string? reason)
    {
        try
        {
            // Trigger a fresh compile through the RELEASE-REQUEST seam — stamp
            // RequestedReleaseAt (+ Force) on the NodeType MeshNode, exactly what the
            // UI Compile button writes. The per-NodeType hub's
            // InstallReleaseRequestWatcher UN-PARKS the type in the
            // NodeTypeCompileParkRegistry (a deliberate retry is the single un-park
            // trigger) and promotes the request to CompilationStatus = Pending; the
            // CompileWatcher then runs Roslyn — the MeshNode IS the cache, so we
            // don't need a side cache to invalidate.
            // 🚨 Never flip CompilationStatus = Pending directly: a direct flip
            // bypasses the un-park seam, so a parked (terminally failed) type swallows
            // the trigger in the compile watcher's parked short-circuit and wedges at
            // Pending (2026-07-16 memex Reinsurance/Layer + BusinessRules/Scope).
            //
            // 🚨 THE STAMP MUST LAND BEFORE THE DISPOSE — sequence it, never race it.
            // This used to be a fire-and-forget .Subscribe() followed immediately by the
            // DisposeRequest below, which left the two ordered only by the fact that both
            // were issued inside the caller's hub turn. That is an invariant nothing
            // enforced: when the dispose won, the reactivated hub re-ran its source query
            // against a half-invalidated state, matched ZERO Code nodes and recompiled the
            // PRE-FIX source — the type then settled at Error with the old diagnostics and
            // stayed parked, which is precisely the "matches zero Code nodes" failure the
            // permission gate's Take(1) comment above describes. Chaining the dispose onto
            // the write's completion makes the ordering explicit and turn-independent.
            // (Found via NodeTypeCompileParkTest.ParkedNodeType_RecycleRetry_AfterFix_
            // SettlesOkAndUnparks, which failed ~20-40% once #2748 stopped resuming test
            // continuations inline on the signalling thread and so stopped accidentally
            // holding this ordering.)
            // Emits the tool's ANSWER when the owner REFUSED the stamp — a verdict, so this is where
            // the operation ends and the hub is NOT disposed — or null when the recycle may proceed.
            var stampRefusal = hub.GetWorkspace().GetMeshNodeStream(resolvedPath).Update(curr =>
                    IsNodeTypeNode(curr)
                        ? WithReleaseRequest(curr, DateTimeOffset.UtcNow)
                        : curr)
                .Take(1)
                .Timeout(TimeSpan.FromSeconds(30))
                .Select(_ => (string?)null)
                .Catch((Exception ex) =>
                {
                    // 🚨 A DENIAL IS NOT A TRANSIENT FAULT. A caller who may not write this node
                    // may not tear its hub down either: the stamp and the dispose are two halves
                    // of ONE authorised operation, and proceeding after the write was refused
                    // hands an unauthorised caller the destructive half for free. It happened on
                    // memex 2026-08-30 17:11:21Z — an operator without Update on a GitSynced
                    // module space called Recycle, the access pipeline correctly refused the
                    // stamp, and this Catch disposed the hub anyway; the NodeType then had no
                    // release request to act on and its watcher went silent. Refusing outright
                    // leaves the caller exactly where they started, which is the right outcome
                    // for someone who was not permitted to change anything.
                    //
                    // 🚨 AND THE REFUSAL IS AN ANSWER, NOT A FAULT — issue #3121. This arm used to
                    // re-raise (`Observable.Throw<bool>(ex)`), and nothing above it translated the
                    // fault: it travelled out of Recycle, out of MeshOperations, and hit the tool
                    // transport's ONE Task bridge (McpToolResult.AsToolResult, in
                    // MeshWeaver.Plugins), where the MCP SDK logged it as `"recycle" threw an
                    // unhandled exception` with a stack trace. The caller could not tell "you were
                    // refused" from "the tool is broken" — the exact refusal-legibility failure the
                    // 2026-08-30 fix closed on the UI surface, still open on this one. A denial is
                    // something the mesh DECIDED; deciding is the operation succeeding at its job,
                    // so it is rendered in the operation's own envelope, in the same words the
                    // pre-flight denial uses. Nothing is swallowed: the log line below is unchanged,
                    // and every non-denial keeps its own separate answer.
                    if (IsWriteDenial(ex))
                    {
                        logger.LogWarning(ex,
                            "Recycle REFUSED for {Path}: the release-request stamp was DENIED, so the "
                            + "hub is NOT disposed — a caller who may not write this node may not "
                            + "recycle it either. Nothing was changed.",
                            resolvedPath);
                        return Observable.Return<string?>(ToolAnswerJson.Serialize(
                            new { status = "Error", path = resolvedPath, message = RecycleDeniedMessage },
                            hub.JsonSerializerOptions));
                    }

                    // Anything else IS transient (a timeout, an owner mid-move): the hub bounce is
                    // still worth doing — it is the caller's actual ask, and they were allowed to
                    // ask — and the compile trigger is recoverable by a second Recycle/Compile.
                    // Surface it in the log rather than silently degrading to the old racy
                    // behaviour.
                    //
                    // 🚨 This leg must NOT borrow the denial's words. "We could not evaluate access"
                    // and "you lack permission" are different answers (#974, #3017): a transient
                    // owner fault that told the caller to go ask for permissions would send a
                    // correctly-entitled user chasing rights they already hold. It stays a proceed.
                    logger.LogWarning(ex,
                        "Recycle: failed to stamp release request for {Path} — disposing the hub anyway",
                        resolvedPath);
                    return Observable.Return<string?>(null);
                });

            return stampRefusal.Select(refusal =>
            {
                if (refusal is not null)
                    return refusal;

                var changeFeed = hub.ServiceProvider.GetService<IMeshChangeFeed>();
                if (changeFeed != null)
                {
                    var segments = resolvedPath.Split('/');
                    var id = segments.Length > 0 ? segments[^1] : resolvedPath;
                    var ns = segments.Length > 1 ? string.Join("/", segments[..^1]) : "";
                    changeFeed.Publish(new MeshChangeEvent(
                        Namespace: ns,
                        Id: id,
                        Path: resolvedPath,
                        Kind: MeshChangeKind.Updated,
                        NodeType: MeshNode.NodeTypePath,
                        Version: 0,
                        Timestamp: DateTimeOffset.UtcNow));
                }

                // 🚨 NAMED, never anonymous (#3712). This was the ONE production poster of a
                // DisposeRequest that stated no Reason, so every hub it recycled printed
                // "reason not stated by the caller" — and an operator recycle is exactly the
                // cause a reader of a [QUIESCE-START] or a [DISPOSE-DISCARD] cannot otherwise
                // distinguish from a NodeType rebind or an owner's cascade. #3510 lists this
                // call site as an ungated disposer for the same reason: it is the one teardown
                // that comes from OUTSIDE the framework's own lifecycle, so it is the one whose
                // attribution a log cannot reconstruct.
                // 🚨 OFF-ROUTER ISSUING (#4463), exactly as PackageInstaller.SettleRetypedRoot and
                // the MoveNodeRequest above already do. `hub` here is whatever hub constructed this
                // facade, and for the AI/agent surface that is the DI-injected IMessageHub — which
                // in the mesh's ROOT container IS the ROUTER. Posting there stamps the teardown
                // `Sender = mesh/{id}` and makes the router an END of a work delivery: measured in
                // production 2026-09-16 01:10:13Z as `ROUTER_TRAFFIC ORIGIN: DisposeRequest was
                // POSTED with the mesh hub as sender … target: Hosting/Triage/ci-failure/…`, with
                // this exact frame on top. Node-hub lifecycle then competes with routing on the
                // router's single-threaded action block, which is the 2026-06-11 portal wedge's
                // shape. NodeOperationIssuingHub is the IDENTITY FUNCTION for every hub whose
                // address type is not the mesh type, so the MCP/session/portal callers that
                // dominate this surface are byte-for-byte unaffected.
                hub.NodeOperationIssuingHub()
                    .Post(
                        new DisposeRequest
                        {
                            Reason = RecycleReason(resolvedPath, reason),
                        },
                        o => o.WithTarget(new Address(resolvedPath)));
                return ToolAnswerJson.Serialize(
                    new
                    {
                        status = "Recycled",
                        path = resolvedPath,
                        message = "DisposeRequest posted + cache invalidation broadcast via MeshChangeFeed. A NodeType's recycle cascades to its dependency network (the NodeTypes sharing its sources and every instance of each): only the activations that EXIST are torn down, nothing is instantiated to be recycled. Wait ~100ms before the next access."
                    },
                    hub.JsonSerializerOptions);
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error recycling {Path}", resolvedPath);
            return Observable.Return(ToolAnswerJson.Serialize(
                new { status = "Error", path = resolvedPath, message = ex.Message },
                hub.JsonSerializerOptions));
        }
    }

    /// <summary>
    /// Returns compilation diagnostics for a NodeType or an instance of one.
    /// </summary>
    public IObservable<string> GetDiagnostics(string path)
    {
        logger.LogInformation("GetDiagnostics called with path={Path}", path);

        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return(ToolAnswerJson.Serialize(
                new { status = "Error", message = "path is required" },
                hub.JsonSerializerOptions));

        var resolvedPath = ResolvePath(path);
        var meshConfig = hub.ServiceProvider.GetService<MeshConfiguration>();

        // Diagnostics are read directly off the NodeType MeshNode — the
        // owner-driven status/error/timestamps live on NodeTypeDefinition,
        // populated by the per-NodeType hub's CompileWatcher.
        return FetchNode(resolvedPath, CaptureCaller()).SelectMany(outcome =>
            {
                // Diagnostics answer "what is wrong with this NodeType?". A read that reached no
                // verdict must say so — the "Unknown / Not found" reply below would otherwise
                // point the caller at the node's existence instead of at the degradation (#974).
                if (outcome.IsUnavailable)
                    return Observable.Return(ToolAnswerJson.Serialize(
                        new
                        {
                            status = "Unavailable",
                            message = UnavailableMessage(resolvedPath, outcome.UnavailableReason!)
                        },
                        hub.JsonSerializerOptions));

                var node = outcome.Node;
                // Match LookupCompilationError: node.Content arrives as JsonElement
                // when the per-node hub doesn't have NodeTypeDefinition in its
                // TypeRegistry, so check NodeType==MeshNode.NodeTypePath as fallback.
                var isNodeTypeDef = node?.Content is Graph.Configuration.NodeTypeDefinition
                    || (node is not null && string.Equals(node.NodeType, MeshNode.NodeTypePath, StringComparison.Ordinal));
                var nodeTypePath = isNodeTypeDef ? node!.Path : node?.NodeType;

                if (string.IsNullOrEmpty(nodeTypePath))
                    return Observable.Return(ToolAnswerJson.Serialize(
                        new { status = "Unknown", message = $"Not found: {resolvedPath}" },
                        hub.JsonSerializerOptions));

                // Fast path: the input node already IS the NodeType MeshNode
                // AND its compile has settled (Ok/Error). Compiling/Pending/Unknown
                // states fall through to the stream so we wait for the
                // CompileWatcher's write-back instead of returning a stale snapshot.
                if (isNodeTypeDef
                    && node!.Content is Graph.Configuration.NodeTypeDefinition ownDef
                    && IsSettled(ownDef))
                    return Observable.Return(FormatDiagnosticsFromDef(ownDef, nodeTypePath));

                // Static fast path: NodeType registered via AddMeshNodes — there is
                // no per-NodeType hub or persisted MeshNode, so the runtime status
                // is implicit Ok (its HubConfiguration is bundled with the framework).
                if (hub.ServiceProvider.FindStaticNode(nodeTypePath) is not null)
                    return Observable.Return(FormatDiagnostics(
                        CompilationStatus.Ok, nodeTypePath,
                        error: null, startedAt: null, lastCompiledAt: null,
                        hub.JsonSerializerOptions,
                        publishedAssemblyMvid: null,
                        ResolveContentType(nodeTypePath)));

                // Slow path: subscribe to the NodeType's live stream and wait for
                // the CompileWatcher to settle. Where(settled).Take(1) keeps the
                // read in lockstep with the writer; without it we'd race against
                // the Compiling → Ok/Error write-back and return stale state.
                var typeStream = hub.GetWorkspace().GetMeshNodeStream(nodeTypePath);
                return typeStream
                    // JsonElement-tolerant settle check: a degraded NodeType node (Content
                    // stayed a JsonElement because the per-node hub's TypeRegistry lacked the
                    // NodeTypeDefinition $type) still satisfies the wait, instead of hanging to
                    // the 5s timeout and then reporting "Unknown".
                    .Where(n => IsSettled(ReadCompilationStatusFromNode(n)))
                    .Take(1)
                    // 🚨 #576 — DON'T settle-wait into a LIE. A compile that is genuinely
                    // in flight cannot settle inside this budget, and the timeout used to
                    // fall through to the null-node path → `{status:"Unknown", message:
                    // "NodeType '…' has no definition"}`. That is the opposite of the truth
                    // (the definition exists; its compile is RUNNING) and it made the
                    // Compiling + elapsedMs branch of FormatDiagnostics unreachable for the
                    // one state it was written for. On expiry, fall back to the CURRENT
                    // snapshot — Compiling reports as Compiling with its elapsed time,
                    // Pending as Pending — and only a node that cannot be read at all
                    // (its own bounded read fails) still reports Unknown.
                    .Timeout(TimeSpan.FromSeconds(5),
                        typeStream.Take(1).Timeout(TimeSpan.FromSeconds(5)))
                    .Catch<MeshNode?, Exception>(_ => Observable.Return<MeshNode?>(null))
                    .Select(typeNode =>
                    {
                        var def = typeNode.ContentAs<Graph.Configuration.NodeTypeDefinition>(hub.JsonSerializerOptions);
                        if (def is not null)
                            return FormatDiagnosticsFromDef(def, nodeTypePath);
                        // Degraded JsonElement content: format from the tolerant readers so a
                        // settled-but-degraded node reports its real status/error rather than
                        // "has no definition".
                        var status = ReadCompilationStatusFromNode(typeNode);
                        if (status is not null)
                            return FormatDiagnostics(status.Value, nodeTypePath,
                                ReadCompilationError(typeNode),
                                // An in-flight compile on a degraded node still reports its
                                // elapsed time — same tolerant reader the Compile tool uses.
                                startedAt: status == CompilationStatus.Compiling
                                    ? ReadCompileStartedAt(typeNode)
                                    : null,
                                lastCompiledAt: null,
                                hub.JsonSerializerOptions,
                                publishedAssemblyMvid: null,
                                // 🚨 This is the branch that most needs it: the node's own content
                                // stayed a JsonElement, so the question "which assembly would this
                                // type have come from" is exactly what the reader is asking.
                                ResolveContentType(nodeTypePath));
                        return WithContentType(
                            ToolAnswerJson.Serialize(
                                new { status = "Unknown", message = $"NodeType '{nodeTypePath}' has no definition" },
                                hub.JsonSerializerOptions),
                            ContentTypeBlock(ResolveContentType(nodeTypePath)),
                            hub.JsonSerializerOptions);
                    });
            });
    }

    /// <summary>
    /// True when the NodeType's <see cref="NodeTypeDefinition.CompilationStatus"/>
    /// has reached a terminal state (<see cref="CompilationStatus.Ok"/>,
    /// <see cref="CompilationStatus.Error"/> or
    /// <see cref="CompilationStatus.Unavailable"/>). Pending and Compiling are
    /// transient — readers should keep waiting for the watcher's settle
    /// write rather than report a half-baked state.
    /// </summary>
    private static bool IsSettled(Graph.Configuration.NodeTypeDefinition def)
        => IsSettled(def.CompilationStatus);

    /// <summary>
    /// Settled check over a raw <see cref="CompilationStatus"/> read via the
    /// JsonElement-tolerant <see cref="ReadCompilationStatusFromNode"/> — so a
    /// settled-but-DEGRADED node (Content stayed a JsonElement because the per-node
    /// hub's TypeRegistry lacked the NodeTypeDefinition <c>$type</c>) still satisfies
    /// the compile-settle wait instead of hanging until the 5s timeout.
    /// </summary>
    private static bool IsSettled(CompilationStatus? status)
        => status is CompilationStatus.Ok
                  or CompilationStatus.Error
                  // Terminal too: a driver already gave up determining the state, so no
                  // further write is coming and a waiter would hang out its whole budget.
                  or CompilationStatus.Unavailable;

    /// <summary>
    /// 🚨 <b>WHICH ASSEMBLY this NodeType's content type resolves to in THIS process</b> (#4158,
    /// ask 2). Read from the live <see cref="IMeshContentTypeRegistry"/>, not from the node's
    /// record: `mvid` on the reply below is the identity a BUILD produced, and when two builds of
    /// one assembly name are in the process those are different statements. Never <c>null</c> —
    /// "there is no registry here" and "the registry has no type for this NodeType" are two
    /// printed answers, because reading a missing block as "fine" is the mistake this exists to
    /// stop.
    /// </summary>
    private ResolvedContentType ResolveContentType(string nodeTypePath)
        => ResolvedContentType.Of(
            hub.ServiceProvider.GetService<IMeshContentTypeRegistry>(), nodeTypePath);

    private string FormatDiagnosticsFromDef(
        Graph.Configuration.NodeTypeDefinition def, string nodeTypePath)
    {
        // 🚨 THE SCOPED STATUS, not the raw field (#3472). `Ok` is a claim scoped to
        // NodeTypeDefinition.CompiledFrameworkVersion, and reporting the verdict without its
        // scope is what let two CRM types answer green for two and a half hours while every one
        // of their per-instance hubs was dead. NodeTypeBuildIdentity.ReportedStatus is the one
        // function that folds the pair; it derives, it never writes, so two replicas on two
        // images each answer honestly about THEMSELVES instead of overwriting each other.
        var status = NodeTypeBuildIdentity.ReportedStatus(def) ?? CompilationStatus.Unknown;
        return FormatDiagnostics(
            status,
            nodeTypePath,
            error: status is CompilationStatus.Error or CompilationStatus.Unavailable
                ? def.CompilationError
                // Foreign carries WHICH two identities disagree — the pair is what makes the
                // verdict checkable by hand against the CD run that produced the bytes.
                : status is CompilationStatus.Foreign
                    ? NodeTypeBuildIdentity.RefusalSummary(nodeTypePath, def)
                    : null,
            startedAt: status == CompilationStatus.Compiling ? def.LastCompileStartedAt : null,
            lastCompiledAt: status == CompilationStatus.Ok ? def.LastCompileSucceededAt : null,
            hub.JsonSerializerOptions,
            // WHICH build the Ok is about (#2471) — the identity a caller can compare against the
            // bytes an instance is actually serving.
            def.LatestAssemblyMvid,
            // …and WHICH assembly the content type resolves to here (#4158) — the only coordinate
            // on the reply that is a property of the loaded bytes rather than of that record.
            ResolveContentType(nodeTypePath));
    }

    /// <summary>
    /// Triggers a compile for a NodeType by stamping a RELEASE REQUEST
    /// (<see cref="NodeTypeDefinition.RequestedReleaseAt"/> +
    /// <see cref="NodeTypeDefinition.RequestedReleaseForce"/>) on its MeshNode via the
    /// canonical remote-stream write path: <see cref="MeshNodeStreamExtensions"/>'
    /// <c>GetMeshNodeStream(path).Update(...)</c> pushes a patch through the
    /// synchronization protocol to the owning per-node hub. That is the SAME seam the
    /// UI Compile button uses: the hub's <c>InstallReleaseRequestWatcher</c> observes
    /// the timestamp move, UN-PARKS the type in the <c>NodeTypeCompileParkRegistry</c>
    /// (a deliberate retry is the single un-park trigger) and promotes the request to
    /// <see cref="CompilationStatus.Pending"/>; the CompileWatcher then runs Roslyn and
    /// writes back <see cref="CompilationStatus.Ok"/> or
    /// <see cref="CompilationStatus.Error"/> plus
    /// <see cref="NodeTypeDefinition.LastCompilationActivityPath"/>.
    ///
    /// <para>🚨 Never flip <c>CompilationStatus = Pending</c> directly from here: a
    /// direct flip bypasses the un-park seam, so a parked (terminally failed) type
    /// swallows the trigger in the compile watcher's parked short-circuit and wedges
    /// at Pending forever (2026-07-16 memex Reinsurance/Layer + BusinessRules/Scope —
    /// healed only by a pod restart).</para>
    ///
    /// <para>Why a dedicated tool over <see cref="Patch"/>: Patch requires both
    /// Read (to merge the existing node) and Update permission on the target node.
    /// <c>Compile</c> only needs the per-node hub to accept the synchronisation
    /// patch — caller drives the same hub that the CompileWatcher listens on, so
    /// state transitions never bottleneck on a routing service.</para>
    ///
    /// <para>Observe progress: poll <c>get @nodeTypePath</c> for
    /// <c>compilationStatus</c> transitions, then once it settles to Ok/Error
    /// follow <c>lastCompilationActivityPath</c> to fetch the full executed-source-
    /// queries / matched-Code-paths / Roslyn-output trace.</para>
    ///
    /// <para>🚨 #576 — ALREADY COMPILING is answered, not waited out. When the NodeType is
    /// already at <see cref="CompilationStatus.Compiling"/> this returns IMMEDIATELY with
    /// <c>{status:"Compiling", activityPath, elapsedMs}</c> and stamps NO trigger: the status
    /// is the single-flight lock, so a second trigger cannot start a second run — it would only
    /// queue redundant work behind the running one. Every exit path now carries
    /// <c>activityPath</c>, including the settle-timeout, so "is it running or wedged?" is
    /// always answerable from the response alone.</para>
    /// </summary>
    public IObservable<string> Compile(string path)
    {
        logger.LogInformation("Compile called with path={Path}", path);

        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return(ToolAnswerJson.Serialize(
                new { status = "Error", message = "path is required" },
                hub.JsonSerializerOptions));

        var resolvedPath = ResolvePath(path);
        if (string.IsNullOrWhiteSpace(resolvedPath))
            return Observable.Return(ToolAnswerJson.Serialize(
                new { status = "Error", message = "path is required" },
                hub.JsonSerializerOptions));

        // 🚨 PERMISSION GATE — issue #3128. Compile carried NO check at all: `Recycle` requires
        // Update on the target and `Export` requires Export per node, and a caller who may only READ
        // a NodeType could still trigger a Roslyn compile of it and mint an `_Activity` node
        // underneath it. Measured on a real-RLS monolith mesh with a Viewer, through a real session
        // hub: the Update gate answered granted=False and Compile answered `{"status":"Ok"}` anyway.
        //
        // 🚨 The permission is `Compile`, not `Update`. Both were defensible — `Recycle` is the
        // nearest neighbour and requires Update — but `Permission.Compile` already exists and is
        // already scoped for exactly this: Role.Editor carries it ("Space editors ship releases by
        // default"), Role.Viewer and Role.Commenter do not, and Admin/PlatformAdmin add it
        // EXPLICITLY because it is deliberately excluded from Permission.All. So the entitlement was
        // modelled and simply never consulted; Update would have invented a second answer to a
        // question the permission table had already settled.
        //
        // A bare Take(1), like Recycle's and for the same reason: leaving the fold's gate also
        // leaves the HUB'S TURN, and the trigger stamped below must stay ordered against the
        // caller's turn.
        //
        // The tri-state, not a swallow (#2901/#2742): a fold that merely hiccuped or completed
        // without emitting must not be reported as "you may not compile this", which would send a
        // caller who already holds Compile to go and request it. Still fail-closed — nothing is
        // triggered without a positive verdict.
        return hub.CheckPermissionOutcome(resolvedPath, MeshWeaver.Mesh.Security.Permission.Compile)
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(10))
            .Catch((Exception ex) => Observable.Return(
                MeshWeaver.Mesh.Security.PermissionCheckOutcome.Undetermined(
                    $"the permission check for Compile on '{resolvedPath}' did not complete: "
                    + $"{ex.GetType().Name}")))
            .SelectMany(outcome =>
            {
                if (outcome.IsGranted)
                    return CompileCore();

                if (outcome.IsUndetermined)
                {
                    logger.LogWarning(
                        "Compile: the permission fold for {Path} reached NO verdict — reporting it "
                        + "as retryable, not as a denial: {Reason}",
                        resolvedPath, outcome.UndeterminedReason);
                    return Observable.Return(ToolAnswerJson.Serialize(
                        new { status = "Error", path = resolvedPath, message = CompileUndeterminedMessage },
                        hub.JsonSerializerOptions));
                }

                return Observable.Return(ToolAnswerJson.Serialize(
                    new { status = "Error", path = resolvedPath, message = CompileDeniedMessage },
                    hub.JsonSerializerOptions));
            });

        IObservable<string> CompileCore() => Observable.Defer(() =>
        {
            IWorkspace workspace;
            try { workspace = hub.GetWorkspace(); }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Compile: workspace unavailable for {Path}", resolvedPath);
                return Observable.Return(ToolAnswerJson.Serialize(
                    new { status = "Error", path = resolvedPath, message = ex.Message },
                    hub.JsonSerializerOptions));
            }

            // Subscribe to the NodeType's stream BEFORE triggering so we don't
            // miss the watcher's status transitions. The stream emits the
            // current node first (whatever status it's in); we wait for a
            // settled Ok/Error after the trigger.
            var stream = workspace.GetMeshNodeStream(resolvedPath);

            // 🚨 Capture the PRE-TRIGGER snapshot FIRST. The settle-wait below only
            // accepts a terminal Ok/Error emission produced by THIS trigger's compile
            // run: the stream replays the current node on subscribe, so without this
            // barrier the PREVIOUS run's terminal snapshot (still Ok/Error) could be
            // returned as this run's result — complete with the previous run's
            // activity path (a fabricated "Compile SUCCEEDED" for a compile that
            // never ran).
            return stream
                .Take(1)
                .Timeout(TimeSpan.FromSeconds(30))
                .Catch<MeshNode?, Exception>(preEx =>
                {
                    logger.LogWarning(preEx,
                        "Compile: could not read the pre-trigger snapshot for {Path} — proceeding without a stale-result barrier",
                        resolvedPath);
                    return Observable.Return<MeshNode?>(null);
                })
                .SelectMany(before =>
                {
                    // 🚨 #576 — ANSWER TRUTHFULLY WHEN A COMPILE IS ALREADY IN FLIGHT.
                    //
                    // CompilationStatus IS the single-flight lock: the compile watcher fires
                    // only on a transition INTO Pending and the Pending→Compiling flip inside
                    // the owner's serialized Update elects exactly one dispatcher. So a
                    // trigger stamped while the type is Compiling starts NOTHING now — the
                    // release watcher's settled-gate holds it until the running compile
                    // settles, and this call then sat out its 60s budget and answered
                    // `{status:"Pending"}` with no activity path: the caller could not tell a
                    // healthy long compile from a wedged one, which is the complaint in #576.
                    // Report the truth instead, and hand back the RUNNING activity to watch.
                    // We deliberately do NOT stamp a trigger here: a second run against the
                    // same sources is pure waste, and the lock would coalesce it anyway.
                    //
                    // Pending is deliberately NOT short-circuited: it has no activity to watch
                    // yet, and its compile has not snapshotted sources, so the caller's fresh
                    // trigger is still meaningful — that path is unchanged.
                    if (ReadCompilationStatusFromNode(before) == CompilationStatus.Compiling)
                    {
                        var runningActivity = ReadActivityPath(before);
                        logger.LogInformation(
                            "Compile: {Path} is already compiling (activity {Activity}) — reporting the in-flight run instead of queueing a second one",
                            resolvedPath, runningActivity ?? "(none recorded)");
                        return Observable.Return(FormatAlreadyCompiling(
                            resolvedPath, runningActivity, ReadCompileStartedAt(before),
                            hub.JsonSerializerOptions));
                    }

                    try
                    {
                        // Impersonate System for the trigger write. Triggering a recompile is an
                        // INFRASTRUCTURE operation that fills the assembly cache — it must succeed
                        // even when the caller has no Update right on the target partition (the
                        // read-only Doc partition is the canonical case). Under the caller's identity
                        // this write was denied → "UpdateMeshNode failed" → the compile never ran and
                        // the cache stayed empty (prod on-demand-compile failure on Doc). The
                        // RunCompile watcher + Release-node creation already run as System; this entry
                        // write was the straggler still on the caller's identity.
                        var accessService = hub.ServiceProvider.GetService<AccessService>();
                        using (accessService?.ImpersonateAsSystem())
                            stream.Update(node => WithReleaseRequest(node, DateTimeOffset.UtcNow))
                                .Subscribe(
                                    _ => { },
                                    ex => logger.LogWarning(ex,
                                        "Compile: UpdateMeshNode failed for {Path}", resolvedPath));
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Compile trigger failed for {Path}", resolvedPath);
                        return Observable.Return(ToolAnswerJson.Serialize(
                            new { status = "Error", path = resolvedPath, message = ex.Message },
                            hub.JsonSerializerOptions));
                    }

                    // Wait for the watcher to write back Ok or Error (60s budget — Roslyn
                    // first compile of a moderate node is 5-15s; bigger trees can take
                    // longer; some hubs may take ~5s to emit a settled state after the
                    // initial Pending). Only a terminal state from a NEW compile run is
                    // accepted (IsNewCompileRun): every run stamps LastCompileStartedAt —
                    // and, when the activity create lands, a fresh
                    // LastCompilationActivityPath — at its Pending→Compiling transition,
                    // so the pre-trigger snapshot's replayed terminal state can never be
                    // reported as this run's result. Then return a structured result with
                    // the error body inline if Error — agents/humans get the diagnostic
                    // without a second polling round-trip.
                    return stream
                        .Where(n =>
                        {
                            var status = ReadCompilationStatusFromNode(n);
                            return IsSettled(status) && IsNewCompileRun(n, before);
                        })
                        .Take(1)
                        .Timeout(TimeSpan.FromSeconds(60))
                        .Select(n =>
                        {
                            var status = ReadCompilationStatusFromNode(n);
                            var error = ReadCompilationError(n);
                            var activityPath = ReadActivityPath(n);
                            return ToolAnswerJson.Serialize(
                                new
                                {
                                    status = status?.ToString() ?? "Unknown",
                                    path = resolvedPath,
                                    error,
                                    activityPath,
                                    message = status switch
                                    {
                                        CompilationStatus.Ok => "Compile SUCCEEDED.",
                                        // NOT a failure — the run never reported an answer.
                                        CompilationStatus.Unavailable =>
                                            "Compile state could NOT BE DETERMINED (see `error`) — this is a "
                                            + "timeout, NOT a compile failure. Nothing is known to be wrong "
                                            + "with the source; trigger the compile again.",
                                        _ => "Compile FAILED — see `error` for Roslyn diagnostics. "
                                            + "Full source-discovery + matched-Code-paths trace lives at "
                                            + (activityPath ?? "(no activity log written)") + "."
                                    }
                                },
                                hub.JsonSerializerOptions);
                        })
                        .Catch((Exception ex) =>
                        {
                            logger.LogWarning(ex,
                                "Compile: timeout / observer error waiting for {Path} to settle", resolvedPath);
                            // 🚨 #576 — the timeout branch must carry the SAME watchable handle
                            // the Ok/Error branches do. It used to answer a flat
                            // `{status:"Pending"}` with NO activityPath, so the one moment the
                            // caller most needs to look at the running compile was the one
                            // moment the tool refused to say where it is. Re-read the node
                            // (bounded, best-effort) and report the state it is ACTUALLY in
                            // plus its activity path.
                            return stream
                                .Take(1)
                                .Timeout(TimeSpan.FromSeconds(5))
                                .Catch<MeshNode?, Exception>(_ => Observable.Return<MeshNode?>(null))
                                .Select(now => ToolAnswerJson.Serialize(
                                    new
                                    {
                                        status = (ReadCompilationStatusFromNode(now) ?? CompilationStatus.Pending)
                                            .ToString(),
                                        path = resolvedPath,
                                        activityPath = ReadActivityPath(now),
                                        startedAt = ReadCompileStartedAt(now),
                                        message = "Compile triggered but no NEW compile run settled within the deadline. "
                                            + "`status` is the NodeType's CURRENT compilationStatus — Compiling means a "
                                            + "run is genuinely in flight (watch `activityPath`), anything else means the "
                                            + "trigger has not been dispatched yet. Poll `get " + resolvedPath + "` for "
                                            + "`compilationStatus` and `lastCompilationActivityPath`. Underlying error: "
                                            + ex.Message
                                    },
                                    hub.JsonSerializerOptions));
                        });
                });
        });
    }

    private static CompilationStatus? ReadCompilationStatusFromNode(MeshNode? node)
    {
        if (node?.Content is Graph.Configuration.NodeTypeDefinition def)
            return def.CompilationStatus;
        if (node?.Content is JsonElement json && json.TryGetProperty("compilationStatus", out var p))
        {
            if (p.ValueKind == JsonValueKind.String && Enum.TryParse<CompilationStatus>(p.GetString(), true, out var parsed))
                return parsed;
        }
        return null;
    }

    private static string? ReadCompilationError(MeshNode? node)
    {
        if (node?.Content is Graph.Configuration.NodeTypeDefinition def)
            return def.CompilationError;
        if (node?.Content is JsonElement json && json.TryGetProperty("compilationError", out var p))
            return p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        return null;
    }

    private static string? ReadActivityPath(MeshNode? node)
    {
        if (node?.Content is Graph.Configuration.NodeTypeDefinition def)
            return def.LastCompilationActivityPath;
        if (node?.Content is JsonElement json && json.TryGetProperty("lastCompilationActivityPath", out var p))
            return p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        return null;
    }

    private static DateTimeOffset? ReadCompileStartedAt(MeshNode? node)
    {
        if (node?.Content is Graph.Configuration.NodeTypeDefinition def)
            return def.LastCompileStartedAt;
        if (node?.Content is JsonElement json && json.TryGetProperty("lastCompileStartedAt", out var p)
            && p.ValueKind == JsonValueKind.String && p.TryGetDateTimeOffset(out var parsed))
            return parsed;
        return null;
    }

    /// <summary>
    /// True when the settled <paramref name="node"/> carries the terminal state of a
    /// compile run STARTED AFTER the pre-trigger snapshot <paramref name="before"/> —
    /// the barrier that keeps <see cref="Compile"/> from reporting the PREVIOUS run's
    /// replayed Ok/Error (with the previous run's activity path) as this trigger's
    /// result. Every compile run stamps <c>LastCompileStartedAt</c> — and, when the
    /// activity create lands, a fresh <c>LastCompilationActivityPath</c> — at its
    /// Pending→Compiling transition, so a new run always advances at least one of the
    /// two. With no baseline (the pre-trigger read failed), the first settled emission
    /// is accepted — there is no reference point to discriminate against.
    /// </summary>
    private static bool IsNewCompileRun(MeshNode? node, MeshNode? before)
    {
        if (before is null)
            return true;
        var activity = ReadActivityPath(node);
        if (activity is not null
            && !string.Equals(activity, ReadActivityPath(before), StringComparison.Ordinal))
            return true;
        var beforeStartedAt = ReadCompileStartedAt(before);
        return ReadCompileStartedAt(node) is { } startedAt
            && (beforeStartedAt is null || startedAt > beforeStartedAt.Value);
    }

    /// <summary>
    /// True when the node is a NodeType definition node — either strongly typed
    /// (<see cref="Graph.Configuration.NodeTypeDefinition"/> content) or a degraded
    /// untyped mirror recognised by <see cref="MeshNode.NodeType"/>.
    /// </summary>
    private static bool IsNodeTypeNode(MeshNode node) =>
        node.Content is Graph.Configuration.NodeTypeDefinition
        || string.Equals(node.NodeType, MeshNode.NodeTypePath, StringComparison.Ordinal);

    /// <summary>
    /// The top-level keys <see cref="Patch"/> actually applies. This list and the record copy
    /// in <see cref="ApplyDelta"/> are ONE fact expressed twice — adding a field to the copy without
    /// adding it here makes Patch reject a field it now supports, and the reverse makes it claim
    /// success for a field it silently drops. Change both, and the pinned test will tell you.
    /// </summary>
    internal static readonly FrozenSet<string> PatchableFields = new[]
    {
        "name", "description", "icon", "category", "order", "content", "preRenderedHtml", "mainNode",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a caller's raw node JSON NAMES the sync claim (<c>syncBehavior</c>, any casing). An
    /// absent key is "not decided by this caller" — <see cref="Update"/> then carries the live node's
    /// claim rather than writing the deserialiser's default (MeshWeaver.Plugins#2803). A null element
    /// (no raw JSON to read) is treated as not naming it. Pure.
    /// </summary>
    /// <param name="rawNode">The caller's raw JSON object for one node, or null.</param>
    /// <returns><c>true</c> when the caller stated a <c>syncBehavior</c> value.</returns>
    internal static bool NamesSyncBehavior(JsonObject? rawNode) =>
        rawNode is not null
        && rawNode.Any(pair => string.Equals(pair.Key, "syncBehavior", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The keys of a patch payload that <see cref="Patch"/> cannot apply — so it can REFUSE instead
    /// of reporting a success that did not happen. Pure, so the "never lie about a write" rule is
    /// testable without a hub. Order is preserved for a stable, readable error message.
    /// </summary>
    internal static IReadOnlyList<string> UnapplicableFields(JsonObject fields) =>
        fields.Select(pair => pair.Key)
            .Where(key => !PatchableFields.Contains(key))
            .ToList();

    /// <summary>
    /// The top-level keys of a caller's content object that the TYPED content does not declare —
    /// members <see cref="System.Text.Json"/> drops without error when the content is deserialised
    /// into that type, so a write carrying them silently loses them. Pure, so the rule is testable
    /// without a hub.
    ///
    /// <para>Answers nothing (empty) when there is no typed content to judge against: untyped content
    /// (<see cref="JsonElement"/> / <see cref="JsonNode"/>) keeps every key, a type with a
    /// <c>[JsonExtensionData]</c> member keeps unknown keys by design, and a type serialised by a custom
    /// converter has no property list to compare. Keys starting with <c>$</c> are wire metadata
    /// (<c>$type</c>) and never members. Nested objects are not descended into: the top level is where
    /// a NodeType gains fields, and it is the shape that was measured dropping them.</para>
    /// </summary>
    /// <param name="callerContent">The content keys the caller SENT (not the merged blob).</param>
    /// <param name="typedContent">The content as deserialised by this hub.</param>
    /// <param name="options">The hub's serializer options — they define the member names.</param>
    /// <returns>The undeclared keys, in the caller's order.</returns>
    internal static IReadOnlyList<string> UnknownContentMembers(
        JsonObject? callerContent, object? typedContent, JsonSerializerOptions options)
        => UnknownContentMembers(callerContent, typedContent, options, honourRoundTripBuffer: true);

    /// <summary>
    /// <see cref="UnknownContentMembers(JsonObject?, object?, JsonSerializerOptions)"/>, saying
    /// whether a <c>[JsonExtensionData]</c> round-trip buffer exempts the type.
    /// </summary>
    /// <param name="callerContent">The content keys the caller SENT (not the merged blob).</param>
    /// <param name="typedContent">The content as deserialised by this hub.</param>
    /// <param name="options">The hub's serializer options — they define the member names.</param>
    /// <param name="honourRoundTripBuffer">See <see cref="UnknownContentMembersOfType(JsonObject?, Type, JsonSerializerOptions, bool)"/>.</param>
    /// <returns>The undeclared keys, in the caller's order.</returns>
    internal static IReadOnlyList<string> UnknownContentMembers(
        JsonObject? callerContent, object? typedContent, JsonSerializerOptions options, bool honourRoundTripBuffer)
    {
        if (typedContent is null or JsonElement or JsonNode)
            return [];
        return UnknownContentMembersOfType(callerContent, typedContent.GetType(), options, honourRoundTripBuffer);
    }

    /// <summary>
    /// The same rule judged against the bound content TYPE rather than an instance of it — the
    /// shape the create path has on the probe hub, where the content itself is still untyped JSON.
    /// </summary>
    /// <param name="callerContent">The content keys the caller SENT.</param>
    /// <param name="contentType">The content type the NodeType binds.</param>
    /// <param name="options">The hub's serializer options — they define the member names.</param>
    /// <returns>The undeclared keys, in the caller's order.</returns>
    internal static IReadOnlyList<string> UnknownContentMembersOfType(
        JsonObject? callerContent, Type contentType, JsonSerializerOptions options)
        => UnknownContentMembersOfType(callerContent, contentType, options, honourRoundTripBuffer: true);

    /// <summary>
    /// The same rule, saying whether a <c>[JsonExtensionData]</c> member exempts the type.
    ///
    /// <para>🚨 Every such member in the fleet is a ROUND-TRIP buffer: it keeps members a NEWER build
    /// wrote so an older one does not drop them, and nothing reads it (Systemorph/MeshWeaver#9406).
    /// A key a caller TYPES on <c>create</c> or <c>patch</c> is not such a member — the buffer stores
    /// it where no reader looks, so the write answered success for text nobody will ever see
    /// (<c>{"body":…}</c> on a Markdown page). Those verbs pass <see langword="false"/>.
    /// <c>update</c> passes <see langword="true"/>: it sends back a whole record, whose buffered
    /// members it did not author and must be able to round-trip.</para>
    /// </summary>
    /// <param name="callerContent">The content keys the caller SENT.</param>
    /// <param name="contentType">The content type the NodeType binds.</param>
    /// <param name="options">The hub's serializer options — they define the member names.</param>
    /// <param name="honourRoundTripBuffer">Whether a type with a <c>[JsonExtensionData]</c> member is
    /// exempt (every key is kept, so nothing is judged).</param>
    /// <returns>The undeclared keys, in the caller's order.</returns>
    internal static IReadOnlyList<string> UnknownContentMembersOfType(
        JsonObject? callerContent, Type contentType, JsonSerializerOptions options, bool honourRoundTripBuffer)
    {
        if (callerContent is null or { Count: 0 })
            return [];
        System.Text.Json.Serialization.Metadata.JsonTypeInfo typeInfo;
        try
        {
            typeInfo = options.GetTypeInfo(contentType);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return [];
        }
        if (typeInfo.Kind != System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Object
            || (honourRoundTripBuffer && typeInfo.Properties.Any(p => p.IsExtensionData)))
            return [];
        // The buffer property is never a member on the wire: its entries are flattened into the object.
        var known = typeInfo.Properties
            .Where(p => !p.IsExtensionData)
            .Select(p => p.Name)
            .ToImmutableHashSet(options.PropertyNameCaseInsensitive
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);
        return callerContent
            .Select(pair => pair.Key)
            .Where(key => !key.StartsWith('$') && !known.Contains(key))
            .ToImmutableList();
    }

    /// <summary>The refusal a write with undeclared content members answers — names the members, the
    /// bound type and the NodeType, and the remedy when the type is stale.</summary>
    private static string UnknownContentMembersMessage(
        string verb, string path, string? nodeType, Type boundType, IReadOnlyList<string> members) =>
        $"Error: refused {verb} of {path}: unknown content member(s) "
        + $"{string.Join(", ", members.Select(m => $"'{m}'"))} for type {boundType.Name}"
        + (string.IsNullOrEmpty(nodeType) ? "" : $" (NodeType '{nodeType}')")
        + ". The type this portal has bound does not declare "
        + (members.Count == 1 ? "it" : "them")
        + ", so the write would drop "
        + (members.Count == 1 ? "it" : "them")
        + " silently. Check the spelling against the content schema (get @<path>/schema/). If the NodeType "
        + "was just changed to add " + (members.Count == 1 ? "this field" : "these fields")
        + ", the running type is stale: recompile the NodeType and recycle it, then retry. Nothing was written.";

    /// <summary>
    /// Returns the node with a fresh RELEASE REQUEST stamped on its content:
    /// <see cref="NodeTypeDefinition.RequestedReleaseAt"/> = <paramref name="triggerAt"/>
    /// and <see cref="NodeTypeDefinition.RequestedReleaseForce"/> = <c>true</c> — the
    /// exact trigger the UI Compile button writes. The per-NodeType hub's
    /// <c>InstallReleaseRequestWatcher</c> observes the timestamp move, un-parks the
    /// type and promotes the request to <see cref="CompilationStatus.Pending"/>.
    /// Handles both strongly-typed <see cref="Graph.Configuration.NodeTypeDefinition"/>
    /// (own hub registered the type) and <see cref="JsonElement"/> / <c>null</c>
    /// (remote hub passed it through untyped). Other content shapes are returned
    /// unchanged with a warning — the stamp is only meaningful on a NodeType node.
    /// </summary>
    private MeshNode WithReleaseRequest(MeshNode node, DateTimeOffset triggerAt)
    {
        switch (node.Content)
        {
            case Graph.Configuration.NodeTypeDefinition def:
                return node with
                {
                    Content = def with
                    {
                        RequestedReleaseAt = triggerAt,
                        RequestedReleaseForce = true
                    }
                };

            case JsonElement json:
            {
                var obj = JsonNode.Parse(json.GetRawText()) as JsonObject ?? new JsonObject();
                StampReleaseRequest(obj, triggerAt);
                return node with
                {
                    Content = JsonSerializer.SerializeToElement(obj, hub.JsonSerializerOptions)
                };
            }

            case null:
            {
                var obj = new JsonObject();
                StampReleaseRequest(obj, triggerAt);
                return node with
                {
                    Content = JsonSerializer.SerializeToElement(obj, hub.JsonSerializerOptions)
                };
            }

            default:
                logger.LogWarning(
                    "Compile: unexpected content type {Type} on NodeType node — release request not stamped",
                    node.Content.GetType().Name);
                return node;
        }
    }

    private void StampReleaseRequest(JsonObject obj, DateTimeOffset triggerAt)
    {
        var naming = hub.JsonSerializerOptions.PropertyNamingPolicy;
        var atKey = naming?.ConvertName(
                nameof(Graph.Configuration.NodeTypeDefinition.RequestedReleaseAt))
            ?? nameof(Graph.Configuration.NodeTypeDefinition.RequestedReleaseAt);
        var forceKey = naming?.ConvertName(
                nameof(Graph.Configuration.NodeTypeDefinition.RequestedReleaseForce))
            ?? nameof(Graph.Configuration.NodeTypeDefinition.RequestedReleaseForce);
        obj[atKey] = JsonSerializer.SerializeToNode(triggerAt, hub.JsonSerializerOptions);
        obj[forceKey] = true;
    }

    /// <summary>
    /// Pure JSON formatter for <see cref="Compile"/>'s ALREADY-IN-FLIGHT answer (#576).
    /// Lives on its own — like <c>FormatDiagnostics</c> — so a unit test can lock in
    /// the exact wording, because the wording is the whole point: the caller must learn
    /// (a) that a compile IS running, (b) that this call did NOT start a second one, and
    /// (c) WHERE to watch the running one. The previous answer (a 60s wait then
    /// <c>{status:"Pending"}</c> with no activity path) conveyed none of the three.
    /// </summary>
    /// <param name="nodeTypePath">The NodeType whose compile is in flight.</param>
    /// <param name="activityPath">The running compile's activity node, when it was recorded.</param>
    /// <param name="startedAt">When the running compile flipped to Compiling, when recorded.</param>
    /// <param name="options">Serializer options for the JSON envelope.</param>
    /// <returns>The JSON envelope as a string.</returns>
    public static string FormatAlreadyCompiling(
        string nodeTypePath,
        string? activityPath,
        DateTimeOffset? startedAt,
        JsonSerializerOptions options)
        => ToolAnswerJson.Serialize(
            new
            {
                status = "Compiling",
                path = nodeTypePath,
                activityPath,
                startedAt,
                elapsedMs = startedAt is null
                    ? (long?)null
                    : (long)(DateTimeOffset.UtcNow - startedAt.Value).TotalMilliseconds,
                message = "A compile for this NodeType is ALREADY IN FLIGHT — this call did NOT "
                    + "start a second run (compilationStatus is the single-flight lock, so a "
                    + "concurrent trigger is coalesced by design). "
                    + (activityPath is null
                        ? "No activity node was recorded for the running compile; poll `get "
                          + nodeTypePath + "` for `compilationStatus`."
                        : "Watch `get " + activityPath + "` for its live progress, then re-call "
                          + "compile / get_diagnostics once `compilationStatus` settles to Ok or Error.")
            },
            options);

    /// <summary>
    /// Pure JSON formatter for <see cref="GetDiagnostics"/>. Lives on its own so a unit
    /// test can lock in the exact wording: in particular, the Ok branch must explicitly
    /// say "Compile SUCCEEDED" (not just "status: Ok") so that agents and humans reading
    /// the response can't confuse "no error recorded" with "compile actually ran cleanly".
    /// </summary>
    public static string FormatDiagnostics(
        CompilationStatus status,
        string nodeTypePath,
        string? error,
        DateTimeOffset? startedAt,
        DateTimeOffset? lastCompiledAt,
        JsonSerializerOptions options)
        => FormatDiagnostics(
            status, nodeTypePath, error, startedAt, lastCompiledAt, options,
            publishedAssemblyMvid: null);

    /// <summary>
    /// 🚨 <b>The overload that reports WHICH BUILD the status is about</b> (#2471).
    ///
    /// <para>An OVERLOAD, never an added optional parameter: a defaulted parameter replaces the
    /// signature, so a module compiled against the old arity calls a method the new assembly does
    /// not have — the abort this repo's <c>check-record-signatures.py</c> exists to refuse, in a
    /// method rather than a record.</para>
    /// </summary>
    /// <param name="publishedAssemblyMvid">
    /// <see cref="Graph.Configuration.NodeTypeDefinition.LatestAssemblyMvid"/> — the identity of
    /// the bytes the last successful build produced. Null when unknown (a node stamped before the
    /// field existed, or a producer with no readable assembly), in which case the reply is
    /// unchanged.
    /// </param>
    public static string FormatDiagnostics(
        CompilationStatus status,
        string nodeTypePath,
        string? error,
        DateTimeOffset? startedAt,
        DateTimeOffset? lastCompiledAt,
        JsonSerializerOptions options,
        string? publishedAssemblyMvid)
        => FormatDiagnostics(
            status, nodeTypePath, error, startedAt, lastCompiledAt, options, publishedAssemblyMvid,
            contentType: null);

    /// <summary>
    /// 🚨 <b>The overload that reports WHICH ASSEMBLY the content type actually resolved to</b>
    /// (#4158, ask 2) — the one coordinate on this reply that is a property of the bytes LOADED
    /// HERE rather than of a record some build wrote.
    ///
    /// <para>Every other identity on the line is a claim: <paramref name="publishedAssemblyMvid"/>
    /// names the bytes a BUILD produced, <c>[ModuleLoad]</c> names the assembly a module LOADED,
    /// and neither is the statement the serializer and <c>/schema/&lt;Type&gt;</c> act on. When two
    /// builds of one assembly name are in the process (#3732) those diverge, and a stale adopted
    /// build was indistinguishable from a stale registry shelf from the consumer — which is the
    /// night of diagnosis #4158 was filed about.</para>
    ///
    /// <para>An OVERLOAD for the same reason the one above is: a defaulted parameter replaces the
    /// signature a previously-built module calls.</para>
    /// </summary>
    /// <param name="contentType">
    /// The reading from <see cref="ResolvedContentType.Of"/>, or <c>null</c> to omit the block
    /// entirely (the pre-#4158 reply, kept for the legacy overloads).
    /// </param>
    public static string FormatDiagnostics(
        CompilationStatus status,
        string nodeTypePath,
        string? error,
        DateTimeOffset? startedAt,
        DateTimeOffset? lastCompiledAt,
        JsonSerializerOptions options,
        string? publishedAssemblyMvid,
        ResolvedContentType? contentType)
    {
        return WithContentType(
            FormatDiagnosticsCore(
                status, nodeTypePath, error, startedAt, lastCompiledAt, options, publishedAssemblyMvid),
            ContentTypeBlock(contentType),
            options);
    }

    /// <summary>
    /// The serialisable shape of a <see cref="ResolvedContentType"/> reading, or <c>null</c> for
    /// "do not report one". 🚨 Composed ONCE and merged into whatever branch answers, rather than
    /// repeated per branch: the question "which assembly is this NodeType's content coming from"
    /// has the same answer whatever the compile status is, and a block that is present for some
    /// statuses and absent for others is a reading nobody can act on.
    ///
    /// <para>🚨 Built as an explicit <see cref="JsonObject"/>, NOT serialised from an anonymous
    /// type, and both reasons were measured on the first attempt. The hub's options stamp a
    /// polymorphic <c>$type</c> on a NESTED object, which put the compiler-generated name
    /// <c>&lt;&gt;f__AnonymousType15`6[…]</c> into a diagnostics envelope people read; and their
    /// default ignore condition DROPS null and default members, so <c>typeName</c>, <c>assembly</c>,
    /// <c>mvid</c> and a <c>false</c> <c>collectible</c> all vanished — leaving a reader unable to
    /// tell "not reported" from "reported as absent", which is the exact distinction
    /// <see cref="ResolvedContentType.Status"/> exists to make. Every key is written here, always.
    /// </para>
    /// </summary>
    private static JsonObject? ContentTypeBlock(ResolvedContentType? contentType)
        => contentType is null
            ? null
            : new JsonObject
            {
                ["status"] = contentType.Status,
                ["typeName"] = contentType.TypeName,
                ["assembly"] = contentType.Assembly,
                ["mvid"] = contentType.Mvid,
                ["collectible"] = contentType.Collectible,
                ["message"] = contentType.Describe(),
            };

    /// <summary>
    /// Merges the resolved-content-type block into an already-serialised diagnostics reply. Done as
    /// a merge rather than by threading one more field through six anonymous objects: the branches
    /// each own their own wording, and none of them is where this reading comes from.
    /// </summary>
    private static string WithContentType(string json, JsonObject? contentTypeBlock, JsonSerializerOptions options)
    {
        if (contentTypeBlock is null)
            return json;
        var node = JsonNode.Parse(json)?.AsObject();
        if (node is null)
            return json;
        node["contentType"] = contentTypeBlock;
        return ToolAnswerJson.Write(node, options);
    }

    private static string FormatDiagnosticsCore(
        CompilationStatus status,
        string nodeTypePath,
        string? error,
        DateTimeOffset? startedAt,
        DateTimeOffset? lastCompiledAt,
        JsonSerializerOptions options,
        string? publishedAssemblyMvid)
    {
        switch (status)
        {
            case CompilationStatus.Compiling:
            {
                var elapsedMs = startedAt is null
                    ? (long?)null
                    : (long)(DateTimeOffset.UtcNow - startedAt.Value).TotalMilliseconds;
                return ToolAnswerJson.Serialize(
                    new
                    {
                        status = "Compiling",
                        nodeTypePath,
                        elapsedMs,
                        message = "Compile is IN PROGRESS. The NodeType assembly is not yet available — "
                            + "wait and re-call GetDiagnostics."
                    },
                    options);
            }
            case CompilationStatus.Error:
                return ToolAnswerJson.Serialize(
                    new
                    {
                        status = "Error",
                        nodeTypePath,
                        error,
                        message = "Compile FAILED. The NodeType assembly was NOT built — see `error` "
                            + "for the Roslyn diagnostics. Fix the source and recycle the NodeType."
                    },
                    options);
            case CompilationStatus.Ok:
                // 🚨 THIS REPLY USED TO OVERCLAIM, and the overclaim is #2471. "…and is loaded"
                // asserts something this formatter has no evidence for: it reads the NODE's record,
                // and a portal can serve a DIFFERENT build than the one that record describes — a
                // path is a store key each pod resolves through its own local cache. On memex
                // 2026-08-26 this said Ok while the page rendered the previous build, through two
                // NodeType recycles, four instance recycles and a forced compile. A claim of Ok
                // that is not backed by the bytes being served is a lie with a green tick, which
                // is strictly worse than an error.
                //
                // So the reply now says exactly what it knows (the compile succeeded), NAMES the
                // build it is about (mvid), and points at the one check that is actually about the
                // served bytes. Do not restore the "is loaded" clause.
                return ToolAnswerJson.Serialize(
                    new
                    {
                        status = "Ok",
                        nodeTypePath,
                        lastCompiledAt,
                        mvid = publishedAssemblyMvid,
                        message = "Compile SUCCEEDED at " + lastCompiledAt?.ToString("u")
                            + ". The NodeType assembly was built without errors"
                            + (publishedAssemblyMvid is null
                                ? "."
                                : " (mvid " + publishedAssemblyMvid + ").")
                            + " 🚨 This describes the BUILD, not what any hub is currently "
                            + "executing: an instance can serve an older assembly at the same "
                            + "store key. If a change is missing from a rendered page, the "
                            + "$Banner adornment on that instance is the check (it fires when the "
                            + "served build's mvid differs from this one) — a green status here is "
                            + "not evidence."
                    },
                    options);
            case CompilationStatus.Unavailable:
                // 🚨 Must never read as a compile failure: `error` here describes why the
                // state could not be DETERMINED, not what is wrong with the source. An
                // agent that confuses the two starts "fixing" code that compiles fine.
                return ToolAnswerJson.Serialize(
                    new
                    {
                        status = "Unavailable",
                        nodeTypePath,
                        error,
                        message = "The compile state could NOT BE DETERMINED (a settle wait or an "
                            + "assembly lookup timed out) — this is NOT a compile failure and NOTHING "
                            + "is known to be wrong with the source. See `error` for what timed out. "
                            + "Trigger a fresh compile and re-call GetDiagnostics."
                    },
                    options);
            case CompilationStatus.Foreign:
                // 🚨 #3472. The sibling of the Ok branch's #2471 warning, one axis over:
                // there the record could describe a build a pod was not SERVING; here it
                // describes a build this process cannot LOAD AT ALL. Never "Ok" — the compile
                // did succeed, for somebody else — and never "Error", which would send the
                // reader to correct source code that is fine (the #641 mistake).
                return ToolAnswerJson.Serialize(
                    new
                    {
                        status = "Foreign",
                        nodeTypePath,
                        error,
                        mvid = publishedAssemblyMvid,
                        message = "The last compile SUCCEEDED — for a framework build identity that "
                            + "is NOT this process's, so these bytes cannot be loaded here and every "
                            + "per-instance hub of this type binds the fallback configuration (which "
                            + "renders as 'Area not found'). This is NOT a source error and NOT an "
                            + "availability problem: see `error` for the two identities that disagree. "
                            + "The compile watcher rebuilds it against the live framework on its own; "
                            + "on a `Modules:RequirePrebuilt` mesh, rebake the package for THIS "
                            + "identity."
                    },
                    options);
            case CompilationStatus.Unknown:
            default:
                return ToolAnswerJson.Serialize(
                    new
                    {
                        status = "Unknown",
                        nodeTypePath,
                        message = "NO compile has run since the last invalidation (this is NOT 'Ok'). "
                            + "The assembly state is unknown — trigger a compile (e.g. navigate to a "
                            + "layout area on an instance) and re-call GetDiagnostics."
                    },
                    options);
        }
    }

    /// <summary>
    /// Dispatches an executable Code node's script to its per-node hub and emits dispatch
    /// status JSON. The target node must have <c>CodeConfiguration.IsExecutable == true</c>.
    ///
    /// <para>The emission is the <b>dispatch acknowledgement</b>, not run completion: on
    /// success it carries the <c>activityPath</c> the owning hub ACTUALLY created, which the
    /// caller then polls / subscribes for live messages and the terminal status.</para>
    ///
    /// <para>🚨 #841 — every failure mode in the chain surfaces here as
    /// <c>status: "Error"</c>. This method used to <c>hub.Post</c> the request
    /// fire-and-forget and return a <c>Dispatched</c> envelope carrying a
    /// <i>locally guessed</i> activity path, so three whole classes of failure were
    /// invisible to the caller: (a) the request never routed (the Code node's per-node hub
    /// did not activate, the path does not exist) — a <c>DeliveryFailure</c> nobody observed;
    /// (b) the owning hub answered <c>Success = false</c> (not executable, unreadable node,
    /// activity creation refused) — a response nobody observed; (c) the guessed path was
    /// simply wrong, because the owning hub resolves the activity parent through
    /// <c>CodeConfiguration.ActivityParentPath</c> / the partition default / the
    /// <c>{viewer}</c> sentinel, none of which the caller can see. In case (c) a fully
    /// SUCCESSFUL run still left the caller polling a path that would never exist.</para>
    /// </summary>
    /// <param name="path">Path of the executable Code node (a leading <c>@</c> is stripped).</param>
    /// <param name="timeoutSeconds">
    /// Wall-clock budget for the dispatch acknowledgement (not for the script run). Elapsing
    /// is reported as an error, never as a silent success.
    /// </param>
    public IObservable<string> ExecuteScript(string path, int timeoutSeconds = 120)
    {
        logger.LogInformation("ExecuteScript called with path={Path}", path);
        if (string.IsNullOrWhiteSpace(path))
            return Observable.Return(ToolAnswerJson.Serialize(
                new { status = "Error", message = "path is required" },
                hub.JsonSerializerOptions));

        var resolvedPath = ResolvePath(path);
        if (string.IsNullOrEmpty(resolvedPath.Split('/', 2)[0]))
            return Observable.Return(ToolAnswerJson.Serialize(
                new
                {
                    status = "Error",
                    path = resolvedPath,
                    message = "Could not derive partition from script path."
                },
                hub.JsonSerializerOptions));

        // Defer so the post happens on Subscribe — MeshOperations' documented cold-observable
        // contract (hub.Observe posts eagerly when called). The pre-flight read is decided for the
        // caller captured NOW, not for whoever is ambient at subscribe (MeshWeaver#6570).
        var caller = CaptureCaller();
        return Observable.Defer(() =>
            // 🚨 PRE-FLIGHT (#2918). Whether this target can run a script at all is decidable HERE,
            // from one bounded read — so it is decided here, instead of being asked of a hub that
            // may never answer.
            //
            // What the dispatch depends on that this does not: a NACK travelling back. Both routers
            // do emit one — an absent path gets ErrorType.NotFound (RoutingServiceBase.PostNotFound
            // / RoutingGrain), and a hub with no ExecuteScriptRequest handler answers
            // "No handler found for message type ExecuteScriptRequest" (MessageHub) — and in-process
            // both arrive in milliseconds. Production 2026-08-31 (fingerprint 6094e6b21967f47b) shows
            // what happens when one does NOT arrive: the caller sat on the hub's 60 s RequestTimeout
            // and reported a TimeoutException whose own text could not say which of "undeliverable"
            // and "delivered but unanswered" had happened. A reply that never comes back is a
            // transport defect and is tracked as one; the fix HERE is to stop needing the reply for
            // the two conditions the caller can establish itself.
            //
            // The read is the same one every other path-taking MeshOperations tool uses (Get / Patch
            // / Update / Delete all go through FetchNode) and the verdicts are the same three
            // CodeNodeType.HandleExecuteScript reaches on the owning hub — with the caller's own
            // budget as the ceiling, so the pre-flight can never cost more than the dispatch it
            // replaces.
            FetchNode(resolvedPath, caller, Math.Clamp(timeoutSeconds, 1, PreflightReadSeconds))
                .SelectMany(outcome =>
                    DescribeUnrunnableTarget(outcome, resolvedPath) is { } refusal
                        ? Observable.Return(refusal)
                        : DispatchScript(resolvedPath, timeoutSeconds)));
    }

    /// <summary>
    /// Budget for the pre-flight read, capped by the caller's own <c>timeoutSeconds</c>. Ten
    /// seconds is <see cref="FetchNode"/>'s standard budget across this tool surface — deliberately
    /// NOT a second, independently-tuned number, because the read being bounded is what makes an
    /// unavailable read cheap, and the read reaching that bound at all is the one case the
    /// pre-flight refuses to act on (see <see cref="DescribeUnrunnableTarget"/>).
    /// </summary>
    private const int PreflightReadSeconds = 10;

    /// <summary>
    /// The pre-flight verdict for <paramref name="resolvedPath"/>: the structured error to return
    /// INSTEAD of dispatching, or <c>null</c> when the dispatch must go ahead.
    ///
    /// <para>🚨 <b>UNAVAILABLE ≠ absent (#974).</b> A read that reached no verdict is not evidence
    /// that the target is missing or unrunnable, so it NEVER refuses — the dispatch proceeds exactly
    /// as it did before, and the owning hub gets the last word. That asymmetry is what makes this
    /// pre-flight safe to add: it can only ever turn a guaranteed failure into a fast one, never a
    /// would-be success into an error.</para>
    ///
    /// <para>The refusals mirror <c>CodeNodeType.HandleExecuteScript</c>'s own first three checks,
    /// with one difference that matters: the content is read with
    /// <see cref="MeshNodeContentExtensions.ContentAs{T}"/>, not a CLR cast. The owner casts
    /// because the type IS registered on its own hub; here the node has crossed a hub boundary and
    /// its <see cref="CodeConfiguration"/> can legitimately arrive as a raw
    /// <see cref="JsonElement"/> — a cast would read that as "nothing to execute" and refuse a node
    /// that runs perfectly well.</para>
    /// </summary>
    private string? DescribeUnrunnableTarget(NodeReadOutcome outcome, string resolvedPath)
    {
        if (outcome.IsUnavailable)
            return null;

        if (outcome.Node is null)
            // DEFINITIVE absence — a routing NotFound or a read denial, classified at the read
            // (NodeReadOutcome.FromReadFailure), never a silence that timed out.
            return PreflightError(resolvedPath, "NodeNotFound",
                $"No node found at '{resolvedPath}', or you may not read it — there is nothing to "
                + "execute. Check the path; a `search` scoped to the parent lists what is there.");

        var code = outcome.Node.ContentAs<CodeConfiguration>(hub.JsonSerializerOptions, logger);
        if (code is null)
            return PreflightError(resolvedPath, "NotExecutable",
                $"Node '{resolvedPath}' carries "
                + $"{outcome.Node.Content?.GetType().Name ?? "no content"}, not a CodeConfiguration "
                + "— there is nothing to execute. Only a Code node runs scripts.");
        if (!code.IsExecutable)
            return PreflightError(resolvedPath, "NotExecutable",
                $"Not executable: '{resolvedPath}' has CodeConfiguration.IsExecutable = false. "
                + "Set it to true on the Code node to make it runnable.");
        return null;
    }

    /// <summary>
    /// The pre-flight refusal, in the SAME envelope the dispatch's own failure path emits
    /// (<c>status</c> / <c>path</c> / <c>errorType</c> / <c>message</c>) so a caller has one shape
    /// to read regardless of which side answered. <c>errorType</c> is a stable token here rather
    /// than an exception type name — there is no exception, and inventing one would be a lie.
    ///
    /// <para>🚨 #841 — IT ALSO LEAVES THE TRACE. The refusal envelope is only half of that issue's
    /// contract: a dispatch that ends without an Activity node must reach the CALLER <b>and</b> the
    /// OPERATOR, which is why <c>CodeNodeType.HandleExecuteScript</c>'s own sink (<c>RefuseDispatch</c>)
    /// does both things in one place. The pre-flight (#2918) moved two of those three verdicts —
    /// "no readable node" and "not a runnable Code node" — from the owning hub to here, where the
    /// answer is cheaper; it did not bring the log line with it, so from that change onward exactly
    /// the picture #841 exists to prevent came back for the commonest refusals: the caller is told,
    /// and the pod emits nothing at Warning or above. The level is the one the hub-side sink already
    /// uses, for the same reason: an operation the caller asked for and was denied is a Warning, and
    /// operators grep this channel for refused runs.</para>
    ///
    /// <para>The log lives on this funnel rather than on each branch of
    /// <see cref="DescribeUnrunnableTarget"/> so that a verdict added there cannot be silent — the
    /// same reason the hub keeps one sink instead of logging at each <c>return</c>.</para>
    /// </summary>
    private string PreflightError(string resolvedPath, string errorType, string message)
    {
        logger.LogWarning(
            "ExecuteScript refused for {Path} ({ErrorType}): {Error} No Activity node was created.",
            resolvedPath, errorType, message);
        return ToolAnswerJson.Serialize(
            new { status = "Error", path = resolvedPath, errorType, message },
            hub.JsonSerializerOptions);
    }

    /// <summary>
    /// The dispatch itself — unchanged behaviour, lifted out of <see cref="ExecuteScript"/> so the
    /// pre-flight can decide whether to reach it.
    /// </summary>
    private IObservable<string> DispatchScript(string resolvedPath, int timeoutSeconds)
    {
        var submissionId = Guid.NewGuid().ToString("N");
        // 🚨 ISSUED OFF THE ROUTER (#1140) — see ReadHub. The script runs on the Code node's own
        // hub; this hub only waits for the verdict under a caller-supplied deadline, which is
        // exactly the case portal/reads-{meshId} exists for.
        return ReadHub
            .Observe<ExecuteScriptResponse>(
                new ExecuteScriptRequest { SubmissionId = submissionId },
                o => o.WithTarget(new Address(resolvedPath)))
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)))
            .Select(delivery =>
            {
                var response = delivery.Message;
                if (!response.Success)
                {
                    // The owning hub refused or faulted. It has already logged the WHY
                    // (with exception type + stack where there was one); relay the
                    // verdict verbatim so the caller is never told "Dispatched" for a
                    // run that will never exist.
                    logger.LogWarning(
                        "ExecuteScript dispatch refused for {Path}: {Error}",
                        resolvedPath, response.Error);
                    return ToolAnswerJson.Serialize(
                        new
                        {
                            status = "Error",
                            path = resolvedPath,
                            // EVERY Error reply carries an errorType, or the field is not a
                            // discriminator at all — a caller cannot branch on a key that is
                            // present on some refusals and absent on others. A stable token, like
                            // the pre-flight's: the hub answered, so there is no exception here to
                            // name, and inventing one would be a lie.
                            errorType = "DispatchRefused",
                            submissionId = response.SubmissionId ?? submissionId,
                            message = response.Error
                                ?? "The Code node's hub refused the dispatch without a reason."
                        },
                        hub.JsonSerializerOptions);
                }

                // AUTHORITATIVE path — where the owning hub actually created the
                // Activity, never a locally reconstructed guess.
                var activityPath = response.ActivityLog;
                if (string.IsNullOrEmpty(activityPath))
                    return ToolAnswerJson.Serialize(
                        new
                        {
                            status = "Error",
                            path = resolvedPath,
                            // 🚨 The one Error that is NOT side-effect free: the hub accepted the
                            // submission, so a run may well be under way — it just cannot be
                            // observed, because the path to its ActivityLog never came back. Named
                            // distinctly so a caller does not retry it like a refusal.
                            errorType = "NoActivityPath",
                            submissionId = response.SubmissionId ?? submissionId,
                            message = "The dispatch succeeded but the Code node's hub "
                                + "returned no activity path, so the run cannot be observed. "
                                + "The script MAY be running — check the node's activity history "
                                + "before re-running it."
                        },
                        hub.JsonSerializerOptions);

                return ToolAnswerJson.Serialize(
                    new
                    {
                        status = "Dispatched",
                        path = resolvedPath,
                        submissionId = response.SubmissionId ?? submissionId,
                        activityPath,
                        message = $"Script dispatched. Poll `get @{activityPath}` for live "
                            + "messages and final status (Running → Succeeded/Failed)."
                    },
                    hub.JsonSerializerOptions);
            })
            .Catch<string, Exception>(ex =>
            {
                // Undeliverable (no such node / the per-node hub never activated), the
                // budget elapsed, or the hub is shutting down. Exception TYPE + full
                // STACK to the logger, TYPE + message + detail to the caller — a caller
                // that cannot tell "pending" from "dropped" is the defect this fixes.
                logger.LogError(ex, "ExecuteScript dispatch failed for {Path}", resolvedPath);
                return Observable.Return(ToolAnswerJson.Serialize(
                    new
                    {
                        status = "Error",
                        path = resolvedPath,
                        errorType = ex.GetType().FullName,
                        message = ex.Message,
                        detail = ex.ToString()
                    },
                    hub.JsonSerializerOptions));
            });
    }
}

/// <summary>
/// Thrown by the anchored-edit primitive (<see cref="MeshOperations.AnchoredReplace"/>) when the
/// text to replace has 0 occurrences in the LIVE content — the anchor was edited away between the
/// caller's read and the write turn (or never existed). Carries the live content's length so the
/// tool error can tell the agent what it was checked against.
/// </summary>
public sealed class AnchorNotFoundException : InvalidOperationException
{
    /// <summary>Creates the exception, recording the live content's length.</summary>
    public AnchorNotFoundException(int contentLength)
        : base("the text to replace was not found — it may have been edited since you read it")
        => ContentLength = contentLength;

    /// <summary>Length (chars) of the live content the anchor was checked against.</summary>
    public int ContentLength { get; }
}

/// <summary>
/// Thrown by the anchored-edit primitive (<see cref="MeshOperations.AnchoredReplace"/>) when the
/// text to replace occurs more than once in the LIVE content and <c>replaceAll</c> was not set —
/// replacing an arbitrary occurrence would corrupt the document.
/// </summary>
public sealed class AmbiguousAnchorException : InvalidOperationException
{
    /// <summary>Creates the exception, recording how many occurrences were found.</summary>
    public AmbiguousAnchorException(int occurrenceCount)
        : base($"the text to replace occurs {occurrenceCount} times — include more surrounding context to make the match unique")
        => OccurrenceCount = occurrenceCount;

    /// <summary>Number of occurrences found in the live content.</summary>
    public int OccurrenceCount { get; }
}
