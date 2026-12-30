using System.Linq.Expressions;
using System.Reactive.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using MeshWeaver.Data;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Layout.DataBinding;
using MeshWeaver.Reflection;
using MeshWeaver.ShortGuid;

namespace MeshWeaver.Layout;

/// <summary>
/// Static helpers for creating data-bound UI controls from typed expression-tree templates.
/// Each <c>Bind</c>/<c>BindMany</c>/<c>BindEnumerable</c> overload walks the expression,
/// replaces property accesses with JSON-Pointer bindings, and sets <c>DataContext</c> on the result.
/// </summary>
public static class Template
{

    /// <summary>
    /// Takes expression tree of data template and replaces all property getters by binding instances and sets data context property
    /// </summary>
    [ReplaceBindMethod]
    public static TView Bind<T, TView>(T data,
        Expression<Func<T, TView>>? dataTemplate,
        string? id = null)
        where TView : UiControl => BindObject(data, dataTemplate, id);

    /// <summary>
    /// Takes expression tree of data template and replaces all property getters by binding instances and sets data context property
    /// </summary>
    /// <remarks>
    /// 🚨 Delegates to the stream overload — it does NOT embed the collection in the control.
    ///
    /// <para>
    /// It used to return <c>new ItemTemplateControl(view, data)</c>, carrying the collection
    /// inline. Nothing ever published that collection into the layout area's data store
    /// (<c>LayoutAreaHost</c> only INHERITS a DataContext, it never creates one), so each item's
    /// binding had nothing to resolve against and every item rendered EMPTY — silently, with no
    /// error. It happened to work only where the surrounding area already published the same
    /// collection under its own name; standalone (a markdown <c>--render</c> cell, say) it never
    /// did. Publishing under a generated id makes the overload self-sufficient, so the simple
    /// <c>items.BindMany(x =&gt; …)</c> form works wherever it is written.
    /// </para>
    /// </remarks>
    [ReplaceBindMethod]
    public static UiControl BindMany<T, TView>(
        this IEnumerable<T> data,
        Expression<Func<T, TView>> dataTemplate
    )
        where TView : UiControl
        => Observable.Return(data).BindMany(Guid.NewGuid().AsString()!, dataTemplate);

    /// <summary>
    /// Takes expression tree of data template and replaces all property getters by binding instances and sets data context property
    /// </summary>
    [ReplaceBindMethod]
    public static ItemTemplateControl BindMany<T, TView>(
        this IObservable<IEnumerable<T>> stream,
        string id,
        Expression<Func<T, TView>> dataTemplate
    )
        where TView : UiControl
    {
        var view = dataTemplate.Build("/", out var _);
        if (view == null)
            throw new ArgumentException("Data template was not specified.");

        var lastFed = new LastFedValue();

        return new ItemTemplateControl(view, new JsonPointerReference("")) { DataContext = LayoutAreaReference.GetDataPointer(id) }
            .WithBuildup((host, context, store) => BindFeed(host, context, store, stream, id, val =>
            {
                if (!lastFed.Changes(host, val))
                    return;
                host.Stream.SetData(id, val, host.Stream.StreamId);
            }));

    }

    /// <summary>
    /// Takes expression tree of data template and replaces all property getters by binding instances and sets data context property
    /// </summary>
    [ReplaceBindMethod]
    public static TView Bind<T, TView>(this IObservable<T> stream,
        Expression<Func<T, TView>>? dataTemplate,
        string? id)
        where TView : UiControl
    {
        var lastFed = new LastFedValue();
        id ??= Guid.NewGuid().AsString();
        return (TView)GetTemplateControl(id!, dataTemplate)
            .WithBuildup((host, context, store) => BindFeed(host, context, store, stream, id!, val =>
            {
                if (!lastFed.Changes(host, val))
                    return;
                host.Stream.SetData(id!, val, host.Stream.StreamId);
            }));
    }

    /// <summary>
    /// The value a bound control last wrote, PER HOST — what keeps a feed that repeats itself from
    /// writing the same value again (and from undoing a viewer's edit when the area is re-rendered in
    /// its host, whose data survives the re-render).
    ///
    /// <para>🚨 Per host, because one control instance is rendered by MANY hosts: a control declared
    /// with the layout is built once and rendered for every viewer. The value used to be remembered on
    /// the control alone, so the second viewer of an area — or the same viewer opening it again after a
    /// fault — got the template with NO data whenever the feed answered with the value the first render
    /// had already seen (#10207).</para>
    /// </summary>
    private sealed class LastFedValue
    {
        // Weak on the host: a closed area is not kept alive by the control it once rendered.
        private readonly ConditionalWeakTable<LayoutAreaHost, StrongBox<object?>> byHost = new();

        /// <summary>Records <paramref name="value"/>; false when it is what this host already has.</summary>
        internal bool Changes(LayoutAreaHost host, object? value)
        {
            var last = byHost.GetValue(host, _ => new StrongBox<object?>());
            if (Equals(value, last.Value))
                return false;
            last.Value = value;
            return true;
        }
    }

    /// <summary>
    /// The buildup both stream overloads share: subscribes the fed stream for the lifetime of the
    /// bound control's area, WITH an error arm.
    ///
    /// <para>🚨 It used to be <c>stream.Subscribe(onNext)</c> alone. A fed stream that faulted — a
    /// query stall, a projection throwing on an empty cube, a denied read — reached Rx's default
    /// <c>OnError</c>, which rethrows on the thread that delivered the fault: an unhandled exception
    /// on the pool, the shape that took memex-cloud replicas down in #5650. Now the fault is logged
    /// with the area and data id and the bound control is replaced by the standard localized error
    /// frame (<see cref="LayoutAreaHost.FeedData{T}"/>): in the store being built when the stream
    /// faults during Subscribe, through the stream when it faults later. The area recovers by being
    /// rendered again, which re-subscribes the feed. A read that gave up on an unreachable owner is
    /// opened again by the host itself, and the control comes back with its data (#10504).</para>
    /// </summary>
    private static EntityStoreAndUpdates BindFeed<T>(
        LayoutAreaHost host, RenderingContext context, EntityStore store,
        IObservable<T> stream, string id, Action<T> onNext)
    {
        var subscription = host.SubscribeFeed(stream, context.Area, id, onNext, out var synchronousFault);
        host.RegisterForDisposal(context.Area, subscription);
        return synchronousFault is null
            ? new(store, [], null)
            : host.RenderFeedFault(synchronousFault, context, store, id);
    }

