using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Data;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Mesh;

/// <summary>
/// The binding seam that makes a <b>node-bound DataContext</b> (see
/// <see cref="LayoutAreaReference.MeshNodePrefix"/>) read from and write straight back to a live
/// <see cref="MeshNode"/> via <c>hub.GetMeshNodeStream(path)</c> (the process-wide
/// <c>IMeshNodeStreamCache</c>) — ONE source of truth, no layout-area <c>/data</c> replica and no
/// debounced save-subscription.
///
/// <para>This is the CONTROL-LEVEL binding primitive: it lives next to
/// <see cref="MeshNodeStreamExtensions.GetMeshNodeStream(MeshWeaver.Data.IWorkspace,string)"/> (NOT in
/// the Blazor view layer) so it is a plain static extension testable without a Blazor render host. The
/// GUI seams <c>BlazorView.DataBind</c> (read) and <c>BlazorView.UpdatePointer</c> (write) branch here
/// when the DataContext is node-bound, so every form control inherits node binding for free; the Monaco
/// editor views (<c>MarkdownEditorView</c> / <c>CodeEditorView</c> / <c>NotebookEditorView</c>), which
/// bind their single <c>Value</c> pointer themselves rather than through <c>BlazorView.DataBind</c>,
/// call <see cref="IsNodeBound"/> + <see cref="Bind"/> directly.</para>
///
/// <para><b>Why it must NOT be resolved via the layout <c>Stream</c>:</b> a node-bound pointer is
/// <c>/$meshNode/{base64url(nodePath)}/{c|n}/…</c>. For node <c>AgenticPension</c> the path segment is
/// <c>QWdlbnRpY1BlbnNpb24</c>. <c>LayoutExtensions.GetStream&lt;T&gt;</c> treats the second pointer
/// segment as a JSON-encoded id and calls <c>JsonSerializer.Deserialize&lt;string&gt;(segment)</c> — a
/// bare Base64Url token is not a JSON-quoted string, so it throws <c>"'Q' is an invalid start of a
/// value"</c> and tears down the whole Blazor circuit. Routing through this seam reads the field off the
/// node instead, where the content actually lives.</para>
///
/// <para>Field-pointer resolution against the node JSON is <b>case-insensitive</b>, so a metadata DTO's
/// PascalCase pointer (<c>Name</c>, <c>Description</c>) and a content editor's camelCase pointer
/// (<c>harness</c>, <c>messageContent</c>) both bind without the caller having to know the JSON casing
/// of the target.</para>
/// </summary>
public static class MeshNodeBindingExtensions
{
    /// <summary>
    /// True when <paramref name="dataContext"/> is node-bound (see
    /// <see cref="LayoutAreaReference.MeshNodePrefix"/>) AND <paramref name="reference"/> is a relative
    /// field pointer — i.e. the value lives on the <see cref="MeshNode"/>, not in the layout-area
    /// <c>/data</c> store. The relative-pointer condition matches <c>BlazorView.DataBind</c>: an
    /// absolute (<c>/…</c>) pointer is a layout-area path and is never node-bound.
    /// </summary>
    public static bool IsNodeBound(string? dataContext, JsonPointerReference reference)
        => LayoutAreaReference.TryParseMeshNodeDataContext(dataContext) is not null
           && !reference.Pointer.StartsWith('/');

    /// <summary>
    /// Pure read: evaluates the field at <paramref name="reference"/> (optionally nested under
    /// <paramref name="subPath"/>) against <paramref name="node"/> — its <c>Content</c> JSON when
    /// <paramref name="bindContent"/> is <c>true</c>, otherwise the whole-node JSON — and returns the
    /// value as a <see cref="JsonElement"/> (or <c>null</c> when absent). No stream, no hub: this is the
    /// node-bound read logic in isolation, so it is unit-testable against an in-memory node.
    /// </summary>
    public static JsonElement? ResolveField(
        MeshNode node, bool bindContent, string? subPath, JsonPointerReference reference,
        JsonSerializerOptions options)
        => EvaluateField(BindingRoot(node, bindContent, options), Combine(subPath, reference.Pointer));

