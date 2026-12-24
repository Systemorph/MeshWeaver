using System;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Text.Json.Nodes;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Hosting;

/// <summary>
/// The <c>IMeshService.UpdateNode</c> pipeline: existence check + client-side
/// <see cref="INodeValidator"/> (Update) run + the canonical <c>stream.Update</c>.
/// Reconstructs the pre-checks the deleted <c>UpdateNodeRequest</c> handler performed so the
/// <c>IMeshService</c> surface keeps mapping rejections to the documented exception types:
/// a missing node → <see cref="InvalidOperationException"/> ("Node not found"); a validator
/// rejection → <see cref="UnauthorizedAccessException"/>.
/// <para>RLS / structural validators (<see cref="IOwnerEnforcedNodeValidator"/>) are
/// SKIPPED here — RLS on Update is enforced authoritatively by the owning per-node hub's
/// <c>[RequiresPermission(Update)]</c> pipeline and surfaced by <c>UpdateRemote</c>. Only
/// app-integrity validators (version, name, …) run client-side.</para>
/// </summary>
internal static class NodeUpdatePipeline
{
    /// <summary>Validates <paramref name="node"/> and writes it to its owner.</summary>
    /// <param name="hub">The hub that issues the write.</param>
    /// <param name="node">The proposed node: what the validators judge, and what is written when
    /// <paramref name="applyTo"/> is null (a full-entity write).</param>
    /// <param name="applyTo">For a PARTIAL write: the same change, expressed as a function of the live node. It runs
    /// inside the write, so a member another writer added after the caller's read is kept instead of being
    /// written back out of existence by <paramref name="node"/>, which was composed from that older read. It may run
    /// more than once and must be pure. A throw refuses the write and surfaces to the caller.</param>
    public static IObservable<MeshNode> UpdateWithValidation(
        IMessageHub hub, MeshNode node, Func<MeshNode, MeshNode>? applyTo = null)
    {
        var accessService = hub.ServiceProvider.GetService<AccessService>();
        var ctx = accessService?.Context ?? accessService?.CircuitContext;

        // 1. Read the existing node (authoritative, via the owning hub) — needed both for
        //    the not-found check and as ExistingNode for Update validators. A 10s ceiling
        //    bounds the read; for a path no node owns it never emits non-null → not found.
        return hub.GetMeshNodeStream(node.Path)
            .Where(n => n is not null)
            .Take(1)
            .Timeout(TimeSpan.FromSeconds(10))
            .Catch<MeshNode, Exception>(ex =>
                // 🚨 A VERDICT AND A NON-VERDICT ARE NOT THE SAME ANSWER, and this seam used to
                // report them as one. A DeliveryFailureException from the owner/routing IS a
                // verdict — the mesh looked and there is no node there. The 10s Timeout is NOT:
                // it means the per-node hub never completed its handshake, which is exactly what
                // a node whose NodeType no longer resolves does. Collapsing both into
                // "Node not found" told a caller that an EXISTING node was absent, and the only
                // repair that reads as sensible from there is delete-and-recreate — on live
                // content. This is the same lie the READ path was fixed for (#974), which is why
                // MeshOperations.UnavailableMessage spells out "this is NOT 'not found'".
                Observable.Throw<MeshNode>(ex switch
                {
                    DeliveryFailureException => new InvalidOperationException(
                        $"Node not found: {node.Path}"),
                    TimeoutException => new InvalidOperationException(
                        $"Unavailable: {node.Path} — this update could not read the node's current "
                        + "state, so it is UNKNOWN whether the node exists. This is NOT 'not "
                        + "found': do not delete or recreate anything on the strength of it. A "
                        + "node whose NodeType no longer resolves fails exactly this way. "
                        + "Retry shortly.", ex),
                    _ => ex
                }))
            .SelectMany(existing => RunUpdateValidators(hub, node, existing, ctx)
                .SelectMany(error => error is not null
                    ? Observable.Throw<MeshNode>(error)
                    // 3. All validators passed → the canonical write, under the caller's
                    //    identity (see DoUpdate). The version bump happens INSIDE the write
                    //    lambda, off the live node it receives — not off this early `existing`
                    //    read, which is already stale by the time the cross-hub write lands.
                    : DoUpdate(hub, accessService, ctx, node, applyTo)));
    }