    private static readonly MethodInfo ItemTemplateMethodNonGeneric = ReflectionHelper.GetStaticMethodGeneric(
        () => ItemTemplateNonGeneric<object, UiControl>(null, null!)
    );

    /// <summary>
    /// Takes expression tree of data template and replaces all property getters by binding instances and sets data context property
    /// </summary>
    [ReplaceBindMethod]
    public static UiControl ItemTemplateNonGeneric<T, TView>(
        object? data,
        Expression<Func<T, TView>> dataTemplate
    )
        where TView : UiControl
    {
        var view = dataTemplate.Build("/", out var _);
        if (view == null)
            throw new ArgumentException("Data template was not specified.");

        return new ItemTemplateControl(view, data!);
    }

    private class ReplaceBindMethodAttribute : ReplaceMethodInTemplateAttribute
    {
        public override MethodInfo Replace(MethodInfo method) => ReplaceBindObjects(method);
    }

    private static MethodInfo ReplaceBindObjects(MethodInfo method) =>
    (
        method.GetGenericMethodDefinition() switch
        {
            { } m when m == BindObjectMethod => BindObjectMethod,
            { } m when m == BindManyMethod => ItemTemplateMethodNonGeneric,
            _ => throw new ArgumentException("Method is not supported.")
        }
    ).MakeGenericMethod(method.GetGenericArguments());

    private static readonly MethodInfo BindObjectMethod = ReflectionHelper.GetStaticMethodGeneric(
        () => BindObject<object, UiControl>(null, null, null)
    );

    internal static TView BindObject<T, TView>(
        object? data,
        Expression<Func<T, TView>>? dataTemplate,
        string? id
    )
        where TView : UiControl
    {
        id ??= Guid.NewGuid().AsString()!;
        var view = GetTemplateControl(id, dataTemplate);
        if (data != null)
            view = (TView)view.WithBuildup((_, _, store) => store.UpdateData(id, data));
        return view;
    }

    private static TView GetTemplateControl<T, TView>(string id, Expression<Func<T, TView>>? dataTemplate)
        where TView : UiControl
    {
        var dataContext = LayoutAreaReference.GetDataPointer(id);
        var view = dataTemplate.Build(dataContext, out var _);
        if (view == null)
            throw new ArgumentException("Data template was not specified.");
        return view;
    }


    /// <summary>
    /// Binds an <see cref="IEnumerable{T}"/> to a repeating item template; delegates to <c>BindMany</c>.
    /// </summary>
    /// <typeparam name="T">The item type.</typeparam>
    /// <typeparam name="TView">The UI control produced per item.</typeparam>
    /// <param name="data">The sequence of items to render.</param>
    /// <param name="dataTemplate">Expression template describing the per-item control.</param>
    /// <returns>A <see cref="UiControl"/> that repeats the template for each item.</returns>
    [ReplaceBindMethod]
    public static UiControl Bind<T, TView>(
        this IEnumerable<T> data,
        Expression<Func<T, TView>> dataTemplate
    )
        where TView : UiControl => BindMany(data, dataTemplate);

    /// <summary>
    /// Builds a data-bound <typeparamref name="TView"/> from a raw JSON Pointer string used as the data context root.
    /// </summary>
    /// <typeparam name="T">The data type the template binds to.</typeparam>
    /// <typeparam name="TView">The UI control type produced by the template.</typeparam>
    /// <param name="pointer">The JSON Pointer string that serves as the data context.</param>
    /// <param name="dataTemplate">Expression template to compile and bind.</param>
    /// <returns>The compiled, data-bound UI control.</returns>
    public static TView Bind<T, TView>(
        string pointer,
        Expression<Func<T, TView>> dataTemplate
    )
        where TView : UiControl
    {
        var view = dataTemplate.Build(pointer, out var _);
        if (view == null)
            throw new ArgumentException("Data template was not specified.");
        return view;
    }

    /// <summary>
    /// Builds an <see cref="ItemTemplateControl"/> that repeats <paramref name="dataTemplate"/>
    /// for each item in the collection referenced by <paramref name="pointer"/>.
    /// </summary>
    /// <typeparam name="T">The item type.</typeparam>
    /// <typeparam name="TView">The UI control produced per item.</typeparam>
    /// <param name="pointer">A JSON Pointer reference to the enumerable collection in the data context.</param>
    /// <param name="dataTemplate">Expression template describing the per-item control.</param>
    /// <returns>An <see cref="ItemTemplateControl"/> bound to the pointer collection.</returns>
    public static ItemTemplateControl BindEnumerable<T, TView>(
        JsonPointerReference pointer,
        Expression<Func<T, TView>> dataTemplate
    )
        where TView : UiControl
    {
        var view = dataTemplate.Build("", out var _);
        if (view == null)
            throw new ArgumentException("Data template was not specified.");

        return new ItemTemplateControl(view, pointer);
    }


    private static readonly MethodInfo BindManyMethod = ReflectionHelper.GetStaticMethodGeneric(
        () => BindMany<object, UiControl>(null!, null!)
    );

}