    /// <summary>
    /// Live stream of the value at <paramref name="reference"/> on the node at
    /// <paramref name="nodePath"/>. Emits the raw <see cref="JsonElement"/> (or <c>null</c> when the
    /// field is absent) so the caller's existing converter pipeline (<c>Hub.ConvertSingle</c> /
    /// <c>ConversionToValue</c>) deserializes it exactly as it would a <c>/data</c> value. Stays
    /// subscribed for the component lifetime — no <c>.Take(1)</c>.
    ///
    /// <para>🚨 <b>THE BOUND NODE MAY NOT EXIST, AND THAT IS A FIRST-CLASS STATE — NOT A FAULT</b>
    /// (Systemorph/MeshWeaver#3517). Two live shapes reach here, and neither is a call-site
    /// mistake that could be designed away:</para>
    /// <list type="bullet">
    ///   <item><b>Deleted while the page was open.</b> The "Share ⇒ as email" form creates its
    ///     draft node up front (<c>EmailDraftNodeType.EnsureExists</c>) — the create-before-bind
    ///     discipline, already applied — and the user then deleted the document's whole
    ///     <c>_Draft</c> subtree with the tab still showing the form. No amount of call-site care
    ///     prevents that: any bound node can be deleted from under a live view.</item>
    ///   <item><b>Not written yet, deliberately.</b> A course quiz binds the learner's
    ///     <c>{user}/_Answers/…</c> node, which is created by the FIRST answer. Creating it on
    ///     render — so the binding always has a target — would write a node for every learner who
    ///     merely looked at the page.</item>
    /// </list>
    ///
    /// <para>So the read is composed the way <c>Doc/Architecture/CqrsAndContentAccess</c> →
    /// "An OPTIONAL node" requires: <b>a query answers WHETHER the node is there, the owner's
    /// stream answers WHAT it says.</b> A bare point read of an absent path is a framework defect,
    /// not merely a slow one — routing answers an authoritative <c>NotFound</c> that TERMINATES the
    /// stream, and that NotFound opens <c>MeshNodeStreamCache</c>'s storm-breaker window on the
    /// path, which fast-fails WRITES to it as well. #3517 is what that looks like from outside: 473
    /// <c>fail:</c> lines over four days on all five pods, 3–5 per render pass, from two unrelated
    /// spaces, because the view re-attempted the point read on every render and the breaker handed
    /// back the same cached exception each time.</para>
    ///
    /// <para>🚨 <b>A <c>catch</c> here would have been worse than the noise.</b> Swallowing the
    /// <c>DeliveryFailureException</c> hides the fault AND leaves the breaker open on the path — so
    /// the read goes on suppressing the write the form is about to make. The gate is the fix
    /// because it means the NotFound is never MINTED.</para>
    ///
    /// <para><b>The gate's shape, and why each part is the way it is:</b> an EXACT-path query
    /// (<c>path:{x}</c>, no <c>scope:</c> qualifier ⇒ <c>QueryScope.Exact</c>) whose contract for an
    /// absent path is "zero rows, no error" — empty-on-absent, no routing NotFound, no breaker
    /// window; the same instrument <c>ActivityRunner</c>, <c>MarkdownViewLogic</c> and
    /// <c>TrackActivity</c> already gate on. It is LIVE — an authoritative <c>Initial</c> frame and
    /// then deltas, folded into one boolean (see <see cref="Exists"/>), never a one-shot — so a node
    /// created or deleted later updates the gate and the binding follows without a re-render, and
    /// there is no <c>.Take(1)</c> anywhere on the value path. And it runs
    /// <see cref="MeshQueryRequest.AsSystem"/>: the gate decides only EXISTENCE, the CONTENT read
    /// below is still row-level-security-gated by the owner exactly as before, and a query filtered
    /// by an identity that failed to resolve would answer "absent" for a node the viewer can see —
    /// an empty control indistinguishable from a real absence, which is the failure this repo bans
    /// and the reason <see cref="MeshQueryRequest.UserId"/> documents it as its own worst
    /// defect.</para>
    ///
    /// <para>🚨 <b>Bounded on the FIRST value only</b> (<see cref="ReadBudget"/>, 10 s), and EACH LEG
    /// carries its own — one budget spanning both would be worse than none. Wrapped around the
    /// composed binding, the immediate "absent ⇒ null" emission satisfies it instantly and silences
    /// the case it exists for: the owning hub unreachable / still starting, so the hydrating
    /// <c>SubscribeRequest</c> burns the hub's whole 60 s <c>RequestTimeout</c> before the fault
    /// reaches the view (Systemorph/MeshWeaver#1748 — <c>"No response received in hub cache/… →
    /// target Posts/RobertHaircuts"</c>). So the content leg is bounded where it is opened, and the
    /// gate is bounded separately in <see cref="Exists"/> — a gate that never answers is that same
    /// spinning control with nothing logged, one level up.</para>
    ///
    /// <para><b>It degrades rather than errors, deliberately.</b> An error would tear the
    /// subscription down, and a hub that is merely slow — a cold NodeType compile legitimately
    /// outruns any interactive budget — would then never populate the control at all. Instead the
    /// budget emits the same <c>null</c> the binding emits for an absent field, so the control
    /// draws, AND the subscription stays live so a late value replaces it. The degradation is
    /// logged at Warning naming the node, the field and the budget — it is never silent.</para>
    /// </summary>
    /// <param name="hub">The hub whose node stream is read.</param>
    /// <param name="nodePath">The node to bind against.</param>
    /// <param name="bindContent">Bind against the node's Content (true) or the whole node (false).</param>
    /// <param name="subPath">Optional content sub-path the field pointer is nested under.</param>
    /// <param name="reference">The field pointer.</param>
    /// <param name="firstValueBudget">
    /// How long to wait for the FIRST value before drawing the control with no value;
    /// <see cref="ReadBudget.Default"/> when omitted. Only the first value is bounded — an idle,
    /// healthy binding is never cut short.
    /// </param>
    /// <param name="scheduler">Clock for the budget — pass a <c>TestScheduler</c> to drive it in
    /// virtual time.</param>
    /// <returns>The live field stream.</returns>
    public static IObservable<object?> Bind(
        IMessageHub hub, string nodePath, bool bindContent, string? subPath, JsonPointerReference reference,
        TimeSpan? firstValueBudget = null,
        IScheduler? scheduler = null)
    {
        var pointer = Combine(subPath, reference.Pointer);
        Func<IObservable<object?>> read = () =>
            FieldStream(hub, nodePath, bindContent, pointer, firstValueBudget, scheduler);

        // No query surface on this hub (a minimal fixture, a client with no IMeshService) ⇒ the
        // gate cannot be asked, so the read stays exactly what it was. Degrading to the PREVIOUS
        // behaviour is the only honest fallback: refusing to bind would break every such host, and
        // pretending "absent" would blank every control on it.
        var meshService = hub.ServiceProvider.GetService<IMeshService>();
        if (meshService is null)
            return BindObserved(Observable.Return(true), read, nodePath);

        var announcedAbsent = 0;
        return BindObserved(
            Exists(meshService, hub, nodePath, firstValueBudget, scheduler),
            read,
            nodePath,
            () =>
            {
                if (Interlocked.Exchange(ref announcedAbsent, 1) == 0)
                    ReadBudget.Logger(hub)?.LogDebug(
                        "MeshNodeBinding: '{Field}' is bound to {Path}, which does not exist — "
                        + "drawing the control empty and watching for it to appear. This is the "
                        + "OPTIONAL-node state, not a fault; the point read that would have "
                        + "NotFound-stormed the path was never issued (#3517).",
                        pointer, nodePath);
            });
    }