    // The canonical write. 🚨 Re-establish the caller's identity at SUBSCRIBE: the
    // existence-read continuation above runs on a pool thread that lost the AsyncLocal
    // AccessContext, and UpdateRemote captures accessService.Context at subscribe time —
    // so without this a viewer's cross-hub update would go out under the wrong (e.g. hub/
    // system) identity and the owner's [RequiresPermission(Update)] check would NOT deny
    // it (the McpUpdate_User1CannotUpdate regression). Observable.Using sets the context
    // before UpdateRemote's capture and restores it when the write observable terminates.
    private static IObservable<MeshNode> DoUpdate(
        IMessageHub hub, AccessService? accessService, AccessContext? ctx, MeshNode node,
        Func<MeshNode, MeshNode>? applyTo)
        => Observable.Using(
            () => accessService is not null && ctx is not null
                ? accessService.SwitchAccessContext(ctx)
                : Disposable.Empty,
            // 🚨 Use the lambda parameter (the LIVE owner-reconciled node) as the write
            // base — never discard it (`_ => node`). A client/subscriber NEVER mints a
            // version: it carries the BASE version it just observed (the live node's),
            // and the OWNER assigns the fresh monotonic version on apply. Bumping the
            // version client-side (the old `Math.Max(existing,…) + 1`) ships a frame
            // whose base is out of date by the time it lands, so the owner's
            // version-guarded merge mishandles it — the read-your-writes-after-update bug.
            _ =>
            {
                // The icon rule (IconSafety), re-judged INSIDE the write against `live`. The
                // validator above judged the change against the `existing` it read, and another
                // writer can move the node between that read and this lambda: a stored refused
                // icon repaired meanwhile would otherwise pass as "unchanged" and be written back
                // over the repair. Same CHANGE-not-state rule; a refusal leaves `live` untouched and
                // surfaces as the validator's UnauthorizedAccessException. Last run wins.
                string? iconRefusal = null;
                var write = hub.GetMeshNodeStream(node.Path)
                .Update(live =>
                {
                    // 🚨 No-op gate BEFORE the LastModified re-stamp: an UpdateNode carrying a
                    // node identical to the live one (an importer re-asserting state, an MCP
                    // update that changed nothing, a plugin re-install of unchanged content)
                    // must NOT bump the version or persist a history row. Normalise the two
                    // framework-owned fields to the live values so only REAL field differences
                    // count, then return the LIVE instance — the stream's reference-equality
                    // no-op gate completes the write without touching anything.
                    // 🚨 CREATION METADATA IS THE LIVE NODE'S — AN UPDATE NEVER CHANGES IT.
                    // CreatedDate / CreatedBy are set once, at creation: Postgres holds
                    // created_date / created_by IMMUTABLE (INSERT only, never in the ON CONFLICT
                    // SET), and CreatedDate is the create rollback's lineage token. So whatever the
                    // caller's node carries — default / null from an omitted key (the MCP `update`
                    // tool, which sends what the agent passes, reset both this way), or a value it
                    // names — the live values win. Writing a caller's value would make the live node
                    // advertise a creation stamp the durable row never stores, reverting on reload.
                    // That holds just as much when the live node has NO stamp (a node imported
                    // without one, a projection-hydrated instance): its row already exists, so a
                    // stamp an update supplied would still never be stored. An update therefore
                    // keeps the live values UNCONDITIONALLY — a node without a stamp stays without
                    // one (#6745). Applied BEFORE the no-op gate, so an update that differs from
                    // the live node only in creation metadata is a no-op.
                    var candidate = (applyTo is null ? node : applyTo(live)) with
                    {
                        Version = live.Version,
                        LastModified = live.LastModified,
                        CreatedDate = live.CreatedDate,
                        CreatedBy = live.CreatedBy,
                    };
                    var refusedIcon = string.Equals(candidate.Icon, live.Icon, StringComparison.Ordinal)
                        ? null
                        : IconSafety.Refusal(candidate.Icon);
                    Volatile.Write(ref iconRefusal, refusedIcon);
                    if (refusedIcon is not null)
                        return live;
                    if (MeshNode.SerializedEquals(live, candidate, hub.JsonSerializerOptions))
                        return live;
                    // 🚨 Re-stamp LastModified at APPLY time (real change only).
                    // NodeFactory.UpdateNode carries the caller's node verbatim, whose
                    // LastModified is the value the caller READ (e.g. `current with { … }`),
                    // NOT the edit time — so without this the node persists with a stale
                    // LastModified. NodeType IsDirty / CurrentSourceVersions key on
                    // LastModified.UtcTicks, so a stale stamp leaves an edited source
                    // looking clean and the V2 recompile never fires
                    // (SyncedQueryFreshnessContractTest pins exactly this). Prod's
                    // CachingStorageAdapter stamps it too; the in-memory adapter does
                    // not, so the owner-apply lambda here is the one place every
                    // storage config shares.
                    return candidate with { LastModified = DateTimeOffset.UtcNow };
                });
                return write
                    .Where(_ => Volatile.Read(ref iconRefusal) is null)
                    .Concat(Observable.Defer(() => Volatile.Read(ref iconRefusal) is { } refusal
                        ? Observable.Throw<MeshNode>(new UnauthorizedAccessException(
                            IconSafety.RefusalMessage(node.Path, refusal)))
                        : Observable.Empty<MeshNode>()));
            });

