using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshWeaver.Json;
using MeshWeaver.Data;
using MeshWeaver.Data.Completion;
using MeshWeaver.Data.Serialization;
using MeshWeaver.Layout.Client;
using MeshWeaver.Layout.Completion;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Layout.DataGrid;
using MeshWeaver.Layout.Serialization;
using MeshWeaver.Layout.Views;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Layout;

/// <summary>
/// Equality comparer for JsonElement that compares by content (raw JSON text).
/// This is needed because JsonElement's default equality is reference-based,
/// causing DistinctUntilChanged to fail.
/// </summary>
public class JsonElementContentComparer : IEqualityComparer<JsonElement>
{
    /// <summary>The singleton instance; use this in DistinctUntilChanged calls.</summary>
    public static readonly JsonElementContentComparer Instance = new();

    /// <summary>
    /// Returns <c>true</c> if <paramref name="x"/> and <paramref name="y"/> have identical raw JSON text,
    /// or if both are <c>Undefined</c>.
    /// </summary>
    /// <param name="x">The first element to compare.</param>
    /// <param name="y">The second element to compare.</param>
    public bool Equals(JsonElement x, JsonElement y)
    {
        // Both undefined
        if (x.ValueKind == JsonValueKind.Undefined && y.ValueKind == JsonValueKind.Undefined)
            return true;

        // One undefined
        if (x.ValueKind == JsonValueKind.Undefined || y.ValueKind == JsonValueKind.Undefined)
            return false;

        // Compare by raw JSON text
        return x.GetRawText() == y.GetRawText();
    }

    /// <summary>Returns a hash code based on the element's raw JSON text; returns 0 for Undefined.</summary>
    /// <param name="obj">The element to hash.</param>
    public int GetHashCode(JsonElement obj)
    {
        if (obj.ValueKind == JsonValueKind.Undefined)
            return 0;
        return obj.GetRawText().GetHashCode();
    }
}

/// <summary>
/// Extension methods for configuring and working with the layout system: registering layout areas,
/// layout types, control streams, data streams, and layout clients on a hub.
/// </summary>
public static class LayoutExtensions
{
    /// <summary>
    /// Registers the layout system on <paramref name="config"/> and appends
    /// <paramref name="layoutDefinition"/> as one of the layout-definition configuration lambdas.
    /// Idempotently wires the area stream factory, type registry, serialization converters, and
    /// autocomplete provider on the first call.
    /// </summary>
    /// <param name="config">The hub configuration to extend.</param>
    /// <param name="layoutDefinition">A transform that adds renderers and area definitions to the layout.</param>
    public static MessageHubConfiguration AddLayout(
        this MessageHubConfiguration config,
        Func<LayoutDefinition, LayoutDefinition> layoutDefinition
    )
    {
        var lambdas = config.GetListOfLambdas();
        if (lambdas.Count == 1)
        {
            var typeRegistry = config.TypeRegistry;
            config = config
                .WithInitialization(h => h.ServiceProvider.GetRequiredService<IUiControlService>())
                .WithServices(services =>
                {
                    services.AddScoped<IUiControlService, UiControlService>();
                    services.TryAddEnumerable(ServiceDescriptor.Scoped<IAutocompleteProvider, LayoutAreaAutocompleteProvider>());
                    return services;
                })
                .WithHandler<GetDataRequest>(HandleLayoutAreasRequest, HandleLayoutAreasFilter)
                .AddData(data =>
                {
                    // Register the area: prefix resolver for UnifiedReference (only if not already registered)
                    // This handles paths like "area:areaName" or "area:areaName/areaId" or "area:areaName?queryParams"
                    if (!data.UnifiedReferenceResolvers.ContainsKey("area"))
                    {
                        data = data.WithUnifiedReference("area", CreateAreaPathStream);
                    }
                    // Register the layoutAreas: prefix resolver for UnifiedReference
                    if (!data.UnifiedReferenceResolvers.ContainsKey("layoutAreas"))
                    {
                        data = data.WithUnifiedReference("layoutAreas", (workspace, _) =>
                            CreateLayoutAreasStream(workspace));
                    }

                    return data.Configure(reduction => reduction
                        .AddWorkspaceReferenceStream<EntityStore>((workspace, reference, configuration) =>
                            reference is not LayoutAreaReference layoutArea
                                ? null
                                : new LayoutAreaHost(
                                        workspace,
                                        layoutArea,
                                        workspace.Hub.ServiceProvider
                                            .GetRequiredService<IUiControlService>(),
                                        configuration!)
                                    .GetStream()
                        )
                        .AddWorkspaceReferenceStream<object>((workspace, reference, _) =>
                            reference is not LayoutAreasReference
                                ? null
                                : CreateLayoutAreasStream(workspace))
                    );
                }).AddLayoutTypes()
                .WithSerialization(serialization => serialization.WithOptions(options =>
                    {
                        // Add converters in order of priority
                        // SkinListConverter to handle ImmutableList<Skin> specifically
                        options.Converters.Add(new SkinListConverter(typeRegistry));
                        // Add the dedicated Option converter to ensure $type discriminators are always included
                        options.Converters.Add(new OptionConverter());
                    })
                );
        }

        return config.Set(lambdas.Add(layoutDefinition));
    }


    internal static LayoutDefinition GetLayoutDefinition(this IMessageHub hub)
    {
        var lambdas = hub.Configuration.GetListOfLambdas();
        var result = lambdas.Aggregate(CreateDefaultLayoutConfiguration(hub), (x, y) => y.Invoke(x));
        return result;
    }