    /// <summary>
    /// Keeps one owner read attached while presence remains true. An owner read ended by deletion
    /// emits an empty value and waits for the next query observation of this path. That observation
    /// can still say <c>true</c>: a provider may coalesce the delete and recreation into one
    /// <c>Updated</c> frame without exposing a false state to the binding.
    /// </summary>
    internal static IObservable<object?> BindObserved(
        IObservable<bool> presence, Func<IObservable<object?>> read, string nodePath,
        Action? onAbsent = null)
        => Observable.Defer(() =>
        {
            var reading = false;
            var endedByDelete = 0;
            return presence
                .Select(exists =>
                {
                    if (!exists)
                    {
                        reading = false;
                        Interlocked.Exchange(ref endedByDelete, 0);
                        onAbsent?.Invoke();
                        return (Switch: true, Stream: Observable.Return<object?>(null));
                    }

                    if (reading && Interlocked.CompareExchange(ref endedByDelete, 0, 1) == 0)
                        return (Switch: false, Stream: Observable.Empty<object?>());

                    reading = true;
                    return (Switch: true, Stream: Observable.Defer(read)
                        .Catch<object?, Exception>(error =>
                        {
                            if (!IsDeletedBoundNode(error, nodePath))
                                return Observable.Throw<object?>(error);
                            Interlocked.Exchange(ref endedByDelete, 1);
                            return Observable.Return<object?>(null);
                        }));
                })
                .Where(selection => selection.Switch)
                .Select(selection => selection.Stream)
                .Switch()
                // A refresh can re-open a read whose value is unchanged; the control's setter
                // must not run again for that same value.
                .DistinctUntilChanged(JsonElementValueComparer.Instance);
        });