    // 🚨 A VALIDATOR COMPARES THE EXISTING NODE WITH THE PROPOSED ONE, SO BOTH MUST BE TYPED
    // ALIKE — and the pipeline, not the validator, owes it that (#3056 fallout, found by the
    // Plugins UpdateNode_VersionDowngrade_ShouldFail test on 2026-09-02).
    //
    // `existing` arrives through MeshNodeStreamCache.GetStream, which re-types the cache's raw
    // JSON with THIS hub's registry — and a content type this hub never registered stays a
    // JsonElement there. Until #3056, every hub registered every type it ever posted as a SIDE
    // EFFECT: MessageService.Post rendered each delivery through the logging options eagerly
    // (the argument was built before the LogDebug call), and ObjectPolymorphicConverter.Write
    // calls typeRegistry.GetOrAddType for each value it meets. A hub that had merely handed a
    // typed instance to CreateNode therefore "knew" the type when it read the node back. #3056
    // removed that render (it was the OOM), and with it the accidental registration — so a
    // validator written as `context.ExistingNode.Content is Versioned e && context.Node.Content
    // is Versioned p && p.Version < e.Version` now sees a JsonElement on the left, skips its
    // own `if`, and answers Valid. A refused write went through with nothing logged as an error.
    //
    // The proposed node carries a LIVE CLR instance of exactly the type the existing content
    // must have (same node, same NodeType), and this hub demonstrably holds that type: it is
    // the type authority for this update. Deserialise the degraded snapshot AS that type, here,
    // on the hub that runs the validators — the same recovery ContentAs<T> performs at a
    // consumer, done once for every validator instead of being each one's problem. A snapshot
    // that will not deserialise as the proposal's type is left as it was (logged loud by As):
    // hiding a shape mismatch from the validators would be a second silent pass.
    //
    // 🚨 "SAME NODETYPE" IS A PRECONDITION, NOT AN ASIDE — and an in-place retype is exactly
    // where it is false (#3803). An update may legitimately change a node's NodeType (it is the
    // sanctioned repair for a mistyped node — DanglingNodeTypeUpdateTest pins that route), and
    // then the proposal's CLR type is the type of the content the node is MOVING TO, never the
    // type of the snapshot it is moving FROM. Typing the snapshot by it is not recovery, it is
    // MANUFACTURE, and System.Text.Json makes the manufacture silent: UnmappedMemberHandling is
    // Skip, so the old node's bytes deserialise CLEANLY into the new type whenever the new
    // type's members are present or defaultable. The validators are then handed a well-formed
    // instance of a state the node was never in — old values under new member names, every
    // member the old content did not carry defaulted — and a typed comparison
    // (`ExistingNode.Content is TNew e && Node.Content is TNew p && …`) compares the proposal
    // against that ghost and answers on it. Where the conversion instead throws, `As` returns
    // null and the snapshot is left untyped, which is the #3056 silent pass all over again.
    //
    // 🚨 And the pipeline can add NOTHING legitimate here. MeshNodeStreamExtensions.
    // EnsureTypedContent runs on EVERY emission of the stream this `existing` came from, and it
    // already offers the snapshot the EXACT recovery — IMeshContentTypeRegistry.
    // TryRecoverForNodeType keyed on the node's OWN NodeType — plus a late re-type wait for a
    // content type that is not registered yet. A snapshot still untyped by the time it reaches
    // this method is untyped because nothing in the process can type it. So on a retype: leave
    // it, and SAY SO, rather than fabricating an answer no one asked for.
    //
    // 🚨 AND THE NODETYPE STRING IS NOT THE PRECONDITION — THE CONTENT TYPE IS (#4597). The two
    // coincide for almost every update, which is why the retype gate above was written on the
    // NodeType alone; they come apart whenever a writer proposes content of a DIFFERENT record
    // under an unchanged (or omitted) NodeType. Production does that routinely: a markdown-shaped
    // writer saving over a node whose NodeType declares a plugin record, an importer whose fallback
    // parser produced MarkdownContent for a type it could not parse. In that state the proposal is
    // no more the type authority than it is on a retype, and the SAME manufacture follows —
    // UnmappedMemberHandling.Skip binds the stored bytes into the proposed record whenever its
    // members are defaultable, so the validators get a ghost: the old values under new member
    // names, everything else defaulted. That is #1379's lesson, which
    // IMeshContentTypeRegistry.TryRecoverForNodeType and ContentSchemaValidator both already apply
    // and this seam did not: "the map said so" — here, "the proposal said so" — must never be
    // enough on its own to reshape content.
    //
    // 🚨 It is also why #4597 reads as a pipeline FAILURE in the log when nothing failed. Where the
    // conversion cannot happen, As reports it as a recovery failure at Error ("value is
    // EmailContent (DynamicNode_Essentials_Email), not convertible") — and a plugin-typed node
    // saved by a markdown-shaped writer produced exactly that, four times in twelve days, each
    // filed as an incident. Nothing was broken: the update proceeded and the snapshot was left
    // alone, which is the correct outcome. Asking a question we have no business asking, and then
    // reporting the answer as a fault, is what made it look otherwise. So ASK FIRST — the content
    // itself is the authority on what it is — and when the answer is no, say the true thing at
    // Warning: the validators are deciding on a snapshot typed differently from the proposal, so a
    // typed comparison will skip.
    private static MeshNode WithExistingContentTyped(IMessageHub hub, MeshNode node, MeshNode existing)
        => WithExistingContentTyped(
            node,
            existing,
            hub.JsonSerializerOptions,
            hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(typeof(NodeUpdatePipeline)));