    private static LayoutDefinition CreateDefaultLayoutConfiguration(IMessageHub hub)
    {
        return new LayoutDefinition(hub);
    }

    internal static ImmutableList<Func<LayoutDefinition, LayoutDefinition>> GetListOfLambdas(
        this MessageHubConfiguration config
    ) =>
        config.Get<ImmutableList<Func<LayoutDefinition, LayoutDefinition>>>()
        ?? [(Func<LayoutDefinition, LayoutDefinition>)(layout => layout.AddStandardViews())];

    private static LayoutDefinition AddStandardViews(this LayoutDefinition layout)
        => layout
            .AddLayoutAreaCatalog()
            .AddDataReferenceView();
    // Note: $Content area is handled by ContentLayoutArea.UnifiedContent from AddContentCollections()

    /// <summary>
    /// Registers all UI control, skin, and stream-message types from the layout assembly into
    /// <paramref name="configuration"/>'s type registry, along with key layout infrastructure
    /// types (LayoutAreaReference, Option, DataGridCellClick, etc.).
    /// </summary>
    /// <param name="configuration">The hub configuration to extend.</param>
    public static MessageHubConfiguration AddLayoutTypes(
        this MessageHubConfiguration configuration
    ) =>
        configuration
            .WithTypes(
                typeof(UiControl)
                    .Assembly.GetTypes()
                    .Where(t =>
                            (typeof(IUiControl).IsAssignableFrom(t)
                             || typeof(Skin).IsAssignableFrom(t)
                             || typeof(StreamMessage).IsAssignableFrom(t))
                    //&& !t.IsAbstract
                    )
            )
            .WithTypes(
                typeof(LayoutAreaReference),
                typeof(PropertyColumnControl<>),
                typeof(Option), // this is not a control
                typeof(Option<>), // this is not a control
                typeof(ContextProperty), // this is not a control
                typeof(LayoutAreasReference),
                typeof(GetLayoutAreasRequest),
                typeof(LayoutAreasResponse),
                typeof(UserActionAccepted),
                typeof(ClickProgress), // the busy state of a running click, written into the data section
                typeof(ClickCancellation), // its client-written cancel request
                typeof(MeshWeaver.Layout.DataGrid.DataGridSelectionState), // a selection column's selected keys
                typeof(ActionNotice), // a click's outcome line, written into the data section
                typeof(DataGridCellClick),
                typeof(RowContext), // carried on ClickedEvent / BlurEvent, not a StreamMessage itself
                // Non-IUiControl content/config records serialised INSIDE control state (so the reflection
                // sweep above misses them) — they came back untyped on sync hubs and churned the layout:
                typeof(MeshWeaver.Layout.LayoutAreaDefinition),
                typeof(MeshWeaver.Layout.Pivot.PivotConfiguration),
                typeof(MeshWeaver.Layout.Pivot.PivotDimension),
                typeof(MeshWeaver.Layout.Pivot.PivotAggregate),
                typeof(MeshWeaver.Layout.Catalog.GroupingConfig),
                typeof(MeshWeaver.Layout.Catalog.SectionConfig),
                typeof(MeshWeaver.Layout.Catalog.SortConfig),
                typeof(MeshWeaver.Layout.Catalog.GridConfig),
                typeof(MeshWeaver.Layout.Catalog.CatalogGroup),
                typeof(MeshWeaver.Layout.Catalog.SearchResultGroup),
                typeof(MeshWeaver.Layout.Catalog.GroupedSearchResult),
                // The analysis views' row records. They are plain data carried INSIDE the control's
                // state (KpiStripControl.Items, TowerControl.Bands, ComparisonBarsControl.Pairs,
                // WaterfallControl.Steps, HierarchyControl.Nodes are
                // `object` so a caller may bind them instead), so the IUiControl sweep above misses
                // them and the polymorphic writer would emit an auto short-name the receiver adopts
                // as a side effect of the read.
                typeof(KpiItem),
                typeof(TowerBand),
                typeof(ComparisonPair),
                typeof(WaterfallStep),
                typeof(HierarchyNode),
                // UmlClassDiagramControl's Classes / Relations rows (object-typed, so the sweep misses them).
                typeof(UmlClass),
                typeof(UmlAttribute),
                typeof(UmlRelation),
                // A slide show's pre-rendered frames ride inside SlideShowControl.Frames — plain
                // records, so the IUiControl sweep above misses them. Unregistered, the receiving
                // hub would adopt SlideFrame under an auto short-name as a side effect of the read,
                // and a hub that did not would hand the view untyped JsonElements: a deck that
                // renders no slides at all.
                typeof(SlideFrame),
                // The $Data area's bound projection (DataPathViews): written into /data and read by
                // pointer, so the IUiControl sweep above misses it.
                typeof(MeshWeaver.Layout.Views.DataPathViews.DataViewModel),
                // Icon lives in MeshWeaver.Domain, so the IUiControl/Skin reflection sweep above
                // cannot see it — yet it rides inside control state on almost every control
                // (IconStart/IconEnd, NavItem, MenuItem, ProgressMessage). Unregistered, it
                // serialises with an auto short-name and the receiving hub adopts the type as a
                // SIDE EFFECT of the read (ObjectPolymorphicConverter.GetTypeName -> unguarded
                // GetOrAddType). Measured: 37 fallbacks in one bulk plugin run.
                typeof(MeshWeaver.Domain.Icon)
            )
            // A chart's series ride inside ChartControl.Series (object-typed) and bound /data entries, so
            // the IUiControl sweep misses them. Unregistered, each hub that serialised one auto-registered
            // it on first write (the "Unregistered type ...LineSeries" warning class) — and an in-mesh hub
            // did so under a different name than the portal. The platform registers them, once.
            .WithTypes(typeof(MeshWeaver.Layout.Chart.ChartSeries)
                .Assembly.GetTypes()
                .Where(t => typeof(MeshWeaver.Layout.Chart.ChartSeries).IsAssignableFrom(t)))
            .WithHandler<GetLayoutAreasRequest>(HandleGetLayoutAreasRequest);