    /// <summary>
    /// LIVE existence observations for the node at <paramref name="nodePath"/> — <c>true</c> while
    /// the index carries a row for exactly that path, <c>false</c> while it does not. Repeated
    /// <c>true</c> observations are kept because an <c>Updated</c> frame can represent a delete
    /// followed by recreation between provider snapshots.
    ///
    /// <para>The index TRAILS the durable store, which is what makes it sound as a gate in this
    /// direction: "the index has seen it" implies "the store has it", so the point read opened on
    /// a <c>true</c> can never be early. The lag that makes a query useless for CONTENT is exactly
    /// what makes it safe for EXISTENCE.</para>
    ///
    /// <para>🚨 <c>StringComparison.Ordinal</c>, never <c>OrdinalIgnoreCase</c>: mesh paths are
    /// case-SENSITIVE, and a case-insensitive match would let a DIFFERENT node satisfy the gate —
    /// re-minting the very NotFound the gate exists to prevent.</para>
    ///
    /// <para>🚨 <b>The CHANGE-STREAM surface (<c>Query&lt;T&gt;</c>), never the unified snapshot
    /// surface (<c>Query(request)</c>)</b>, and the difference is not a preference. The snapshot
    /// surface seeds every provider with <c>.StartWith(empty)</c> before <c>CombineLatest</c> so a
    /// fast provider need not wait for a slow one — its own comment calls the result "the brief
    /// leading all-empty frame". A gate built on it therefore answers <b>false FIRST, always</b>,
    /// including for a node that plainly exists: every binding in the portal would emit a spurious
    /// <c>null</c> and log the "does not exist" line below. <c>Query&lt;T&gt;</c> instead merges the
    /// providers' <c>Initial</c> frames into one authoritative full set and forwards the deltas
    /// after it, so the gate's first answer is a real one. (Found in review of #3536.)</para>
    ///
    /// <para><b>Deliberately NOT cached per path, and this was considered rather than overlooked.</b>
    /// A form with N node-bound controls opens N of these gates on the same path where one would do,
    /// and the obvious dedupe — a per-path <c>ConcurrentDictionary&lt;string, IObservable&lt;bool&gt;&gt;</c>
    /// holding a shared <c>Replay(1)</c> — is the shape this repo bans by name: a replayed subject
    /// LATCHES <c>OnError</c>, so one transient query fault would be replayed to every future binding
    /// on that path for the process's life (#1369). Trading a bounded, self-healing cost for an
    /// unbounded latched fault is the wrong direction, and the CONTENT leg behind the gate is already
    /// shared per path by <c>IMeshNodeStreamCache</c>. If this ever measures as a real cost, the fix
    /// is a mesh-scoped instance cache with fault-evicting semantics — not a bare dictionary.</para>
    ///
    /// <para>🚨 <b>The gate carries its own budget, because a gate that never answers is a control
    /// that spins forever with nothing logged</b> — the exact failure class <see cref="ReadBudget"/>
    /// exists to remove, reintroduced one level up if only the CONTENT leg were bounded. A query
    /// engine that produces no first frame degrades to <c>false</c>: the control draws empty (the
    /// same, safe direction as a real absence — and notably NOT "assume it is there", which would
    /// open the point read this whole gate exists to withhold), the degradation is LOGGED naming the
    /// node and the budget, and the subscription stays live so a late answer still switches the
    /// binding onto the owner's stream.</para>
    ///
    /// <para>🚨 <b>"Stays subscribed" now has a limit, and it is the honest one.</b> The query fan-in
    /// TERMINATES a read whose provider never delivered an Initial
    /// (<see cref="MeshWeaver.Mesh.QueryProviderStalledException"/>, policy
    /// <c>query-fanin-stall-terminal</c>), at a budget strictly WIDER than
    /// <see cref="ReadBudget"/>'s — so the order is: degrade to <c>false</c> and draw empty first,
    /// then, if the read is genuinely unanswerable, this observable faults. That fault is deliberately
    /// NOT caught here. A <c>.Catch(→ false)</c> would turn "nobody can answer this" into the same
    /// value a real absence produces, which is the lie the whole tri-state above exists to avoid;
    /// forwarded instead, <c>AreaErrorClassifier.IsStorageUnavailable</c> recognises it and the host
    /// renders its LOCALIZED "temporarily unavailable, worth re-opening" frame. The promise the
    /// paragraph above makes — a late answer still lands — holds for a read that is merely SLOW,
    /// which is the case it was written for; a terminal means there will be no late answer, and
    /// continuing to wait for one would be the gate spinning with nothing logged all over again.</para>
    /// </summary>
    private static IObservable<bool> Exists(
        IMeshService meshService, IMessageHub hub, string nodePath,
        TimeSpan? budget, IScheduler? scheduler)
        => meshService
            .Query<MeshNode>(MeshQueryRequest.FromQuery($"path:{nodePath}").AsSystem())
            // Keep a matching Updated frame even when presence stays true. A delete and recreate
            // between provider snapshots can be reported as only Updated, and a content read ended
            // by the delete must use that frame to attach to the recreated owner.
            .Where(change => change.ChangeType is QueryChangeType.Initial or QueryChangeType.Reset
                || change.Items.Any(node => string.Equals(node.Path, nodePath, StringComparison.Ordinal)))
            .Scan(false, (present, change) => FoldPresence(present, change, nodePath))
            .DegradeIfNoFirstEmission(
                fallback: false,
                onDegraded: failure => ReadBudget.Logger(hub)?.LogWarning(
                    "MeshNodeBinding: the existence gate for {Path} produced no answer — drawing the "
                    + "control empty and staying subscribed. {Reason}",
                    nodePath, failure.Message),
                reader: hub,
                target: nodePath,
                what: "node existence",
                budget: budget,
                scheduler: scheduler);

    /// <summary>
    /// Folds one <see cref="QueryResultChange{T}"/> into "is the node at <paramref name="nodePath"/>
    /// there?". <c>Initial</c> and <c>Reset</c> carry the FULL matching set and so are authoritative
    /// in both directions; the deltas carry only what changed, so a frame that does not mention this
    /// path says nothing about it and must leave the answer alone.
    ///
    /// <para>No <c>select:</c> projection is asked for upstream, deliberately:
    /// <see cref="MeshNode.Path"/> is COMPUTED from <c>Namespace</c> + <c>Id</c>, so a projection
    /// omitting either input yields an empty path and every comparison here would silently miss.</para>
    /// </summary>
    private static bool FoldPresence(bool present, QueryResultChange<MeshNode> change, string nodePath)
    {
        var names = change.Items.Any(n =>
            string.Equals(n.Path, nodePath, StringComparison.Ordinal));
        return change.ChangeType switch
        {
            QueryChangeType.Initial or QueryChangeType.Reset => names,
            QueryChangeType.Removed => names ? false : present,
            _ => names || present,
        };
    }

    /// <summary>
    /// The CONTENT leg: the owner's authoritative live stream for a node the gate has proven
    /// exists, projected onto the bound field and bounded on its first emission. Stays subscribed
    /// for the component lifetime — no <c>.Take(1)</c>, so later writes to the node keep arriving.
    /// </summary>
    private static IObservable<object?> FieldStream(
        IMessageHub hub, string nodePath, bool bindContent, string pointer,
        TimeSpan? firstValueBudget, IScheduler? scheduler)
    {
        var options = hub.JsonSerializerOptions;
        return hub.GetMeshNodeStream(nodePath)
            .Where(node => node is not null)
            .Select(node => (object?)EvaluateField(BindingRoot(node, bindContent, options), pointer))
            .DegradeIfNoFirstEmission(
                fallback: null,
                onDegraded: failure => ReadBudget.Logger(hub)?.LogWarning(
                    "MeshNodeBinding: '{Field}' on {Path} has no value yet — drawing the control "
                    + "empty and staying subscribed. {Reason}",
                    pointer, nodePath, failure.Message),
                reader: hub,
                target: nodePath,
                what: $"field '{pointer}'",
                budget: firstValueBudget,
                scheduler: scheduler);
    }