    /// <summary>
    /// The seam itself, with its two dependencies passed rather than resolved — so the contract
    /// above can be measured against the hub's REAL serializer options while the diagnostics are
    /// captured (<c>NodeUpdateContentTypeChangeTest</c>).
    /// </summary>
    internal static MeshNode WithExistingContentTyped(
        MeshNode node, MeshNode existing, JsonSerializerOptions options, ILogger? logger)
    {
        var proposed = node.Content;
        if (proposed is null or JsonElement or JsonNode || existing.Content is null)
            return existing;

        if (RetypesTheNode(node, existing))
        {
            if (existing.Content is JsonElement or JsonNode)
                // Warning, not Error: the update itself is legitimate and proceeds. What is worth
                // knowing is that the validators are deciding on untyped existing content — the
                // one state in which a typed comparison silently skips. Names the two NodeTypes
                // and the path; carries no content (see ObjectAsExtensions.LogRecoveryFailure).
                logger?.LogWarning(
                    "Update retypes {Path} from NodeType '{ExistingNodeType}' to "
                    + "'{ProposedNodeType}' and its existing content is untyped. The proposal's "
                    + "content type belongs to the type the node is moving TO, so it cannot type "
                    + "the snapshot it is moving FROM, and the exact recovery "
                    + "(IMeshContentTypeRegistry keyed on the EXISTING NodeType) has already been "
                    + "tried at the stream read. Update validators will see this side untyped, so "
                    + "a typed comparison will skip: register the existing NodeType's content type "
                    + "where this update runs.",
                    existing.Path, existing.NodeType, node.NodeType);
            return existing;
        }

        var proposedType = proposed.GetType();
        if (!ContentDiscriminator.Admits(existing.Content, proposedType))
        {
            // Warning, not Error, and for the same reason as the retype branch above: the update is
            // legitimate and proceeds. What is worth knowing is that the two sides are typed
            // differently, so a validator's typed comparison will skip — the one state in which it
            // silently answers Valid. Names both content types and the path; carries no content.
            logger?.LogWarning(
                "Update of {Path} proposes content typed '{ProposedContentType}' while the stored "
                + "content is {ExistingContentType}, and the node's NodeType is unchanged. The "
                + "proposal is therefore NOT the type authority for the stored snapshot, which is "
                + "left as it is: reading it as the proposed type would bind the old bytes into "
                + "the new record and manufacture a state the node was never in. Update validators "
                + "will see the two sides typed differently, so a typed comparison will skip — "
                + "write content of the type this NodeType declares, or change the NodeType with "
                + "the content.",
                existing.Path, proposedType.Name, Describe(existing.Content));
            return existing;
        }

        // 🚨 ADMITTED IS NOT CLAIMED (#5736, #4597's surviving half). `Admits` lets discriminator-less
        // JSON through because it contradicts nothing — but it CLAIMS nothing either, so when it then
        // fails to bind, the seam has learned "these bytes are not a {proposed}", the same answer the
        // refused branch above reports at Warning. Routing that answer through As's logger filed it at
        // Error as "could not recover value: JsonException" — for a bare-string markdown body (a
        // SANCTIONED shape: WithMarkdownContent keeps a string a string) and for the legacy
        // `{"markdown": …}` key (#4600's Unreadable shape) alike, on the very update that REPLACES
        // that content. Only content that NAMES the proposed record and still will not bind is
        // corrupt, and that one keeps As's Error: the writer that stored it is the defect.
        var claimsItsType = NamesItsOwnType(existing.Content);
        var typed = existing.Content.As(
            proposedType, options, claimsItsType ? logger : null, existing.Path);
        if (typed is null && !claimsItsType)
        {
            logger?.LogWarning(
                "Update of {Path} proposes content typed '{ProposedContentType}' while the stored "
                + "content is {ExistingShape} carrying no $type that does not bind to that record. "
                + "It never claimed to be one, so this is not a failed recovery: the stored "
                + "snapshot is left as it is, and Update validators will see it untyped, so a "
                + "typed comparison will skip. The update proceeds and replaces it.",
                existing.Path, proposedType.Name, JsonShape(existing.Content));
            return existing;
        }
        return typed is null || ReferenceEquals(typed, existing.Content)
            ? existing
            : existing with { Content = typed };
    }