    /// <summary>
    /// Returns an observable that emits the UiControl rendered at <paramref name="area"/>,
    /// deserialized from the JSON element stream. Re-emits on every layout snapshot or
    /// targeted update for that area.
    /// </summary>
    /// <param name="synchronizationItems">The JSON element synchronisation stream to read from.</param>
    /// <param name="area">The area key (e.g. <c>"Overview"</c>) to observe.</param>
    public static IObservable<UiControl?> GetControlStream(
        this ISynchronizationStream<JsonElement> synchronizationItems,
        string area
    ) =>
        synchronizationItems.GetStream<UiControl>(JsonPointer
            .Parse(LayoutAreaReference.GetControlPointer(area)));

    /// <summary>
    /// Strongly-typed control-stream variant: deserializes the control at <paramref name="area"/>'s
    /// pointer directly to <typeparamref name="T"/> — the way a renderer reads a sidecar control slot
    /// such as <c>$Menu:{context}</c> (a <c>MenuControl</c>) or <c>$Dialog</c> (a <c>DialogControl</c>),
    /// instead of the polymorphic <see cref="UiControl"/> base. Yields <c>null</c> while the slot is
    /// absent. Re-emits on every (re-)snapshot, like <see cref="GetControlStream(MeshWeaver.Data.ISynchronizationStream{System.Text.Json.JsonElement},string)"/>.
    /// </summary>
    public static IObservable<T?> GetControlStream<T>(
        this ISynchronizationStream<JsonElement> synchronizationItems,
        string area
    ) where T : class =>
        synchronizationItems.GetStream<T>(JsonPointer
            .Parse(LayoutAreaReference.GetControlPointer(area)));

    /// <summary>
    /// Returns an observable that evaluates <paramref name="referencePointer"/> against every
    /// incoming JSON element snapshot and deserializes the result as <typeparamref name="T"/>.
    /// Re-emits on Full snapshots and on targeted updates that touch the pointer's collection/id.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the pointed-at JSON value to.</typeparam>
    /// <param name="stream">The JSON element synchronisation stream to read from.</param>
    /// <param name="referencePointer">The RFC 6901 JSON pointer addressing the value within the stream's JSON.</param>
    public static IObservable<T> GetStream<T>(
        this ISynchronizationStream<JsonElement> stream,
        JsonPointer referencePointer
    )
    {
        // A stream whose hub is gone can neither parse this pointer's id (no serializer options)
        // nor ever emit a VALUE again — but it can still say HOW it ended, and that terminal
        // notification belongs to the subscriber, so it is forwarded rather than replaced.
        if (stream.TryGetHub() is not { } hub)
            return TerminalOf<T>(stream);

        var collection = referencePointer.GetSegment(0).Decode();
        // RFC 6901 unescape in ONE pass (JsonPointerSegment.Decode) — two Replace calls decode
        // "~01" to "/" instead of "~1".
        var unescapedIdString = referencePointer.SegmentCount == 1 ? null : referencePointer.GetSegment(1).Decode();
        // Deserialize the id as string directly to ensure consistent comparison
        var id =
            unescapedIdString == null ? null :
                unescapedIdString == string.Empty ? string.Empty
                : JsonSerializer.Deserialize<string>(unescapedIdString, hub.JsonSerializerOptions);

        // 🚨 `first` is PER SUBSCRIPTION. Declared outside the returned observable it was shared by
        // every subscriber of one GetStream call: the first subscriber consumed it, and a LATER
        // subscriber of the same observable (a test or view that waits on it twice) got only
        // Fulls and matching updates — a replayed Patch frame with no update for this pointer was
        // dropped, so the second wait on a settled page saw "nothing at all" until the timeout
        // (TypedPageIndexRailTest, 2 PRs in 4 days).
        return Observable.Defer(() =>
        {
            var first = true;
            return stream
                .Synchronize() // Ensure thread-safety for the 'first' closure variable
                .Where(i =>
                    first
                    // 🚨 A Full is a COMPLETE snapshot, never a delta — it carries no
                    // per-area Updates (the client materialises a Full as a ChangeItem
                    // with empty Updates, see SynchronizationStream.UpdateStream). Always
                    // re-evaluate the pointer against a Full so content that arrives in a
                    // (re-)snapshot reaches this stream regardless of whether this
                    // subscription already consumed its first frame. Without this, a
                    // control-stream subscription that caught an early frame where its
                    // area was not yet present would consume `first` on that empty frame
                    // and then never see the area delivered by a later Full (the area's
                    // content rides the snapshot, not an Update) — the layout render path
                    // delivers initial/observable-generator content as Fulls.
                    || i.ChangeType == ChangeType.Full
                    || i.Updates.Any(
                        p => p.Collection == collection && (p.Id == null || id == null || MatchesId(p.Id, id)))
                    )
                .Select(i =>
                    {
                        first = false;
                        var evaluated = referencePointer
                            .Evaluate(i.Value);
                        if (evaluated is null) return default!;
                        // Re-read the hub per emission rather than capturing the one resolved above:
                        // capturing would pin the hub's whole resolved graph for the lifetime of every
                        // subscription, which is the retention #3321 exists to release. A replayed
                        // frame can reach a late subscriber after teardown, and `default!` is this
                        // lambda's existing absent answer (the line above and the catch below both
                        // use it), so the pipeline keeps flowing instead of NRE'ing in the circuit.
                        if (stream.TryGetHub() is not { } liveHub) return default!;
                        try
                        {
                            return evaluated.Value.Deserialize<T>(liveHub.JsonSerializerOptions)!;
                        }
                        catch (Exception ex) when (ex is NotSupportedException || ex is JsonException)
                        {
                            // Most common cause: the incoming JSON carries a polymorphic $type
                            // discriminator the local hub's TypeRegistry doesn't know about. Surface
                            // the failure via the hub logger and yield default(T) so the observable
                            // pipeline keeps flowing instead of crashing the circuit on decode.
                            var logger = liveHub.ServiceProvider.GetService<ILoggerFactory>()
                                ?.CreateLogger("LayoutExtensions.GetStream");
                            var rawPreview = evaluated.Value.ValueKind == JsonValueKind.Undefined
                                ? "<undefined>"
                                : evaluated.Value.GetRawText().Length > 200
                                    ? evaluated.Value.GetRawText()[..200] + "…"
                                    : evaluated.Value.GetRawText();
                            logger?.LogError(ex,
                                "Failed to deserialize layout-stream entry as {Type} at pointer {Pointer}. " +
                                "ValueKind={ValueKind}, Length={Length}, Preview: {Raw}",
                                typeof(T).Name, referencePointer,
                                evaluated.Value.ValueKind,
                                evaluated.Value.ValueKind == JsonValueKind.Undefined ? 0 : evaluated.Value.GetRawText().Length,
                                rawPreview);
                            return default!;
                        }
                    }
                );
        });
    }