    internal static bool IsDeletedBoundNode(Exception error, string nodePath)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is MeshNodeReadEndedWithDeleteException deleted
                && string.Equals(deleted.NodePath, nodePath, StringComparison.Ordinal))
                return true;

            // The query can also report an existing row just before the owner is deleted. The
            // subsequent point read then gets the router's typed NotFound instead of a cache
            // invalidation. Match the exact requested path; another missing dependency is a fault.
            if (current is DeliveryFailureException { Failure.ErrorType: ErrorType.NotFound } failure
                && failure.Message.StartsWith($"No node found at '{nodePath}'", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Writes <paramref name="value"/> into the field at <paramref name="reference"/> on the node at
    /// <paramref name="nodePath"/> via a per-field read-modify-write through the node stream. Sets
    /// ONLY the edited field; everything else on the node (and its Content) is preserved. Cold —
    /// subscribes here with explicit error logging (the framework's cold-observable + AccessContext
    /// propagation rules apply on <c>.Subscribe()</c>).
    /// </summary>
    public static void Write(
        IMessageHub hub, ILogger logger, string nodePath, bool bindContent, string? subPath,
        JsonPointerReference reference, object? value, Action<Exception>? onError = null)
        => Save(hub, logger, nodePath, bindContent, subPath, reference, value)
            // Surface to the caller (the Blazor view pops a modal) instead of swallowing —
            // a swallowed combobox/selection write is the silent "screen disappears on select".
            .Subscribe(_ => { }, ex => onError?.Invoke(ex));

    /// <summary>
    /// The write <see cref="Write"/> performs, for a caller that has to know when the node has taken it: a
    /// click that follows an edit waits for that edit (MeshWeaver.Plugins#8734). Cold: the write runs on
    /// subscribe. Emits the saved node; a failure is logged and is the observable's error.
    /// </summary>
    /// <param name="hub">The hub the write is issued from.</param>
    /// <param name="logger">Receives the Warning line of a failed write.</param>
    /// <param name="nodePath">The node to write.</param>
    /// <param name="bindContent">Whether the field lives in the node's content or on the node itself.</param>
    /// <param name="subPath">Where the fields start below that root, or null.</param>
    /// <param name="reference">The field.</param>
    /// <param name="value">The new value; null clears the field.</param>
    /// <returns>The node after the write.</returns>
    public static IObservable<MeshNode> Save(
        IMessageHub hub, ILogger logger, string nodePath, bool bindContent, string? subPath,
        JsonPointerReference reference, object? value)
    {
        var valueNode = value is null ? null : JsonSerializer.SerializeToNode(value, hub.JsonSerializerOptions);
        var pointer = Combine(subPath, reference.Pointer);

        return hub.GetMeshNodeStream(nodePath)
            .Update(node => WithField(hub, node, bindContent, pointer, valueNode))
            .Do(_ => { }, ex => logger.LogWarning(ex,
                "MeshNodeBinding: write failed for {Path} field {Field}", nodePath, pointer));
    }

    /// <summary>
    /// Changes the field at <paramref name="reference"/> from the value the node holds when the write is
    /// applied, so an edit of a list (add one, remove one) never puts back what somebody else changed
    /// meanwhile. <paramref name="change"/> returning null leaves the node as it is. Cold; a refusal is
    /// the observable's error.
    /// </summary>
    internal static IObservable<MeshNode> Update(
        IMessageHub hub, string nodePath, bool bindContent, string? subPath,
        JsonPointerReference reference, Func<JsonElement?, JsonNode?> change)
    {
        var pointer = Combine(subPath, reference.Pointer);
        return hub.GetMeshNodeStream(nodePath).Update(node =>
            change(EvaluateField(BindingRoot(node, bindContent, hub.JsonSerializerOptions), pointer)) is { } value
                ? WithField(hub, node, bindContent, pointer, value)
                : node);
    }

    /// <summary><paramref name="node"/> with the field at <paramref name="pointer"/> set, everything else preserved.</summary>
    private static MeshNode WithField(
        IMessageHub hub, MeshNode node, bool bindContent, string pointer, JsonNode? value)
    {
        var options = hub.JsonSerializerOptions;
        if (bindContent)
        {
            var content = ToJsonObject(node.Content, options) ?? new JsonObject();
            SetField(content, pointer, value, options.PropertyNamingPolicy, ContentRootType(hub, node));
            return node with { Content = JsonSerializer.Deserialize<object>(content.ToJsonString(), options) };
        }

        // Whole-node mode: top-level node fields (Name/Description/Icon/Category/Order) plus
        // an optional nested content/… path. Round-trip the node through JSON, patch the
        // field, deserialize back — so an arbitrary form pointer maps onto the node's own
        // JSON shape without the editor hand-mapping every property.
        var nodeObj = JsonSerializer.SerializeToNode(node, options) as JsonObject ?? new JsonObject();
        SetField(nodeObj, pointer, value, options.PropertyNamingPolicy, typeof(MeshNode));
        return JsonSerializer.Deserialize<MeshNode>(nodeObj.ToJsonString(), options) ?? node;
    }

    /// <summary>
    /// The CLR type the content-mode write names missing keys against: the type of typed content; for
    /// ABSENT content, the content type the node's NodeType declares — resolved the way the reader
    /// materialises it (<see cref="IMeshContentTypeRegistry.TryResolveByNodeType"/>), so the first edit of
    /// a node created without content (a NodeType's <c>Configuration</c>) lands under the key
    /// <c>ContentAs&lt;T&gt;</c> reads; <c>null</c> for untyped (raw JSON) content, whose keys stay
    /// verbatim.
    /// </summary>
    private static Type? ContentRootType(IMessageHub hub, MeshNode node)
    {
        if (node.Content is JsonElement or JsonNode)
            return null;
        if (node.Content is not null)
            return node.Content.GetType();
        return !string.IsNullOrEmpty(node.NodeType)
               && hub.ServiceProvider.GetService<IMeshContentTypeRegistry>() is { } registry
               && registry.TryResolveByNodeType(node.NodeType, out var declared)
            ? declared
            : null;
    }

    /// <summary>Joins an optional content sub-path (e.g. <c>"composer"</c>) with a field pointer
    /// (e.g. <c>"harness"</c>) into a single JSON-pointer-style path (<c>"composer/harness"</c>).</summary>
    private static string Combine(string? subPath, string pointer)
        => string.IsNullOrEmpty(subPath) ? pointer : $"{subPath}/{pointer.TrimStart('/')}";

    /// <summary>The JSON object the form's field pointers resolve against: the node's Content
    /// (content mode) or the whole node (fields mode).</summary>
    private static JsonObject? BindingRoot(MeshNode node, bool bindContent, JsonSerializerOptions options)
        => bindContent
            ? ToJsonObject(node.Content, options)
            : JsonSerializer.SerializeToNode(node, options) as JsonObject;

    private static JsonObject? ToJsonObject(object? content, JsonSerializerOptions options)
    {
        if (content is null) return null;
        try
        {
            return content is JsonElement je
                ? JsonNode.Parse(je.GetRawText()) as JsonObject
                : JsonSerializer.SerializeToNode(content, options) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Evaluates a JSON-pointer-style field path (supports nested <c>a/b</c>) against
    /// <paramref name="root"/>, case-insensitively, returning the value as a <see cref="JsonElement"/>
    /// (or <c>null</c> when any segment is missing). Leading <c>/</c> is tolerated.
    /// </summary>
    internal static JsonElement? EvaluateField(JsonObject? root, string pointer)
    {
        if (root is null) return null;
        JsonNode? node = root;
        foreach (var segment in SplitPointer(pointer))
        {
            node = Descend(node, segment);
            if (node is null) return null;
        }
        if (ReferenceEquals(node, root)) return null; // empty pointer → no field value
        return JsonSerializer.Deserialize<JsonElement>(node.ToJsonString());
    }

    /// <summary>
    /// One read step: a key on an object (case-insensitively) or an ELEMENT on an array when the
    /// segment is a valid index. Null for a missing key, an out-of-range or non-numeric index, and
    /// for a scalar (which has nothing to descend into).
    ///
    /// <para>🚨 The array arm is why this exists (issue #3862). Without it every pointer THROUGH an
    /// array read as absent — `courses/0/notes` returned null even though the value was there — and
    /// the write side then "repaired" the shape by replacing the array outright.</para>
    /// </summary>
    private static JsonNode? Descend(JsonNode? node, string segment) => node switch
    {
        JsonObject obj => GetCaseInsensitive(obj, segment),
        JsonArray arr when TryIndex(segment, arr.Count, out var i) => arr[i],
        _ => null,
    };

    /// <summary>A pointer segment that addresses an EXISTING array element: digits only (so no
    /// sign, no whitespace, no hex) and inside the array's current bounds.</summary>
    private static bool TryIndex(string segment, int count, out int index)
        => int.TryParse(segment, System.Globalization.NumberStyles.None,
               System.Globalization.CultureInfo.InvariantCulture, out index)
           && index >= 0 && index < count;

    /// <summary>Sets the field at <paramref name="pointer"/> on <paramref name="root"/> (creating
    /// intermediate objects), matching an existing key case-insensitively so we patch the SAME key
    /// the node already uses rather than adding a casing-variant duplicate.
    ///
    /// <para>🚨 A key the object does NOT hold yet, whose segment names a CLR PROPERTY of
    /// <paramref name="rootType"/> (followed down the pointer), is created under that property's
    /// SERIALIZED name (<c>[JsonPropertyName]</c>, else <paramref name="namingPolicy"/>). Forms bind
    /// with CLR names (<c>nameof(MeshNode.Order)</c> → <c>Order</c>) and the hub serializer omits
    /// null members, so a field still unset on the node has no key to match: writing <c>Order</c>
    /// next to the camelCase members was dropped on the case-sensitive deserialize back, and the first
    /// edit of an unset field was silently lost.</para>
    ///
    /// <para>Every other missing key is written VERBATIM: a dictionary key, a key inside an untyped
    /// (<c>object</c> / <see cref="JsonElement"/> / <see cref="JsonObject"/>) member, or any key when
    /// the root type is unknown. Those keys are data, not member names — renaming
    /// <c>defaultValues/CustomKey</c> to <c>customKey</c> would store the value where a
    /// case-sensitive lookup for <c>CustomKey</c> never finds it.</para>
    ///
    /// <para>Clearing (a null value) removes the key where the reader cannot hold a null — see
    /// <see cref="NullIsNoValue"/>.</para></summary>
    /// <param name="root">The object the pointer resolves against.</param>
    /// <param name="pointer">The field path, <c>/</c>-separated.</param>
    /// <param name="value">The value to write.</param>
    /// <param name="namingPolicy">The serializer's property naming policy.</param>
    /// <param name="rootType">The CLR type <paramref name="root"/> serializes; <c>null</c> when
    /// unknown, which keeps every missing key verbatim.</param>
    internal static void SetField(JsonObject root, string pointer, JsonNode? value,
        JsonNamingPolicy? namingPolicy = null, Type? rootType = null)
    {
        var segments = SplitPointer(pointer).ToArray();
        if (segments.Length == 0) return;
        var names = SerializedNames(segments, rootType, namingPolicy);
        JsonNode current = root;
        for (var i = 0; i < segments.Length - 1; i++)
            current = DescendForWrite(current, segments[i], pointer, names[i]);
        if (value is null && current is JsonObject map && ExistingKeyOrSelf(map, segments[^1]) is var key
            && NullIsNoValue(segments, rootType, map[key]))
        {
            map.Remove(key);
            return;
        }
        AssignLeaf(current, segments[^1], value, pointer, names[^1]);
    }

    private static string ExistingKeyOrSelf(JsonObject obj, string segment) => ExistingKey(obj, segment) ?? segment;

    /// <summary>
    /// Whether clearing the leaf must REMOVE its key, because the reader could not hold a null there: an
    /// entry of a map with non-nullable values (<c>contextWindowTokens/{model id}</c>, a map to
    /// <c>int</c>). A stored null there made the WHOLE content fail to deserialize. When no CLR type is
    /// known, a number or a switch is treated the same way, and a key that is not there stays away: absent
    /// reads as "not set" for every member type, null only for some.
    /// </summary>
    /// <param name="segments">The field path.</param>
    /// <param name="rootType">The CLR type of the root, or null when unknown.</param>
    /// <param name="existing">The value stored under the key now.</param>
    private static bool NullIsNoValue(string[] segments, Type? rootType, JsonNode? existing)
    {
        if (rootType is null)
            return existing?.GetValueKind() is null or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;
        return ContainerType(segments, rootType) is { } container
               && DictionaryValueType(container) is { IsValueType: true } value
               && Nullable.GetUnderlyingType(value) is null;
    }

    /// <summary>The key a write lands on: the existing key (case-insensitively), else the member's
    /// serialized name when the segment names a typed member, else the segment verbatim.</summary>
    private static string WriteKey(JsonObject obj, string segment, string? serializedName)
        => ExistingKey(obj, segment) ?? serializedName ?? segment;

    /// <summary>
    /// For each segment, the serialized name of the CLR property it names — walking
    /// <paramref name="rootType"/> down the pointer — or <c>null</c> where the segment is not a typed
    /// member (a dictionary key, an array index, anything below an untyped member, or an unknown root).
    /// </summary>
    private static string?[] SerializedNames(string[] segments, Type? rootType, JsonNamingPolicy? namingPolicy)
        => Walk(segments, rootType, namingPolicy).Names;

    /// <summary>The CLR type of the object the LAST segment is a key of, or null when unknown.</summary>
    private static Type? ContainerType(string[] segments, Type? rootType)
        => Walk(segments, rootType, null).Container;

    private static (string?[] Names, Type? Container) Walk(string[] segments, Type? rootType, JsonNamingPolicy? namingPolicy)
    {
        var names = new string?[segments.Length];
        Type? container = null;
        var type = rootType;
        for (var i = 0; i < segments.Length && type is not null; i++)
        {
            if (i == segments.Length - 1)
                container = type;
            var segment = segments[i];
            if (DictionaryValueType(type) is { } dictionaryValue)
            {
                type = dictionaryValue == typeof(object) ? null : dictionaryValue;
                continue; // a dictionary key is data: verbatim
            }
            if (type != typeof(string) && ElementType(type) is { } element)
            {
                type = element == typeof(object) ? null : element;
                continue; // an index
            }
            if (!IsTypedObject(type))
                break;
            var property = type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .FirstOrDefault(p => p.GetIndexParameters().Length == 0
                    && (string.Equals(p.Name, segment, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(JsonNameAttribute(p), segment, StringComparison.OrdinalIgnoreCase)));
            if (property is null)
                break;
            names[i] = JsonNameAttribute(property) ?? namingPolicy?.ConvertName(property.Name) ?? property.Name;
            type = property.PropertyType;
        }
        return (names, container);
    }

    private static string? JsonNameAttribute(System.Reflection.PropertyInfo property)
        => (property.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), true)
            .FirstOrDefault() as System.Text.Json.Serialization.JsonPropertyNameAttribute)?.Name;

    /// <summary>A CLR object whose members serialize as properties — not a primitive, not untyped JSON.</summary>
    private static bool IsTypedObject(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        return t != typeof(object) && t != typeof(string) && !t.IsPrimitive && !t.IsEnum
               && !typeof(JsonNode).IsAssignableFrom(t) && t != typeof(JsonElement);
    }

    private static Type? DictionaryValueType(Type type)
        => type.GetInterfaces().Append(type)
            .Where(i => i.IsGenericType)
            .Where(i => i.GetGenericTypeDefinition() == typeof(IDictionary<,>)
                        || i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>))
            .Select(i => i.GetGenericArguments()[1])
            .FirstOrDefault()
           ?? (typeof(System.Collections.IDictionary).IsAssignableFrom(type) ? typeof(object) : null);

    private static Type? ElementType(Type type)
        => type.IsArray
            ? type.GetElementType()
            : type.GetInterfaces().Append(type)
                .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                .Select(i => i.GetGenericArguments()[0])
                .FirstOrDefault();
    /// <summary>
    /// One WRITE step: returns the container to descend into, creating a missing one as an object.
    ///
    /// <para>🚨 THE DATA-LOSS FIX (issue #3862). This used to be typed <c>JsonObject</c> and read
    /// <c>if (obj[key] is JsonObject child) … else obj[key] = new JsonObject()</c> — so an existing
    /// <see cref="JsonArray"/> did not match the pattern and was REPLACED by an empty object. A
    /// write to <c>courses/0/notes</c> turned <c>[{"course":"DataModeling","notes":""}]</c> into
    /// <c>{"0":{"notes":"…"}}</c>: every sibling element gone, and the node then failed to
    /// deserialize back into <c>ImmutableList&lt;T&gt;</c> at all, so the whole list disappeared.</para>
    ///
    /// <para>🚨 An incompatible intermediate now THROWS rather than being replaced. Silently
    /// replacing is what destroyed data; the caller (<see cref="Write"/>) already surfaces the fault
    /// through its <c>onError</c> arm, so the edit fails visibly instead of committing a corrupted
    /// shape.</para>
    /// </summary>
    private static JsonNode DescendForWrite(JsonNode current, string segment, string pointer, string? serializedName)
    {
        switch (current)
        {
            case JsonObject obj:
            {
                var key = WriteKey(obj, segment, serializedName);
                switch (obj[key])
                {
                    case JsonObject child: return child;
                    case JsonArray arr: return arr;
                    case null:
                        var created = new JsonObject();
                        obj[key] = created;
                        return created;
                    default:
                        throw Incompatible(pointer, segment, obj[key]);
                }
            }
            case JsonArray arr2:
            {
                if (!TryIndex(segment, arr2.Count, out var index))
                    throw new InvalidOperationException(
                        $"Cannot write '{pointer}': segment '{segment}' does not address an element of "
                        + $"the array it traverses (length {arr2.Count}). Writing would have replaced the "
                        + "array and lost every element.");
                switch (arr2[index])
                {
                    case JsonObject child: return child;
                    case JsonArray nested: return nested;
                    case null:
                        var created = new JsonObject();
                        arr2[index] = created;
                        return created;
                    default:
                        throw Incompatible(pointer, segment, arr2[index]);
                }
            }
            default:
                throw Incompatible(pointer, segment, current);
        }
    }

    /// <summary>Writes the final segment, on an object key or an array element.</summary>
    private static void AssignLeaf(JsonNode current, string segment, JsonNode? value, string pointer, string? serializedName)
    {
        switch (current)
        {
            case JsonObject obj:
                obj[WriteKey(obj, segment, serializedName)] = value;
                return;
            case JsonArray arr when TryIndex(segment, arr.Count, out var index):
                arr[index] = value;
                return;
            case JsonArray arr2:
                throw new InvalidOperationException(
                    $"Cannot write '{pointer}': segment '{segment}' does not address an element of the "
                    + $"array it targets (length {arr2.Count}).");
            default:
                throw Incompatible(pointer, segment, current);
        }
    }

    private static InvalidOperationException Incompatible(string pointer, string segment, JsonNode? found)
        => new($"Cannot write '{pointer}': segment '{segment}' traverses a "
               + $"{found?.GetValueKind().ToString() ?? "null"} value, which is not a container. "
               + "Refusing to replace it — that would discard the value already stored there.");

    private static IEnumerable<string> SplitPointer(string pointer)
        => (pointer ?? string.Empty)
            .TrimStart('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Replace("~1", "/").Replace("~0", "~"));

    private static JsonNode? GetCaseInsensitive(JsonObject obj, string key)
    {
        if (obj.TryGetPropertyValue(key, out var exact))
            return exact;
        foreach (var kvp in obj)
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
                return kvp.Value;
        return null;
    }

    private static string? ExistingKey(JsonObject obj, string key)
    {
        if (obj.ContainsKey(key)) return key;
        foreach (var kvp in obj)
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
                return kvp.Key;
        return null;
    }

    /// <summary>Equality over the boxed <see cref="JsonElement"/>s the binding emits, so an echo of
    /// our own write (or a no-op re-emission) is filtered by <c>DistinctUntilChanged</c> rather than
    /// re-running the setter every node tick.</summary>
    private sealed class JsonElementValueComparer : IEqualityComparer<object?>
    {
        public static readonly JsonElementValueComparer Instance = new();

        public new bool Equals(object? x, object? y)
        {
            if (x is null && y is null) return true;
            if (x is null || y is null) return false;
            if (x is JsonElement xe && y is JsonElement ye)
                return xe.GetRawText() == ye.GetRawText();
            return x.Equals(y);
        }

        public int GetHashCode(object? obj)
            => obj is JsonElement je ? je.GetRawText().GetHashCode() : obj?.GetHashCode() ?? 0;
    }
}