    /// <summary>
    /// Whether <paramref name="content"/> states its own record: a live CLR instance always does; JSON
    /// only when it carries a string <c>$type</c>. Discriminator-less JSON makes no claim, so a failed
    /// bind of it is an answer, not a fault (see <see cref="WithExistingContentTyped(MeshNode, MeshNode, JsonSerializerOptions, ILogger?)"/>).
    /// </summary>
    private static bool NamesItsOwnType(object content) => content switch
    {
        JsonElement je => Discriminator(je) != "<none>",
        JsonNode jn => Discriminator(jn) != "<none>",
        _ => true,
    };

    /// <summary>The JSON KIND of discriminator-less content, for the diagnostic — never its members or values.</summary>
    private static string JsonShape(object content) => content switch
    {
        JsonElement je => $"a JSON {je.ValueKind.ToString().ToLowerInvariant()}",
        JsonNode jn => $"a JSON {jn.GetValueKind().ToString().ToLowerInvariant()}",
        _ => content.GetType().Name,
    };

    /// <summary>
    /// How the stored content NAMES ITS OWN TYPE, for the diagnostic above — the CLR type and its
    /// assembly for a live instance (dynamic node assemblies compile without namespaces, so the
    /// bare name alone is not diagnosable), the <c>$type</c> discriminator for JSON. Type names
    /// only: content is never exported to a log (see <c>ObjectAsExtensions.LogRecoveryFailure</c>).
    /// </summary>
    private static string Describe(object content) => content switch
    {
        JsonElement je => $"JSON carrying $type '{Discriminator(je)}'",
        JsonNode jn => $"JSON carrying $type '{Discriminator(jn)}'",
        _ => $"{content.GetType().FullName} ({content.GetType().Assembly.GetName().Name})",
    };