    /// <summary>
    /// The answer <see cref="GetStream{T}"/> gives for a stream whose hub is gone: no values, and
    /// the stream's OWN terminal notification.
    ///
    /// <para>🚨 A dead stream is dead in one of two ways, and they end differently. A DISPOSED
    /// stream's store is <i>completed</i>, so a late subscriber gets its replayed last frame and
    /// then a completion. A FAULTED stream's store holds a terminal <c>OnError</c>, and under the
    /// Rx grammar a <c>ReplaySubject</c> re-delivers that error to every later subscriber — the
    /// fault IS the answer. Until Systemorph/MeshWeaver.Plugins#1715 both were answered with
    /// <c>Observable.Empty</c>, on the reasoning that "a completed store would produce exactly
    /// that" — true for the first shape and a swallow for the second: an owner's routing NotFound
    /// that landed BEFORE the view's <c>BindData</c> subscribed reached the view as a clean empty
    /// completion, so <c>NamedAreaView</c> never entered its error branch and rendered nothing at
    /// all in the place of its node-gone card. The same-process second miss on a path is answered
    /// in a few milliseconds, which is exactly the window a render's first frame takes.</para>
    ///
    /// <para>🚨 <b>The faulted shape is answered from the RECORD, not from the store</b> —
    /// MeshWeaver#4180. A stream publishes its terminal as
    /// <see cref="SynchronizationStreamLiveness.TerminalFault"/> in the same write that makes it
    /// read as dead, and only then pushes it through its <c>ReplaySubject</c>. That order is what
    /// lets a subscriber RECEIVING the fault recover — it finds the stream already refused and
    /// opens a fresh one — but it means "reads as dead" briefly precedes "the store has
    /// terminated", and a probe landing in that instant would see an open store and answer
    /// <i>completed</i>: Plugins#1715's swallow, one interleaving over. (MeshWeaver#4151 tried to
    /// close it by erroring the store first; that bought this probe its exactness at the price of
    /// serving the corpse to everyone who reacted to the fault — five reddened pull requests,
    /// #4180/#4244.) Reading the record has no window in either direction, and hands back the same
    /// exception instance the store replays.</para>
    ///
    /// <para>The other two shapes still come from the probe, which is exact for them: the replay of
    /// a terminated store is SYNCHRONOUS, inside <c>Subscribe</c>, so whether the store has
    /// completed is known by the time the probe subscription returns. A store that is still open
    /// under a hub that has merely begun winding down (the third way
    /// <see cref="SynchronizationStreamLiveness.IsUsable"/> says no) keeps today's answer — an
    /// immediate completion — because nothing this method can wait for will ever arrive on it: its
    /// hub is gone, and its store is completed only by a <c>Dispose()</c> nobody may ever call.
    /// The value replay is dropped on purpose: a frame off a frozen store is
    /// not live data, which is what <c>TornDownStreamCallSitesTest</c> pinned when this guard was
    /// introduced (#3321).</para>
    /// </summary>
    private static IObservable<T> TerminalOf<T>(ISynchronizationStream<JsonElement> stream)
        => Observable.Create<T>(observer =>
        {
            // The fault the stream RECORDED — available from the instant it reads as dead, which is
            // strictly before its store terminates. See the remarks above.
            if (stream.TerminalFault() is { } recorded)
            {
                observer.OnError(recorded);
                return System.Reactive.Disposables.Disposable.Empty;
            }

            var terminated = false;
            var probe = stream.Subscribe(
                _ => { },
                error =>
                {
                    terminated = true;
                    observer.OnError(error);
                },
                () =>
                {
                    terminated = true;
                    observer.OnCompleted();
                });
            probe.Dispose();
            if (!terminated)
                observer.OnCompleted();
            return System.Reactive.Disposables.Disposable.Empty;
        });

    private static bool MatchesId(object? updateId, string? targetId)
    {
        if (updateId == null || targetId == null)
            return true;

        // Handle JsonElement comparison
        if (updateId is JsonElement je)
        {
            return je.ValueKind == JsonValueKind.String
                ? je.GetString() == targetId
                : je.ToString() == targetId;
        }

        return updateId.ToString() == targetId;
    }

    /// <summary>
    /// Returns an observable that emits the object rendered at <paramref name="area"/> from
    /// an EntityStore stream, filtering out null emissions.
    /// </summary>
    /// <param name="synchronizationItems">The EntityStore synchronisation stream to read from.</param>
    /// <param name="area">The area key to look up in the Areas collection.</param>
    public static IObservable<object?> GetControlStream(
        this ISynchronizationStream<EntityStore>? synchronizationItems,
        string area
    ) =>
        synchronizationItems!.Select(i =>
            i.Value?
                .Collections
                .GetValueOrDefault(LayoutAreaReference.Areas)
                ?.Instances
                .GetValueOrDefault(area)
        ).Where(x => x is not null);

    /// <summary>
    /// Gets the first available control from the areas collection.
    /// Used when no specific area is requested (default area case).
    /// </summary>
    public static IObservable<UiControl?> GetFirstControlStream(
        this ISynchronizationStream<EntityStore>? synchronizationItems
    ) =>
        synchronizationItems!.Select(i =>
            i.Value?
                .Collections
                .GetValueOrDefault(LayoutAreaReference.Areas)
                ?.Instances
                .Values
                .OfType<UiControl>()
                .FirstOrDefault()
        ).Where(x => x is not null);

    /// <summary>
    /// Gets the first available control from the areas collection (JsonElement stream).
    /// Used when no specific area is requested (default area case).
    /// </summary>
    public static IObservable<UiControl?> GetFirstControlStream(
        this ISynchronizationStream<JsonElement> synchronizationItems
    ) =>
        synchronizationItems
            .Select(i =>
            {
                // Navigate to /areas and get the first property value
                if (i.Value.ValueKind != JsonValueKind.Object)
                    return null;
                if (!i.Value.TryGetProperty(LayoutAreaReference.Areas, out var areas))
                    return null;
                if (areas.ValueKind != JsonValueKind.Object)
                    return null;

                // Get the first property (first area)
                using var enumerator = areas.EnumerateObject();
                if (!enumerator.MoveNext())
                    return null;

                // `null` is this lambda's absent answer on all four branches above and the .Where
                // below drops it — so a stream torn down under a late subscriber yields no
                // control, which is the truth, instead of an NRE on a non-nullable Hub.
                if (synchronizationItems.TryGetHub() is not { } hub)
                    return null;

                return enumerator.Current.Value.Deserialize<UiControl>(hub.JsonSerializerOptions);
            })
            .Where(x => x is not null);

    /// <summary>
    /// Opens a remote layout-area stream at <paramref name="address"/> for <paramref name="area"/>
    /// and returns an observable of the controls rendered there.
    /// </summary>
    /// <param name="hub">The local hub used to open the remote stream. It becomes the subscriber, so it
    /// must not be the mesh hub, which is only the router: a caller holding an injected hub passes
    /// <c>hub.StreamSubscribingHub()</c> (this assembly cannot reach that seam itself).</param>
    /// <param name="address">The remote hub address that owns the layout area.</param>
    /// <param name="area">The area name to subscribe to.</param>
    /// <param name="id">Optional area id qualifier.</param>
    public static IObservable<object?> GetControlStream(
        this IMessageHub hub,
        Address address,
        string area,
        string? id = null
    ) => hub.GetWorkspace()
        .GetRemoteStream(address, new LayoutAreaReference(area) { Id = id })
        .GetControlStream(area)
;

    /// <summary>
    /// Returns an observable of the data value at <paramref name="reference"/> in the EntityStore
    /// stream, deserialized as <c>object</c>. Filters out null and undefined JSON values.
    /// </summary>
    /// <param name="stream">The EntityStore synchronisation stream to read from.</param>
    /// <param name="reference">The JSON pointer reference addressing the data item.</param>
    public static IObservable<object?> GetDataStream(
        this ISynchronizationStream<EntityStore> stream,
        JsonPointerReference reference
    ) =>
        stream
            .Reduce(reference)!
            .Where(x => x.Value.ValueKind != JsonValueKind.Null && x.Value.ValueKind != JsonValueKind.Undefined)
            // 🚨 A REDUCED stream is its parent's SIBLING, not its child — so this pipeline can
            // still emit while `stream` itself is already dead (the #1455 shape). Without a hub
            // there is nothing to deserialize with; `null` is the declared element type's absent
            // value, so the binding sees "no value" rather than the circuit taking an NRE.
            .Select(x => stream.TryGetHub() is { } hub ? x.Value.Deserialize<object?>(hub.JsonSerializerOptions) : null);