    private static string Discriminator(JsonElement content)
        => content.ValueKind == JsonValueKind.Object
           && content.TryGetProperty("$type", out var t)
           && t.ValueKind == JsonValueKind.String
            ? t.GetString() ?? "<null>"
            : "<none>";

    private static string Discriminator(JsonNode content)
        => (content as JsonObject)?["$type"] is { } t && t.GetValueKind() == JsonValueKind.String
            ? t.GetValue<string>()
            : "<none>";

    // 🚨 BOTH SIDES MUST NAME A TYPE for this to be a retype. A proposal that omits NodeType is
    // not changing it — treating "absent" as "changed" would route ordinary partial updates down
    // the no-recovery branch and hand every one of their validators an untyped snapshot, which is
    // the #3056 silent pass this pipeline step exists to close. Absent reads as unchanged.
    private static bool RetypesTheNode(MeshNode node, MeshNode existing)
        => !string.IsNullOrWhiteSpace(node.NodeType)
           && !string.IsNullOrWhiteSpace(existing.NodeType)
           && !string.Equals(node.NodeType, existing.NodeType, StringComparison.OrdinalIgnoreCase);

    // 2. Run client-side Update validators sequentially (Concat preserves short-circuit:
    //    the chain stops at the first failure). Returns the mapped exception or null.
    private static IObservable<Exception?> RunUpdateValidators(
        IMessageHub hub, MeshNode node, MeshNode existing, AccessContext? ctx)
    {
        var validators = hub.ServiceProvider.GetServices<INodeValidator>()
            .Where(v => v is not IOwnerEnforcedNodeValidator
                        && (v.SupportedOperations.Count == 0
                            || v.SupportedOperations.Contains(NodeOperation.Update)))
            .ToList();
        if (validators.Count == 0)
            return Observable.Return<Exception?>(null);

        var context = new NodeValidationContext
        {
            Operation = NodeOperation.Update,
            Node = node,
            ExistingNode = WithExistingContentTyped(hub, node, existing),
            AccessContext = ctx,
        };

        return validators
            .Select(v => v.Validate(context))
            .Concat()
            .Where(r => !r.IsValid)
            .Take(1)
            // 🚨 Unavailable belongs on the LEFT of this fork, with NotFound and InvalidNodeType.
            // It is a validator saying "I reached NO decision because a read I depend on did not
            // answer" — mapping it to UnauthorizedAccessException would tell the caller they lack a
            // permission they may well hold, which is the same verdict/non-verdict conflation the
            // Catch above exists to prevent.
            .Select(r => (Exception?)(r.Reason is NodeRejectionReason.NodeNotFound
                    or NodeRejectionReason.InvalidNodeType
                    or NodeRejectionReason.Unavailable
                ? new InvalidOperationException(r.ErrorMessage ?? $"Update rejected for: {node.Path}")
                : new UnauthorizedAccessException(r.ErrorMessage ?? "Update rejected by validator")))
            .DefaultIfEmpty(null);
    }
}