    /// <summary>
    /// Returns an observable of the data value stored under <paramref name="id"/> in the Data
    /// collection of the EntityStore stream. Filters null emissions.
    /// </summary>
    /// <param name="stream">The EntityStore synchronisation stream to read from.</param>
    /// <param name="id">The key in the Data collection to observe.</param>
    public static IObservable<object?> GetDataStream(
        this ISynchronizationStream<EntityStore> stream,
        string id
    ) => stream.Reduce(new EntityReference(LayoutAreaReference.Data, id))!
        .Where(x => x.Value != null)
        .Select(x => x.Value!);

    /// <summary>
    /// Returns a strongly-typed observable of the data value stored under <paramref name="id"/>
    /// in the Data collection, applying DistinctUntilChanged (with JSON-content comparison
    /// for JsonElement).
    /// </summary>
    /// <remarks>
    /// 🚨 An id that was <b>never written</b> emits <b>nothing at all</b> — a never-set
    /// <c>bool</c> id yields no emission, NOT <c>false</c> — and the stream never completes. So
    /// <c>GetDataStream&lt;T&gt;(id).Take(1)</c> is NOT a once-guard: on an unset id it does not
    /// prevent a duplicate run, it prevents the <b>first</b> one, silently, and a view bound
    /// straight to it stalls on "awaiting first data" forever. Default-then-react
    /// (<c>.StartWith(default)</c>) or seed the id before subscribing. Pinned by
    /// <c>GetDataStreamUnsetIdTest</c> (test/MeshWeaver.Layout.Test).
    /// </remarks>
    /// <typeparam name="T">The type to convert each data value to.</typeparam>
    /// <param name="stream">The EntityStore synchronisation stream to read from.</param>
    /// <param name="id">The key in the Data collection to observe.</param>
    public static IObservable<T> GetDataStream<T>(
        this ISynchronizationStream<EntityStore> stream,
        string id
    ) => stream.Reduce(new EntityReference(LayoutAreaReference.Data, id))!
        .Where(x => x.Value != null)
        // The reduced stream outlives its parent (see the JsonPointerReference overload above),
        // so guard the hub read per emission. `default` is what an unconvertible value already
        // yields here; the DistinctUntilChanged below is unaffected for a live stream.
        .Select(x => stream.TryGetHub() is { } hub ? ConvertDataValue<T>(x.Value!, hub.JsonSerializerOptions) : default!)
        .DistinctUntilChangedWithJsonSupport()
    ;

    /// <summary>
    /// DistinctUntilChanged that properly handles JsonElement by comparing content.
    /// </summary>
    private static IObservable<T> DistinctUntilChangedWithJsonSupport<T>(this IObservable<T> source)
    {
        // For JsonElement, use content-based comparison
        if (typeof(T) == typeof(JsonElement))
        {
            return source.DistinctUntilChanged((IEqualityComparer<T>)(object)JsonElementContentComparer.Instance);
        }
        return source.DistinctUntilChanged();
    }

    private static T ConvertDataValue<T>(object value, JsonSerializerOptions options)
    {
        // Direct cast if already the right type
        if (value is T t)
            return t;

        // Handle JsonNode to JsonElement conversion
        if (typeof(T) == typeof(JsonElement) && value is JsonNode node)
            return (T)(object)JsonSerializer.SerializeToElement(node, options);

        // Handle JsonElement to other types via deserialization
        if (value is JsonElement je)
            return je.Deserialize<T>(options)!;

        // Handle arbitrary object to JsonElement conversion (e.g., Todo -> JsonElement)
        if (typeof(T) == typeof(JsonElement))
            return (T)(object)JsonSerializer.SerializeToElement(value, options);

        // Fallback: try direct cast (may throw if incompatible)
        return (T)value;
    }


    /// <summary>
    /// Writes <paramref name="value"/> into the Data collection under <paramref name="id"/>
    /// through the stream's serialised action block.
    /// </summary>
    /// <param name="stream">The EntityStore synchronisation stream to write to.</param>
    /// <param name="id">The Data collection key; must not be null.</param>
    /// <param name="value">The value to store; null clears the item.</param>
    /// <param name="changedBy">Identifies the writer for change-tracking; pass null to use an empty string.</param>
    public static void SetData(
        this ISynchronizationStream<EntityStore> stream,
        string id,
        object? value,
        string? changedBy
    )
    {
        if (id is null)
            throw new ArgumentNullException(nameof(id));
        stream.Update(s =>
            stream.ApplyChanges(
                (s ?? new EntityStore()).MergeWithUpdates(
                    (s ?? new EntityStore()).Update(LayoutAreaReference.Data,
                        c => c.SetItem(id, value!)
                    ),
                    changedBy ?? string.Empty
                )
            ),
            ex => stream.FailRendering(ex));
    }

    private static void FailRendering(this ISynchronizationStream stream, Exception exception)
    {
        // Best effort BY CONSTRUCTION — see the identical note in LayoutClientExtensions. This is
        // the exception callback of a stream Update; when the stream is dead, the hub that died is
        // the one holding the log sink, and this static extension has no other. The refusal is
        // still reported to the producer by SynchronizationStream.SignalDisposedToProducer, which
        // is what invoked this in the first place.
        stream.TryGetHub()?.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger(typeof(LayoutExtensions)).LogWarning(exception, "Rendering failed");
    }

    /// <summary>
    /// Returns the control at <paramref name="area"/> from the EntityStore, cast to
    /// <typeparamref name="TControl"/>. Returns <c>null</c> if the area is not present.
    /// </summary>
    /// <typeparam name="TControl">The expected UiControl subtype.</typeparam>
    /// <param name="store">The EntityStore snapshot to read from.</param>
    /// <param name="area">The area key to look up.</param>
    public static TControl GetLayoutArea<TControl>(this EntityStore store, string area)
        where TControl : UiControl =>
        store.Collections.TryGetValue(LayoutAreaReference.Areas, out var instances) &&
           instances.Instances.TryGetValue(area, out var ret)
            ? (TControl)ret
            : null!;
    /// <summary>
    /// Returns an observable of the data value at <paramref name="reference"/> in the JSON element
    /// stream, deserialized as <c>object</c>. Filters null and undefined JSON values.
    /// </summary>
    /// <param name="stream">The JSON element synchronisation stream to read from.</param>
    /// <param name="reference">The JSON pointer reference addressing the data item.</param>
    public static IObservable<object> GetDataStream(
        this ISynchronizationStream<JsonElement> stream,
        JsonPointerReference reference
    ) =>
        stream
            .Reduce(reference)!
            .Where(x => x.Value.ValueKind != JsonValueKind.Null && x.Value.ValueKind != JsonValueKind.Undefined)
            // The element type is non-nullable, so a hub-less stream cannot answer with `null`
            // here — it answers by not emitting. The added .Where is inert for a live stream: the
            // .Where above already excludes Null/Undefined, the only kinds Deserialize<object>
            // maps to null.
            .Select(x => stream.TryGetHub() is { } hub ? x.Value.Deserialize<object>(hub.JsonSerializerOptions) : null)
            .Where(x => x is not null)
            .Select(x => x!);

    /// <summary>
    /// Returns a strongly-typed observable of the value at <paramref name="reference"/> in the
    /// JSON element stream. Emits <c>default</c> for undefined positions.
    /// </summary>
    /// <typeparam name="T">The type to deserialize the value to.</typeparam>
    /// <param name="stream">The JSON element synchronisation stream to read from.</param>
    /// <param name="reference">The JSON pointer reference addressing the value.</param>
    public static IObservable<T> GetDataStream<T>(
        this ISynchronizationStream<JsonElement> stream,
        JsonPointerReference reference
    ) =>
        stream
            .Reduce(reference)!
            .Select(x =>
                // This overload documents `default` as its answer for an undefined position, so a
                // torn-down stream — which likewise has no value to give — reuses it.
                x.Value.ValueKind == JsonValueKind.Undefined || stream.TryGetHub() is not { } hub
                    ? default!
                    : x.Value.Deserialize<T>(hub.JsonSerializerOptions)!
            );

    /// <summary>
    /// Registers the layout client on <paramref name="config"/>, including layout types, the
    /// ILayoutClient singleton, view configuration, and the Option serialization converter.
    /// </summary>
    /// <param name="config">The hub configuration to extend.</param>
    /// <param name="configuration">Optional transform applied to the layout client configuration.</param>
    public static MessageHubConfiguration AddLayoutClient(
        this MessageHubConfiguration config,
        Func<LayoutClientConfiguration, LayoutClientConfiguration>? configuration = null
    )
    {
        return config
            .AddData()
            .AddLayoutTypes()
            .WithServices(services => services
                .AddSingleton<ILayoutClient, LayoutClient>()
                // Lives beside ILayoutClient so it is reachable from exactly the meshes that render
                // a portal, and absent from headless hosts that have none to configure.
                .AddPortalConfigurationRegistry())
            .AddViews(configuration ?? (x => x))
            .WithSerialization(serialization =>
                serialization.WithOptions(options =>
                {
                    // Add the dedicated Option converter to ensure $type discriminators work on client side
                    options.Converters.Add(new OptionConverter());
                })
            );
    }

    /// <summary>
    /// Appends <paramref name="configuration"/> as an additional view-configuration transform on
    /// <paramref name="config"/>. Transforms are applied in registration order when the layout
    /// client is initialized.
    /// </summary>
    /// <param name="config">The hub configuration to extend.</param>
    /// <param name="configuration">The view-configuration transform to append; null is treated as identity.</param>
    public static MessageHubConfiguration AddViews(
        this MessageHubConfiguration config,
        Func<LayoutClientConfiguration, LayoutClientConfiguration>? configuration) =>
        config.Set(config.GetConfigurationFunctions().Add(configuration ??
                                                          (x => x)));

    internal static ImmutableList<
        Func<LayoutClientConfiguration, LayoutClientConfiguration>
    > GetConfigurationFunctions(this MessageHubConfiguration config) =>
        config.Get<ImmutableList<Func<LayoutClientConfiguration, LayoutClientConfiguration>>>()
        ?? ImmutableList<Func<LayoutClientConfiguration, LayoutClientConfiguration>>.Empty;

    /// <summary>
    /// Returns a copy of <paramref name="obj"/> with the value at <paramref name="pointer"/>
    /// replaced (or added if absent) with <paramref name="value"/> via a JSON Patch operation.
    /// </summary>
    /// <param name="obj">The JSON element to modify.</param>
    /// <param name="pointer">An RFC 6901 JSON pointer string identifying the target location.</param>
    /// <param name="value">The JSON node to set at the pointer location.</param>
    public static JsonElement SetPointer(this JsonElement obj, string pointer, JsonNode value)
    {
        var jsonPath = JsonPointer.Parse(pointer);
        var existingValue = jsonPath.Evaluate(obj);
        var op =
            existingValue is not null
                ? PatchOperation.Replace(JsonPointer.Parse(pointer), value)
                : PatchOperation.Add(JsonPointer.Parse(pointer), value);

        var patchDocument = new JsonPatch(op);
        return patchDocument.Apply(obj);
    }



    private static IMessageDelivery HandleGetLayoutAreasRequest(IMessageHub hub, IMessageDelivery<GetLayoutAreasRequest> request)
    {
        var uiControlService = hub.ServiceProvider.GetRequiredService<IUiControlService>();
        // Answered once the area descriptions are in memory — their documentation files are read on
        // the I/O pool, never on this handler's turn (Doc/Architecture/XmlDocumentationReader).
        // The answer outlives the turn, so it is answered ONCE and NACKed ShuttingDown when the
        // hub is disposed while the read is still queued — never left to the caller's timeout (#8979).
        return hub.AnswerOnce(request, uiControlService.LayoutDefinition.ObserveVisibleAreaDefinitions(),
            list => new LayoutAreasResponse(list), nameof(GetLayoutAreasRequest));
    }

    internal static bool IsVisible(this LayoutAreaDefinition l)
        => !l.Area.StartsWith("$") && l.IsInvisible != true;

    /// <summary>
    /// Creates a stream for area: unified reference paths.
    /// Path format: areaName[/areaId...] or areaName?queryParams
    /// </summary>
    private static ISynchronizationStream<object>? CreateAreaPathStream(
        IWorkspace workspace,
        string? remainingPath)
    {
        if (string.IsNullOrEmpty(remainingPath))
            return null;

        string areaName;
        string? areaId = null;

        // Check for ? separator (query params as area id)
        var queryIndex = remainingPath.IndexOf('?');
        if (queryIndex > 0)
        {
            areaName = remainingPath[..queryIndex];
            areaId = remainingPath[(queryIndex + 1)..];
        }
        else
        {
            // Check for / separator - areaId is everything after the first /
            var slashIndex = remainingPath.IndexOf('/');
            if (slashIndex > 0)
            {
                areaName = remainingPath[..slashIndex];
                areaId = remainingPath[(slashIndex + 1)..];
            }
            else
            {
                areaName = remainingPath;
            }
        }

        var layoutAreaRef = new LayoutAreaReference(areaName) { Id = areaId };
        // LayoutAreaReference returns ISynchronizationStream<EntityStore>, cast to object
        return (ISynchronizationStream<object>?)workspace.GetStream(layoutAreaRef, null);
    }

    /// <summary>
    /// Creates a stream that returns the list of available layout areas.
    /// Used by the layoutAreas: unified reference prefix.
    /// </summary>
    private static ISynchronizationStream<object>? CreateLayoutAreasStream(IWorkspace workspace)
    {
        var uiControlService = workspace.Hub.ServiceProvider.GetService<IUiControlService>();
        if (uiControlService == null)
            return null;

        var reference = new LayoutAreasReference();
        var streamIdentity = new StreamIdentity(workspace.Hub.Address, "layoutAreas");
        var stream = new SynchronizationStream<object>(
            streamIdentity,
            workspace.Hub,
            reference,
            workspace.ReduceManager.ReduceTo<object>(),
            c => c
        );

        // Cold: the area list is built on Subscribe. The descriptions' documentation files are read
        // through the mesh's I/O pool first (ObserveVisibleAreaDefinitions) — synchronous once they
        // are in memory, never a file read on the subscriber's turn.
        var observable = uiControlService.LayoutDefinition.ObserveVisibleAreaDefinitions()
            .Select(list => (object)list);

        stream.RegisterForDisposal(
            observable
                .Select(value => new ChangeItem<object>(value, stream.StreamId, workspace.Hub.Version))
                .Where(x => x.Value != null)
                .DistinctUntilChanged()
                .Synchronize()
                .Subscribe(stream)
        );

        return stream;
    }

    /// <summary>
    /// Filter that restricts <see cref="HandleLayoutAreasRequest"/> to GetDataRequests whose
    /// reference is a UnifiedReference with the "layoutAreas" prefix. Any other request is left
    /// for the next handler in the rule chain — so the handler itself never has to pass through.
    /// </summary>
    private static bool HandleLayoutAreasFilter(IMessageHub hub, IMessageDelivery delivery)
        => delivery is IMessageDelivery<GetDataRequest> { Message.Reference: UnifiedReference uRef }
           && uRef.Path.StartsWith("layoutAreas", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Handles GetDataRequest for layoutAreas: prefix directly, bypassing the
    /// Observable/SynchronizationStream/FirstAsync chain that can race.
    /// AreaDefinitions are immutable and fully known at config time; the response is posted once
    /// their XML-doc descriptions are in memory, which the mesh's I/O pool reads off this turn.
    /// </summary>
    private static IMessageDelivery HandleLayoutAreasRequest(
        IMessageHub hub,
        IMessageDelivery<GetDataRequest> request)
    {
        var uiControlService = hub.ServiceProvider.GetService<IUiControlService>();
        if (uiControlService == null)
        {
            hub.Post(new GetDataResponse(null, 0) { Error = "Layout not configured" },
                o => o.ResponseFor(request));
            return request.Processed();
        }

        // Answered ONCE, and NACKed ShuttingDown when the hub is disposed mid-read (#8979).
        return hub.AnswerOnce(request, uiControlService.LayoutDefinition.ObserveVisibleAreaDefinitions(),
            list => new GetDataResponse(list, hub.Version), $"GetDataRequest({request.Message.Reference})");
    }
}
