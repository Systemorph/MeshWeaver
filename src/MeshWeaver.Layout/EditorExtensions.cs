using System.Collections;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reactive;
using System.Reactive.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using MeshWeaver.Json;
using MeshWeaver.Data;
using MeshWeaver.Domain;
using MeshWeaver.Layout.Composition;
using MeshWeaver.Layout.DataBinding;
using MeshWeaver.Messaging;
using MeshWeaver.Reflection;
using MeshWeaver.ShortGuid;
using MeshWeaver.Utils;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using MeshWeaver.Messaging.Serialization;

namespace MeshWeaver.Layout;

/// <summary>
/// Extension methods for building form editors and toolbars from typed instances or observables,
/// with overloads for <see cref="LayoutAreaHost"/>, <see cref="IMessageHub"/>, and <see cref="IServiceProvider"/>.
/// </summary>
public static class EditorExtensions
{
    #region editor overloads
    /// <summary>
    /// Renders an auto-generated editor for <paramref name="instance"/> and a companion control
    /// built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="instance">The object to edit.</param>
    /// <param name="result">Factory that produces a companion control from the current instance value.</param>
    /// <returns>A stacked control containing the editor and the companion.</returns>
    public static UiControl Edit<T>(this LayoutAreaHost host, T instance,
        Func<T, UiControl> result)
        => EditWithCompanion(host.Hub.ServiceProvider, Observable.Return(instance), (i, _, _) => result(i), host.ViewerLocale());
    /// <summary>
    /// Renders an auto-generated editor for <paramref name="type"/> bound to the data context keyed by <paramref name="id"/>.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="type">The CLR type whose properties are reflected into form fields.</param>
    /// <param name="id">Data context key used to read and write field values.</param>
    /// <returns>An <see cref="EditorControl"/> bound to the data at <paramref name="id"/>.</returns>
    public static UiControl Edit(this LayoutAreaHost host, Type type, string id)
        => EditType(host.Hub.ServiceProvider, type, id, host.ViewerLocale());
    /// <summary>
    /// Renders an auto-generated editor for <paramref name="instance"/> bound to the data context keyed by <paramref name="id"/>.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="instance">The initial value placed in the data context.</param>
    /// <param name="id">Data context key used to read and write field values.</param>
    /// <returns>An <see cref="EditorControl"/> bound to the data at <paramref name="id"/>.</returns>
    public static UiControl Edit<T>(this LayoutAreaHost host, T instance, string id)
        => EditObservable(host.Hub.ServiceProvider, Observable.Return(instance), id, host.ViewerLocale());
    /// <summary>
    /// Renders an auto-generated editor for <paramref name="instance"/> and an observable companion
    /// control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="instance">The object to edit.</param>
    /// <param name="result">Factory that returns an observable companion control from the current instance value.</param>
    /// <returns>A stacked control containing the editor and the companion.</returns>
    public static UiControl Edit<T>(this LayoutAreaHost host, T instance,
        Func<T, IObservable<UiControl>> result)
        => EditWithCompanion(host.Hub.ServiceProvider, Observable.Return(instance), (i, _, _) => result(i), host.ViewerLocale());
    /// <summary>
    /// Renders an auto-generated editor for <paramref name="instance"/> using reflected properties.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="instance">The object to edit.</param>
    /// <returns>An <see cref="EditorControl"/> with one field per public property of <typeparamref name="T"/>.</returns>
    public static UiControl Edit<T>(this LayoutAreaHost host, T instance)
        => EditObservable(host.Hub.ServiceProvider, Observable.Return(instance), null, host.ViewerLocale());
    /// <summary>
    /// Renders an auto-generated editor for <paramref name="instance"/> and a companion control
    /// built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="instance">The object to edit.</param>
    /// <param name="result">Factory that produces a companion control from the current instance value.</param>
    /// <returns>A stacked control containing the editor and the companion.</returns>
    public static UiControl Edit<T>(this IMessageHub hub, T instance,
        Func<T, UiControl> result)
        => hub.ServiceProvider.Edit(Observable.Return(instance), (i, _, _) => result(i));
    /// <summary>
    /// Renders an auto-generated editor for values emitted by <paramref name="observable"/> and a companion
    /// control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="observable">Observable stream of the object being edited.</param>
    /// <param name="result">Factory that produces a companion control from the current emitted value.</param>
    /// <returns>A stacked control containing the editor and the companion.</returns>
    public static UiControl Edit<T>(this IMessageHub hub, IObservable<T> observable,
        Func<T, UiControl> result)
        => hub.ServiceProvider.Edit(observable, (i, _, _) => result(i));
    /// <summary>
    /// Renders an auto-generated editor for <paramref name="instance"/> and a context-aware companion
    /// control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="instance">The object to edit.</param>
    /// <param name="result">Factory receiving the value, host, and rendering context to produce a companion control.</param>
    /// <returns>A stacked control containing the editor and the companion.</returns>
    public static UiControl Edit<T>(this IMessageHub hub, T instance,
        Func<T, LayoutAreaHost, RenderingContext, UiControl> result)
        => hub.ServiceProvider.Edit(Observable.Return(instance), result);
    /// <summary>
    /// Renders an auto-generated editor for <paramref name="instance"/> and a context-aware companion
    /// control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="instance">The object to edit.</param>
    /// <param name="result">Factory receiving the value, host, and rendering context to produce a companion control.</param>
    /// <returns>A stacked control containing the editor and the companion.</returns>
    public static UiControl Edit<T>(this IServiceProvider serviceProvider, T instance,
        Func<T, LayoutAreaHost, RenderingContext, UiControl> result)
        => serviceProvider.Edit(Observable.Return(instance), result);

    /// <summary>
    /// Renders an auto-generated editor for values emitted by <paramref name="observable"/> and a context-aware
    /// companion control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="observable">Observable stream of the object being edited.</param>
    /// <param name="result">Factory receiving the value, host, and rendering context to produce a companion control.</param>
    /// <returns>A stacked control containing the editor and the companion.</returns>
    public static UiControl Edit<T>(this IMessageHub hub, IObservable<T> observable,
        Func<T, LayoutAreaHost, RenderingContext, UiControl> result)
    => hub.ServiceProvider.Edit(observable, result);

    /// <summary>
    /// Renders an auto-generated editor for <paramref name="instance"/> bound to an auto-assigned data context key.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="instance">The object to edit.</param>
    /// <param name="id">Optional data context key; a new GUID string is used when null.</param>
    /// <returns>An <see cref="EditorControl"/> bound to the resolved data context.</returns>
    public static UiControl Edit<T>(
        this IServiceProvider serviceProvider, T instance,
        string? id = null)
        => serviceProvider.Edit(Observable.Return(instance), id!);
    /// <summary>
    /// Renders an auto-generated editor for <paramref name="type"/> bound to the data context keyed by <paramref name="id"/>.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="type">The CLR type whose properties are reflected into form fields.</param>
    /// <param name="id">Data context key used to read and write field values.</param>
    /// <returns>An <see cref="EditorControl"/> bound to the data at <paramref name="id"/>.</returns>
    public static UiControl Edit(
        this IMessageHub hub, Type type,
        string id)
        => hub.ServiceProvider.Edit(type, id);
    /// <summary>
    /// Renders an auto-generated editor for <paramref name="instance"/> bound to an auto-assigned data context key.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="instance">The object to edit.</param>
    /// <param name="id">Optional data context key; a new GUID string is used when null.</param>
    /// <returns>An <see cref="EditorControl"/> bound to the resolved data context.</returns>
    public static UiControl Edit<T>(
        this IMessageHub hub, T instance,
        string? id = null)
        => hub.ServiceProvider.Edit(Observable.Return(instance), id!);

    /// <summary>
    /// Renders an auto-generated editor for values emitted by <paramref name="observable"/> bound to an
    /// auto-assigned data context key.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="observable">Observable stream of the object being edited.</param>
    /// <param name="id">Optional data context key; a new GUID string is used when null.</param>
    /// <returns>An <see cref="EditorControl"/> bound to the resolved data context.</returns>
    public static UiControl Edit<T>(
        this IMessageHub hub,
        IObservable<T> observable,
        string? id = null)
        => hub.ServiceProvider.Edit(observable, id!);
    /// <summary>
    /// Primary implementation: renders an auto-generated editor for values emitted by <paramref name="observable"/>
    /// bound to the data context keyed by <paramref name="id"/>. One form field is generated per public property
    /// of <typeparamref name="T"/>.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="observable">Observable stream supplying the initial (and subsequent) value.</param>
    /// <param name="id">Data context key used to read and write field values.</param>
    /// <returns>An <see cref="EditorControl"/> bound to the data at <paramref name="id"/>.</returns>
    public static EditorControl Edit<T>(
        this IServiceProvider serviceProvider,
        IObservable<T> observable
        , string id)
        => EditObservable(serviceProvider, observable, id, AmbientViewerLocale(serviceProvider));

    /// <summary>
    /// The one body of the observable-bound editor, with the viewer's language passed EXPLICITLY.
    /// The <see cref="LayoutAreaHost"/> overloads pass the language of the viewer the host captured,
    /// so a form built after an async gate — where the ambient context is gone — still describes its
    /// fields in the viewer's language (MeshWeaver#7383).
    /// </summary>
    private static EditorControl EditObservable<T>(
        IServiceProvider serviceProvider, IObservable<T> observable, string? id, string? viewerLocale)
    {
        // The form's data id is allocated HERE, before the form is built: Bind would otherwise allocate it
        // afterwards, and a [MeshNodeCollection] field (it reads and writes the whole edited object at this id)
        // could not be dispatched to it (#9327).
        var dataId = id ?? Guid.NewGuid().AsString();
        Func<EditorControl, PropertyInfo, EditorControl> map =
            (editor, property) => serviceProvider.MapToSkinnedControl<EditorControl, EditorSkin>(editor, property, viewerLocale, dataId);
        return observable.Bind(_ =>
                typeof(T).GetProperties()
                    .Aggregate(new EditorControl() { Style = "width: 100%;" }, map),
            dataId);
    }
    /// <summary>
    /// Primary type-based implementation: renders an auto-generated editor for <paramref name="type"/>
    /// bound to the data context keyed by <paramref name="id"/>. One form field is generated per public property.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="type">The CLR type whose properties are reflected into form fields.</param>
    /// <param name="id">Data context key used to read and write field values.</param>
    /// <returns>An <see cref="EditorControl"/> bound to the data at <paramref name="id"/>.</returns>
    public static EditorControl Edit(this IServiceProvider serviceProvider, Type type, string id)
        => EditType(serviceProvider, type, id, AmbientViewerLocale(serviceProvider));

    private static EditorControl EditType(IServiceProvider serviceProvider, Type type, string id, string? viewerLocale)
        => type.GetProperties()
                    .Aggregate(new EditorControl(),
                        (editor, property) => serviceProvider.MapToSkinnedControl<EditorControl, EditorSkin>(editor, property, viewerLocale, id)) with
        { DataContext = LayoutAreaReference.GetDataPointer(id), Style = "width: 100%;" };


    private static readonly int DebounceWindow = 20; // milliseconds
    /// <summary>
    /// Renders an auto-generated editor for values emitted by <paramref name="observable"/> and stacks
    /// a context-aware companion control produced by <paramref name="result"/> below it, refreshed on each emission.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="observable">Observable stream of the object being edited.</param>
    /// <param name="result">Factory receiving the value, host, and rendering context to produce a companion control.</param>
    /// <returns>A stacked control containing the editor and the reactive companion.</returns>
    public static UiControl Edit<T>(
        this IServiceProvider serviceProvider,
        IObservable<T> observable,
        Func<T, LayoutAreaHost, RenderingContext, UiControl> result)
        => EditWithCompanion(serviceProvider, observable, result, AmbientViewerLocale(serviceProvider));

    private static UiControl EditWithCompanion<T>(
        IServiceProvider serviceProvider,
        IObservable<T> observable,
        Func<T, LayoutAreaHost, RenderingContext, UiControl> result,
        string? viewerLocale)
    {
        var id = Guid.NewGuid().AsString();
        var editor = EditObservable(serviceProvider, observable, id, viewerLocale);
        return Controls
            .Stack
            .WithView(editor)
            .WithView((host, ctx) =>
                host.Stream.GetDataStream<T>(id)
                    .ThrottleImmediate(TimeSpan.FromMilliseconds(DebounceWindow))
                    .Select(x => result.Invoke(x, host, ctx)));
    }
    /// <summary>
    /// Renders an auto-generated editor for values emitted by <paramref name="observable"/> and stacks
    /// an observable companion control produced by <paramref name="result"/> below it, refreshed on each emission.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="observable">Observable stream of the object being edited.</param>
    /// <param name="result">Factory returning an observable companion control from the value, host, and context.</param>
    /// <returns>A stacked control containing the editor and the reactive companion.</returns>
    public static UiControl Edit<T>(
        this IServiceProvider serviceProvider,
        IObservable<T> observable,
        Func<T, LayoutAreaHost, RenderingContext, IObservable<UiControl>> result)
        => EditWithCompanion(serviceProvider, observable, result, AmbientViewerLocale(serviceProvider));

    private static UiControl EditWithCompanion<T>(
        IServiceProvider serviceProvider,
        IObservable<T> observable,
        Func<T, LayoutAreaHost, RenderingContext, IObservable<UiControl>> result,
        string? viewerLocale)
    {
        var id = Guid.NewGuid().AsString();
        var editor = EditObservable(serviceProvider, observable, id, viewerLocale);
        return Controls
            .Stack
            .WithView(editor)
            .WithView((host, ctx) =>
                host.Stream.GetDataStream<T>(id)
                    .ThrottleImmediate(TimeSpan.FromMilliseconds(DebounceWindow))
                    .SelectMany(x => result.Invoke(x, host, ctx)));
    }

    #endregion
    #region Toolbar overloads
    /// <summary>
    /// Renders an auto-generated toolbar for <paramref name="instance"/> and a companion control
    /// built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="instance">The object whose properties populate the toolbar.</param>
    /// <param name="result">Factory that produces a companion control from the current instance value.</param>
    /// <returns>A stacked control containing the toolbar and the companion.</returns>
    public static UiControl Toolbar<T>(this LayoutAreaHost host, T instance,
        Func<T, UiControl> result)
        => host.Hub.ServiceProvider.Toolbar(Observable.Return(instance), (i, _, _) => result(i));
    /// <summary>
    /// Renders an auto-generated toolbar for <paramref name="instance"/> and an observable companion
    /// control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="instance">The object whose properties populate the toolbar.</param>
    /// <param name="result">Factory returning an observable companion control from the current instance value.</param>
    /// <returns>A stacked control containing the toolbar and the companion.</returns>
    public static UiControl Toolbar<T>(this LayoutAreaHost host, T instance,
        Func<T, IObservable<UiControl>> result)
        => host.Hub.ServiceProvider.Toolbar(Observable.Return(instance), (i, _, _) => result(i));
    /// <summary>
    /// Renders an auto-generated toolbar for <paramref name="instance"/> and a context-aware companion
    /// control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="instance">The object whose properties populate the toolbar.</param>
    /// <param name="result">Factory receiving the value, host, and rendering context to produce a companion control.</param>
    /// <returns>A stacked control containing the toolbar and the companion.</returns>
    public static UiControl Toolbar<T>(this LayoutAreaHost host, T instance,
        Func<T, LayoutAreaHost, RenderingContext, UiControl> result)
        => host.Hub.ServiceProvider.Toolbar(Observable.Return(instance), result);
    /// <summary>
    /// Renders an auto-generated toolbar for <paramref name="instance"/> and a context-aware observable companion
    /// control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="instance">The object whose properties populate the toolbar.</param>
    /// <param name="result">Factory returning an observable companion control from the value, host, and context.</param>
    /// <returns>A stacked control containing the toolbar and the companion.</returns>
    public static UiControl Toolbar<T>(this LayoutAreaHost host, T instance,
        Func<T, LayoutAreaHost, RenderingContext, IObservable<UiControl>> result)
        => host.Hub.ServiceProvider.Toolbar(Observable.Return(instance), result);
    /// <summary>
    /// Renders an auto-generated toolbar for <paramref name="instance"/> and a companion control
    /// built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="instance">The object whose properties populate the toolbar.</param>
    /// <param name="result">Factory that produces a companion control from the current instance value.</param>
    /// <returns>A stacked control containing the toolbar and the companion.</returns>
    public static UiControl Toolbar<T>(this IMessageHub hub, T instance,
        Func<T, UiControl> result)
        => hub.ServiceProvider.Toolbar(Observable.Return(instance), (i, _, _) => result(i));
    /// <summary>
    /// Renders an auto-generated toolbar for values emitted by <paramref name="observable"/> and a companion
    /// control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="observable">Observable stream of the object whose properties populate the toolbar.</param>
    /// <param name="result">Factory that produces a companion control from the current emitted value.</param>
    /// <returns>A stacked control containing the toolbar and the companion.</returns>
    public static UiControl Toolbar<T>(this IMessageHub hub, IObservable<T> observable,
        Func<T, UiControl> result)
        => hub.ServiceProvider.Toolbar(observable, (i, _, _) => result(i));
    /// <summary>
    /// Renders an auto-generated toolbar for <paramref name="instance"/> and a context-aware companion
    /// control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="instance">The object whose properties populate the toolbar.</param>
    /// <param name="result">Factory receiving the value, host, and rendering context to produce a companion control.</param>
    /// <returns>A stacked control containing the toolbar and the companion.</returns>
    public static UiControl Toolbar<T>(this IMessageHub hub, T instance,
        Func<T, LayoutAreaHost, RenderingContext, UiControl> result)
        => hub.ServiceProvider.Toolbar(Observable.Return(instance), result);
    /// <summary>
    /// Renders an auto-generated toolbar for <paramref name="instance"/> and a context-aware companion
    /// control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="instance">The object whose properties populate the toolbar.</param>
    /// <param name="result">Factory receiving the value, host, and rendering context to produce a companion control.</param>
    /// <returns>A stacked control containing the toolbar and the companion.</returns>
    public static UiControl Toolbar<T>(this IServiceProvider serviceProvider, T instance,
        Func<T, LayoutAreaHost, RenderingContext, UiControl> result)
        => serviceProvider.Toolbar(Observable.Return(instance), result);

    /// <summary>
    /// Renders an auto-generated toolbar for values emitted by <paramref name="observable"/> and a context-aware
    /// companion control built by <paramref name="result"/>, stacked vertically.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="observable">Observable stream of the object whose properties populate the toolbar.</param>
    /// <param name="result">Factory receiving the value, host, and rendering context to produce a companion control.</param>
    /// <returns>A stacked control containing the toolbar and the companion.</returns>
    public static UiControl Toolbar<T>(this IMessageHub hub, IObservable<T> observable,
        Func<T, LayoutAreaHost, RenderingContext, UiControl> result)
    => hub.ServiceProvider.Toolbar(observable, result);

    /// <summary>
    /// Renders an auto-generated toolbar for <paramref name="instance"/> bound to an auto-assigned data context key.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="instance">The object whose properties populate the toolbar.</param>
    /// <param name="id">Optional data context key; a new GUID string is used when null.</param>
    /// <returns>A <see cref="ToolbarControl"/> bound to the resolved data context.</returns>
    public static UiControl Toolbar<T>(
        this IServiceProvider serviceProvider, T instance,
        string? id = null)
        => serviceProvider.Toolbar(Observable.Return(instance), id!);
    /// <summary>
    /// Renders an auto-generated toolbar for <paramref name="instance"/> bound to an auto-assigned data context key.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="instance">The object whose properties populate the toolbar.</param>
    /// <param name="id">Optional data context key; a new GUID string is used when null.</param>
    /// <returns>A <see cref="ToolbarControl"/> bound to the resolved data context.</returns>
    public static UiControl Toolbar<T>(
        this IMessageHub hub, T instance,
        string? id = null)
        => hub.ServiceProvider.Toolbar(Observable.Return(instance), id!);

    /// <summary>
    /// Renders an auto-generated toolbar for values emitted by <paramref name="observable"/> bound to an
    /// auto-assigned data context key.
    /// </summary>
    /// <param name="hub">The message hub providing the service provider.</param>
    /// <param name="observable">Observable stream of the object whose properties populate the toolbar.</param>
    /// <param name="id">Optional data context key; a new GUID string is used when null.</param>
    /// <returns>A <see cref="ToolbarControl"/> bound to the resolved data context.</returns>
    public static UiControl Toolbar<T>(
        this IMessageHub hub,
        IObservable<T> observable,
        string? id = null)
        => hub.ServiceProvider.Toolbar(observable, id!);
    /// <summary>
    /// Renders an auto-generated toolbar for <paramref name="instance"/> bound to the data context keyed by <paramref name="id"/>.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="instance">The object whose properties populate the toolbar.</param>
    /// <param name="id">Data context key used to read and write field values.</param>
    /// <returns>A <see cref="ToolbarControl"/> bound to the data at <paramref name="id"/>.</returns>
    public static UiControl Toolbar<T>(
        this LayoutAreaHost host,
        T instance,
        string id)
        => host.Hub.ServiceProvider.Toolbar(Observable.Return(instance), id);

    /// <summary>
    /// Renders an auto-generated toolbar for values emitted by <paramref name="observable"/> bound to an
    /// auto-assigned data context key.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="observable">Observable stream of the object whose properties populate the toolbar.</param>
    /// <param name="id">Optional data context key; a new GUID string is used when null.</param>
    /// <returns>A <see cref="ToolbarControl"/> bound to the resolved data context.</returns>
    public static UiControl Toolbar<T>(
        this LayoutAreaHost host,
        IObservable<T> observable,
        string? id = null)
        => host.Hub.ServiceProvider.Toolbar(observable, id!);
    /// <summary>
    /// Primary implementation: renders an auto-generated toolbar for values emitted by <paramref name="observable"/>
    /// bound to the data context keyed by <paramref name="id"/>. One toolbar field is generated per public property
    /// of <typeparamref name="T"/>.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="observable">Observable stream supplying the initial (and subsequent) value.</param>
    /// <param name="id">Data context key used to read and write field values.</param>
    /// <returns>A <see cref="ToolbarControl"/> bound to the data at <paramref name="id"/>.</returns>
    public static ToolbarControl Toolbar<T>(
        this IServiceProvider serviceProvider,
        IObservable<T> observable,
        string id)
        => ToolbarObservable(serviceProvider, observable, id);

    /// <summary>
    /// The one body of the observable-bound toolbar. Its data id is allocated HERE, before its fields are
    /// built: Bind would otherwise allocate it afterwards (the overloads handed no id pass null), and a
    /// [MeshNodeCollection] field reads and writes the whole edited object at this id, so it could not be
    /// dispatched to it (#9327) - the same order EditObservable keeps for the form.
    /// </summary>
    private static ToolbarControl ToolbarObservable<T>(
        IServiceProvider serviceProvider, IObservable<T> observable, string? id)
    {
        var dataId = id ?? Guid.NewGuid().AsString();
        return observable.Bind(_ =>
                typeof(T).GetProperties()
                    .Aggregate(new ToolbarControl(),
                        (toolbar, property) => serviceProvider.MapToUnskinnedControl(toolbar, property, dataId)),
            dataId);
    }


    /// <summary>
    /// Renders an auto-generated toolbar for values emitted by <paramref name="observable"/> and stacks
    /// a context-aware companion control produced by <paramref name="result"/> below it, refreshed on each emission.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="observable">Observable stream of the object whose properties populate the toolbar.</param>
    /// <param name="result">Factory receiving the value, host, and rendering context to produce a companion control.</param>
    /// <returns>A stacked control containing the toolbar and the reactive companion.</returns>
    public static UiControl Toolbar<T>(
        this IServiceProvider serviceProvider,
        IObservable<T> observable,
        Func<T, LayoutAreaHost, RenderingContext, UiControl> result)
        => serviceProvider.Toolbar(observable, (t, host, ctx) => Observable.Return(result.Invoke(t, host, ctx)));
    /// <summary>
    /// Renders an auto-generated toolbar for values emitted by <paramref name="observable"/> and stacks
    /// an observable companion control produced by <paramref name="result"/> below it, refreshed on each emission.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="observable">Observable stream of the object whose properties populate the toolbar.</param>
    /// <param name="result">Factory returning an observable companion control from the value, host, and context.</param>
    /// <returns>A stacked control containing the toolbar and the reactive companion.</returns>
    public static UiControl Toolbar<T>(
        this IServiceProvider serviceProvider,
        IObservable<T> observable,
        Func<T, LayoutAreaHost, RenderingContext, IObservable<UiControl>> result)
    {
        var id = Guid.NewGuid().AsString();
        var editor = serviceProvider.Toolbar(observable, id);
        return Controls
            .Stack
            .WithView(editor)
            .WithView((host, ctx) =>
                host.Stream.GetDataStream<T>(id)
                    .ThrottleImmediate(TimeSpan.FromMilliseconds(DebounceWindow))
                    .SelectMany(x => result.Invoke(x, host, ctx)));
    }


    #endregion

    /// <summary>
    /// Appends a form field for <paramref name="propertyInfo"/> to <paramref name="editor"/>,
    /// choosing the appropriate input control (text, number, datetime, checkbox, select, etc.)
    /// based on property type and attributes.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies such as the type registry.</param>
    /// <param name="editor">The container control accumulating fields; returned with the new field appended.</param>
    /// <param name="propertyInfo">The property to convert into a form field.</param>
    /// <returns><paramref name="editor"/> with the field for <paramref name="propertyInfo"/> appended.</returns>
    public static T MapToControl<T>(
        this IServiceProvider serviceProvider,
        T editor,
        PropertyInfo propertyInfo)
    where T : ContainerControl<T>
        => serviceProvider.MapToUnskinnedControl(editor, propertyInfo, dataId: null);

    /// <summary>
    /// The unskinned field builder, with the data id of the form it builds for when the caller knows it
    /// (#9327). A [MeshNodeCollection] list is rendered only with that id, as the collection section reads
    /// and writes the whole edited object there: the toolbar passes it; the public MapToControl hands none,
    /// so a caller of it still gets no field for such a list.
    /// </summary>
    private static T MapToUnskinnedControl<T>(
        this IServiceProvider serviceProvider,
        T editor,
        PropertyInfo propertyInfo,
        string? dataId)
    where T : ContainerControl<T>
    {
        var label = propertyInfo.GetEditorLabel(AmbientViewerLocale(serviceProvider));

        var jsonPointerReference = GetJsonPointerReference(propertyInfo);



        var uiControlAttribute = propertyInfo.GetCustomAttribute<UiControlAttribute>();
        // Only use UiControlAttribute if it specifies a control type (not just styling)
        if (uiControlAttribute != null && (uiControlAttribute.EditControlType != null || uiControlAttribute.DisplayControlType != null))
            return editor.WithView((host, _) => RenderControl(host, uiControlAttribute.ControlType, propertyInfo, label, jsonPointerReference, uiControlAttribute.Options));


        var dimensionAttribute = propertyInfo.GetCustomAttribute<DimensionAttribute>();
        if (dimensionAttribute != null)
        {
            if (dimensionAttribute.Options is not null)
                return editor.WithView((host, _) => RenderListControl(host, Controls.Select, jsonPointerReference, dimensionAttribute.Options));
            return editor.WithView((host, ctx) =>
            {
                var id = Guid.NewGuid().AsString();
                host.RegisterForDisposal(ctx.Area,
                    host.FeedData(ctx.Area, id, GetStream(host, dimensionAttribute)));
                return Controls.Select(jsonPointerReference, new JsonPointerReference(LayoutAreaReference.GetDataPointer(id)));
            });
        }


        if (PickableEnumType(propertyInfo.PropertyType) is { } enumType)
            return editor.WithView((host, _) =>
            {
                // #4284: an enum had no branch here and the method returned `editor` unchanged —
                // the property was silently DROPPED from the generated form.
                var id = Guid.NewGuid().AsString();
                host.UpdateData(id, ConvertEnumToOptions(enumType, ViewerLocaleOf(host)));
                return RenderListControl(host, Controls.Select, jsonPointerReference, id);
            });
        // A numeric property declared [Slider(min, max, step)] renders as a slider with a number input
        // beside it, both bound to the property (the same declaration the node content editor reads).
        // A string declared [MeshNode(...)] is a REFERENCE to a node: it renders the node picker over
        // the declared queries, never the free-text box below. Without this branch the Edit macro
        // handed a learner a text field, the typed display name ("Winter Feast") was stored as the
        // reference, and the dependent read rendered "Missing reference" (Plugins#7064).
        // A string declared [ContentItem("collection")] is a file in that collection: the text field
        // with the Browse button the content editor renders, never the bare text box below (#9327).
        if (ContentItemReferenceAttribute(propertyInfo) is { } contentItemAttribute)
            return editor.WithView((host, _) => ContentItemRow(host,
                new TextFieldControl(jsonPointerReference) { Immediate = true, Label = label, Required = IsRequiredProperty(propertyInfo) },
                contentItemAttribute.Collection));
        if (MeshNodeReferenceAttribute(propertyInfo) is { } meshNodeAttribute)
            return editor.WithView((host, _) => RenderMeshNodePicker(host, meshNodeAttribute, jsonPointerReference, label: label, accessibleName: null));
        if (propertyInfo.PropertyType.IsNumber() && propertyInfo.GetCustomAttribute<SliderAttribute>() is not null)
            return editor.WithView((host, _) => RenderControl(host, typeof(SliderControl), propertyInfo, label, jsonPointerReference));
        if (propertyInfo.PropertyType.IsNumber())
            return editor.WithView((host, _) => RenderControl(host, typeof(NumberFieldControl), propertyInfo, label, jsonPointerReference, host.Hub.ServiceProvider.GetRequiredService<ITypeRegistry>().GetOrAddType(propertyInfo.PropertyType)));
        if (propertyInfo.PropertyType == typeof(string))
            return editor.WithView((host, _) => RenderControl(host, typeof(TextFieldControl), propertyInfo, label, jsonPointerReference));
        if (propertyInfo.PropertyType == typeof(DateTime) || propertyInfo.PropertyType == typeof(DateTime?))
            return editor.WithView((host, _) => RenderControl(host, typeof(DateTimeControl), propertyInfo, label, jsonPointerReference));
        if (propertyInfo.PropertyType == typeof(bool) || propertyInfo.PropertyType == typeof(bool?))
            return editor.WithView((host, _) => RenderControl(host, typeof(CheckBoxControl), propertyInfo, label, jsonPointerReference));

        // #9327: a list declared [MeshNodeCollection] is the collection section (its caption, the items and the
        // add button), the renderer the node content editor uses. It reads and writes the WHOLE edited object at
        // the form's one /data id, so it needs that id: the toolbar allocates it before dispatching and passes it;
        // the public MapToControl<T> is handed none and still leaves the property out. No property skin paints a
        // caption on this path, so the section paints its own.
        if (propertyInfo.GetCustomAttribute<MeshNodeCollectionAttribute>() != null && dataId is { } formDataId)
        {
            return editor.WithView((host, _) => BuildCollectionSection(host, propertyInfo, formDataId, AllowsEditing(propertyInfo)));
        }

        // TODO V10: Need so see if we can at least return some readonly display (20.09.2024, Roland Bürgi)
        return editor;

    }

    /// <summary>
    /// Appends a form field for <paramref name="propertyInfo"/> to <paramref name="editor"/>,
    /// choosing the appropriate input control based on property type and attributes, and applying
    /// a <see cref="PropertySkin"/> with the property's label and description.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies such as the type registry.</param>
    /// <param name="editor">The container control accumulating fields; returned with the new field appended.</param>
    /// <param name="propertyInfo">The property to convert into a form field.</param>
    /// <returns><paramref name="editor"/> with the skinned field for <paramref name="propertyInfo"/> appended.</returns>
    public static T MapToControl<T, TSkin>(
        this IServiceProvider serviceProvider,
        T editor,
        PropertyInfo propertyInfo)
        where T : ContainerControlWithItemSkin<T, TSkin, PropertySkin>
        where TSkin : Skin<TSkin>
        => serviceProvider.MapToSkinnedControl<T, TSkin>(editor, propertyInfo, AmbientViewerLocale(serviceProvider));

    /// <summary>
    /// The skinned field builder with the viewer's language passed EXPLICITLY — the skin's
    /// description is fixed when the form is BUILT, so the language must be the viewer's at that
    /// moment, not whatever the ambient context happens to hold (MeshWeaver#7383).
    /// </summary>
    private static T MapToSkinnedControl<T, TSkin>(
        this IServiceProvider serviceProvider,
        T editor,
        PropertyInfo propertyInfo,
        string? viewerLocale,
        string? dataId = null)
        where T : ContainerControlWithItemSkin<T, TSkin, PropertySkin>
        where TSkin : Skin<TSkin>
    {
        if (propertyInfo.GetCustomAttribute<BrowsableAttribute>()?.Browsable == false)
            return editor;

        var displayAttribute = propertyInfo.GetCustomAttribute<DisplayAttribute>();
        var propertySkinLabel = propertyInfo.GetEditorLabel(viewerLocale);
        string? label = null; // // TODO V10: This is to avoid duplication with property skin. do consistently in future. (19.01.2025, Roland Bürgi)

        // The description: a declared [Description] wins; otherwise the property's XML-doc summary.
        // The summary is NEVER read here. This runs while the form is built, on the rendering hub's
        // turn, and a cold read would load and parse the assembly's documentation file on it (#7386).
        // Already in memory (TrySummary reads nothing): the text itself, exactly as before. Cold: the
        // skin carries a DATA-BOUND description, a pointer into the area's /data that is seeded empty
        // when the field renders and filled with the summary once the mesh's I/O edge has read it
        // (hub.ObserveXmlDocsSummary). Both clients bind a skin Description (Blazor PropertyView's
        // DataBind, React PropertySkin's useResolve), so the field renders at once and the line follows.
        var declaredDescription = propertyInfo.LocalizedDescription(viewerLocale);
        object? description = declaredDescription;
        string? descriptionDataId = null;
        if (declaredDescription is null)
        {
            if (serviceProvider.GetRequiredService<ITypeRegistry>().XmlDocs().TrySummary(propertyInfo, out var summary))
                description = summary;
            else
            {
                descriptionDataId = XmlDocDescriptionDataId(propertyInfo);
                description = new JsonPointerReference(LayoutAreaReference.GetDataPointer(descriptionDataId));
            }
        }

        Func<PropertySkin, PropertySkin> skinConfiguration = skin =>
            skin with
            {
                Name = propertyInfo.Name.ToCamelCase(),
                Description = description,
                Label = propertySkinLabel
            };

        // Wraps a field's view so that, when its description is data-bound, rendering the field also
        // feeds the summary into the area's /data, seeded empty so the binding never waits on the read.
        Func<LayoutAreaHost, RenderingContext, TView> Described<TView>(Func<LayoutAreaHost, RenderingContext, TView> view)
            => descriptionDataId is null
                ? view
                : (host, ctx) =>
                {
                    host.RegisterForDisposal(ctx.Area,
                        host.FeedData(ctx.Area, descriptionDataId,
                            host.Hub.ObserveXmlDocsSummary(propertyInfo).StartWithInline(string.Empty)));
                    return view(host, ctx);
                };
        var jsonPointerReference = GetJsonPointerReference(propertyInfo);



        var uiControlAttribute = propertyInfo.GetCustomAttribute<UiControlAttribute>();
        // Only use UiControlAttribute if it specifies a control type (not just styling)
        if (uiControlAttribute != null && (uiControlAttribute.EditControlType != null || uiControlAttribute.DisplayControlType != null))
            return editor.WithView(Described((host, _) => RenderControl(host, uiControlAttribute.ControlType, propertyInfo, label, jsonPointerReference, uiControlAttribute.Options)), skinConfiguration);


        var dimensionAttribute = propertyInfo.GetCustomAttribute<DimensionAttribute>();
        if (dimensionAttribute != null)
        {
            if (dimensionAttribute.Options is not null)
                return editor.WithView(Described((host, _) => RenderListControl(host, Controls.Select, jsonPointerReference, dimensionAttribute.Options).WithAriaLabel(propertySkinLabel)), skinConfiguration);
            return editor.WithView(Described((host, ctx) =>
            {
                var id = Guid.NewGuid().AsString();
                host.RegisterForDisposal(ctx.Area,
                    host.FeedData(ctx.Area, id, GetStream(host, dimensionAttribute)));
                return RenderListControl(host, Controls.Select, jsonPointerReference, id).WithAriaLabel(propertySkinLabel);
            }), skinConfiguration);
        }


        if (PickableEnumType(propertyInfo.PropertyType) is { } enumType)
            return editor.WithView(Described((host, _) =>
            {
                // #4284: same gap as the unskinned dispatch above — no branch, property dropped.
                // The options render on THIS host, so they take its captured viewer's language.
                var id = Guid.NewGuid().AsString();
                host.UpdateData(id, ConvertEnumToOptions(enumType, ViewerLocaleOf(host)));
                return RenderListControl(host, Controls.Select, jsonPointerReference, id).WithAriaLabel(propertySkinLabel);
            }), skinConfiguration);
        // #7064 (Plugins): a [MeshNode] reference renders the node picker — same rule as the unskinned dispatch.
        // #9327: a [ContentItem] string renders the field + Browse row — same rule as the unskinned dispatch.
        if (ContentItemReferenceAttribute(propertyInfo) is { } contentItemAttribute)
            return editor.WithView(Described((host, _) => ContentItemRow(host,
                new TextFieldControl(jsonPointerReference) { Immediate = true, AriaLabel = propertySkinLabel, Required = IsRequiredProperty(propertyInfo) },
                contentItemAttribute.Collection)), skinConfiguration);
        if (MeshNodeReferenceAttribute(propertyInfo) is { } meshNodeAttribute)
            return editor.WithView(Described((host, _) => RenderMeshNodePicker(host, meshNodeAttribute, jsonPointerReference, label: null, accessibleName: propertySkinLabel)), skinConfiguration);
        if (propertyInfo.PropertyType.IsNumber() && propertyInfo.GetCustomAttribute<SliderAttribute>() is not null)
            return editor.WithView(Described((host, _) => RenderControl(host, typeof(SliderControl), propertyInfo, label, jsonPointerReference)), skinConfiguration);
        if (propertyInfo.PropertyType.IsNumber())
            return editor.WithView(Described((host, _) => RenderControl(host, typeof(NumberFieldControl), propertyInfo, label, jsonPointerReference, host.Hub.ServiceProvider.GetRequiredService<ITypeRegistry>().GetOrAddType(propertyInfo.PropertyType))), skinConfiguration);
        if (propertyInfo.PropertyType == typeof(string))
            return editor.WithView(Described((host, _) => RenderControl(host, typeof(TextFieldControl), propertyInfo, label, jsonPointerReference)), skinConfiguration);
        if (propertyInfo.PropertyType == typeof(DateTime) || propertyInfo.PropertyType == typeof(DateTime?))
            return editor.WithView(Described((host, _) => RenderControl(host, typeof(DateTimeControl), propertyInfo, label, jsonPointerReference)), skinConfiguration);
        if (propertyInfo.PropertyType == typeof(bool) || propertyInfo.PropertyType == typeof(bool?))
            return editor.WithView(Described((host, _) => RenderControl(host, typeof(CheckBoxControl), propertyInfo, label, jsonPointerReference)), skinConfiguration);

        // #9327: a list declared [MeshNodeCollection] is the collection section (the items and the add button),
        // the renderer the node content editor uses. It reads and writes the WHOLE edited object at the form's
        // one /data id, so it needs that id: the forms that allocate it before dispatching (EditObservable,
        // EditType) pass it; the public MapToControl<T, TSkin> is handed none and still leaves the property out.
        // The property skin paints the caption, so the section does not paint it a second time.
        if (propertyInfo.GetCustomAttribute<MeshNodeCollectionAttribute>() != null && dataId is { } formDataId)
        {
            return editor.WithView(Described((host, _) => BuildCollectionSection(host, propertyInfo, formDataId, AllowsEditing(propertyInfo), showCaption: false)), skinConfiguration);
        }

        // TODO V10: Need so see if we can at least return some readonly display (20.09.2024, Roland Bürgi)
        return editor;
    }


    /// <summary>
    /// The <c>/data</c> key a form field's data-bound XML-doc description is fed under: one per
    /// documented member, so re-building the form re-binds the same entry instead of minting another.
    /// A documentation ID is unique only WITHIN an assembly: two assemblies — or two collectible builds
    /// of one NodeType — can declare the same <c>P:Ns.Type.Prop</c> with different summaries, and one
    /// area may show forms over both. The defining module's build identity (its MVID) keeps their
    /// entries apart; the same build always maps to the same key.
    /// </summary>
    private static string XmlDocDescriptionDataId(PropertyInfo propertyInfo)
        => $"xmlDoc:{propertyInfo.Module.ModuleVersionId:N}:"
           + (XmlDocs.DocumentationId(propertyInfo)
              ?? $"{propertyInfo.DeclaringType?.FullName}.{propertyInfo.Name}");

    private static IObservable<IReadOnlyCollection<Option>> GetStream(LayoutAreaHost host, DimensionAttribute dimensionAttribute)
    {
        return host.Workspace
            .GetStream(
                new CollectionReference(
                    host.Workspace.DataContext.GetCollectionName(dimensionAttribute.Type)!))!
            .Select(x =>
                ConvertToOptions(
                    x.Value ?? throw new InvalidOperationException("Collection reference value is null"),
                    host.Workspace.DataContext.TypeRegistry.GetTypeDefinition(dimensionAttribute.Type)!));
    }


    private static IReadOnlyCollection<Option> ConvertToOptions(ICollection collection)
    {
        var elementType =
            collection is Array array
                ? array.GetType().GetElementType()
                : collection.GetType().GetInterfaces().Select(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>) ? i.GenericTypeArguments.First() : null).FirstOrDefault(x => x != null);
        if (elementType == null)
        {
            throw new ArgumentException("Collection does not have a generic type argument.");
        }

        var optionType = typeof(Option<>).MakeGenericType(elementType);
        return collection.Cast<object>().Select(x => (Option)Activator.CreateInstance(optionType, x, x.ToString()!.Wordify())!).ToArray();
    }

    /// <summary>
    /// The label for a generated editor field, resolved in the order a .NET author expects:
    /// <c>[Display(Name = …)]</c>, then <c>[DisplayName(…)]</c>, then the property name word-split.
    ///
    /// <para>
    /// 🚨 <c>[DisplayName]</c> (System.ComponentModel) used to be IGNORED — only
    /// <see cref="DisplayAttribute"/> (System.ComponentModel.DataAnnotations) was read. Both are
    /// standard, both are commonly reached for, and a declared label silently rendering as the raw
    /// property name is indistinguishable from "the attribute does not work". Doc/GUI/Editor's own
    /// example declares <c>[DisplayName("Full name")]</c> and rendered "Name".
    /// </para>
    ///
    /// <para>Kept in ONE place: MapToControl and the property-skin path both call it, so the field
    /// label and its skin label can never disagree.</para>
    ///
    /// <para>A declared name that is a KEY of the string catalog renders as that key's text in the
    /// viewer's language (<paramref name="viewerLocale"/>), so a generated form's captions follow
    /// the viewer like every other piece of chrome: <c>[DisplayName("serviceIdentities.field.role")]</c>
    /// reads "Role" for an English viewer and "Rolle" for a German one. A name that is not a key is
    /// shown as written, so every existing caption renders unchanged.</para>
    /// </summary>
    /// <param name="propertyInfo">The property the field edits.</param>
    /// <param name="viewerLocale">The viewer's language tag; null resolves to English.</param>
    internal static string GetEditorLabel(this PropertyInfo propertyInfo, string? viewerLocale)
        => LocalizedCaption(
               propertyInfo.GetCustomAttribute<DisplayAttribute>()?.Name
               ?? propertyInfo.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName,
               viewerLocale)
           ?? propertyInfo.Name.Wordify();

    /// <summary>A declared caption in the viewer's language: the catalog's text when
    /// <paramref name="declared"/> is a catalog key, otherwise <paramref name="declared"/> as written.</summary>
    private static string? LocalizedCaption(string? declared, string? viewerLocale)
        => declared is not null && LocalizationCatalog.ContainsKey(declared)
            ? LocalizationCatalog.Get(declared, viewerLocale)
            : declared;

    private static JsonPointerReference GetJsonPointerReference(PropertyInfo propertyInfo) =>
        new(propertyInfo.Name.ToCamelCase()!);

    /// <summary>
    /// Gives <paramref name="control"/> the accessible name <paramref name="accessibleName"/> when
    /// it is an input — the one place the generated editors express "this input is named by the
    /// caption beside it" (MeshWeaver#3863).
    ///
    /// <para>A control that is not an <see cref="IFormControl"/> is returned unchanged: a composite
    /// (the <c>[ContentItem]</c> text-field + Browse row, a collection section, the markdown editor)
    /// has no single input to name, and a <see cref="LabelControl"/> read-only view is not an input
    /// at all. Those surfaces are named where they are built, or recorded as not yet named in
    /// Doc/GUI/Editor — never silently skipped here.</para>
    /// </summary>
    private static UiControl WithAccessibleName(UiControl control, object? accessibleName)
        => accessibleName is null || control is not IFormControl formControl
            ? control
            : (UiControl)formControl.WithAriaLabel(accessibleName);

    private static IFormControl WithAccessibleName(IFormControl control, object? accessibleName)
        => accessibleName is null ? control : control.WithAriaLabel(accessibleName);


    /// <summary>The <see cref="MeshNodeAttribute"/> of a STRING property, or null — the one shape the
    /// Edit macro renders as a node picker (the value stored is the picked node's path).</summary>
    private static MeshNodeAttribute? MeshNodeReferenceAttribute(PropertyInfo propertyInfo)
        => propertyInfo.PropertyType == typeof(string) ? propertyInfo.GetCustomAttribute<MeshNodeAttribute>() : null;

    /// <summary>The <see cref="ContentItemAttribute"/> of a STRING property, or null — the shape both
    /// editors render as the field + Browse row (the value stored is the file's path in the collection).</summary>
    private static ContentItemAttribute? ContentItemReferenceAttribute(PropertyInfo propertyInfo)
        => propertyInfo.PropertyType == typeof(string) ? propertyInfo.GetCustomAttribute<ContentItemAttribute>() : null;

    /// <summary>Whether <paramref name="propertyInfo"/> is required — the same rule the content
    /// editor's <c>BuildEditControl</c> applies (a C# <c>required</c> member or <c>[Required]</c>).</summary>
    private static bool IsRequiredProperty(PropertyInfo propertyInfo)
        => propertyInfo.HasAttribute<RequiredMemberAttribute>() || propertyInfo.HasAttribute<RequiredAttribute>();

    /// <summary>
    /// The node picker for a <see cref="MeshNodeAttribute"/> property — the same control, queries
    /// and options the content editor's <c>BuildEditControl</c> renders, so the Edit macro and the
    /// node editor agree on what a node reference looks like. The caption follows the same split as
    /// <see cref="RenderControl"/>: the unskinned dispatch paints it on the control (<paramref name="label"/>),
    /// the skinned one leaves it to the <see cref="PropertySkin"/> and sets only the accessible name (#3863).
    /// </summary>
    private static UiControl RenderMeshNodePicker(
        LayoutAreaHost host,
        MeshNodeAttribute attribute,
        JsonPointerReference reference,
        string? label,
        string? accessibleName)
    {
        var nodeNamespace = host.Hub.Address.ToString();
        var picker = new MeshNodePickerControl(reference)
        {
            Queries = MeshNodeAttribute.ResolveQueries(attribute.Queries, nodeNamespace, nodeNamespace),
            Layout = attribute.Layout,
            Open = attribute.Open,
            DefaultToFirst = attribute.DefaultToFirst
        };
        if (label is not null)
            picker = picker.WithLabel(label);
        return accessibleName is null ? picker : picker.WithAriaLabel(accessibleName);
    }

    private static UiControl RenderControl(
        LayoutAreaHost host,
        Type controlType,
        PropertyInfo propertyInfo,
        string? label,
        JsonPointerReference reference,
        object? parameter = null)
    {
        // 🚨 The ACCESSIBLE name, and it is NOT the same thing as `label` (MeshWeaver#3863).
        // On the skinned path `label` is deliberately null so the caption is not painted twice —
        // the PropertySkin renders it as the surrounding <dt>. That left the input with no
        // accessible name at all: `getByRole('textbox', { name: question })` matched nothing.
        // Read from GetEditorLabel() — the SAME single source the PropertySkin's own label comes
        // from — so the accessible name and the visible term can never disagree (WCAG
        // label-in-name). When `label` IS set the Fluent host paints its own associated <label>,
        // so an aria-label would only shadow it: leave it alone.
        var ariaLabel = label is null ? propertyInfo.GetEditorLabel(ViewerLocaleOf(host)) : null;

        if (BasicControls.TryGetValue(controlType, out var factory))
            return (UiControl)WithAccessibleName(
                ((IFormControl)factory.Invoke(reference, propertyInfo, parameter!)).WithLabel(label!),
                ariaLabel);
        if (ListControls.TryGetValue(controlType, out var factory2))
            return (UiControl)WithAccessibleName(
                ((IListControl)factory2.Invoke(host, propertyInfo, reference, parameter!)).WithLabel(label!),
                ariaLabel);
        // 🚨 NOT covered, and deliberately so rather than by oversight. A SpecialControl is not an
        // IFormControl — MarkdownEditorControl is a composite editor with its own toolbar and its
        // own Blazor view, so its accessible name is an aria-labelledby/region question about that
        // composite, not an aria-label on a single input, and guessing at it here would ship an
        // unmeasured answer. Recorded in Doc/GUI/Editor.
        if (SpecialControls.TryGetValue(controlType, out var specialFactory))
            return specialFactory.Invoke(propertyInfo, reference);

        throw new ArgumentException($"Cannot convert type {controlType.FullName} to an editor field.");
    }

    private static readonly Dictionary<Type, Func<PropertyInfo, JsonPointerReference, UiControl>>
        SpecialControls = new()
        {
            { typeof(MarkdownEditorControl), RenderMarkdownEditor },
            { typeof(MarkdownControl), RenderMarkdownDisplay },
        };

    private static UiControl RenderMarkdownEditor(PropertyInfo property, JsonPointerReference reference)
    {
        var markdownAttr = property.GetCustomAttribute<MarkdownAttribute>();
        return new MarkdownEditorControl()
        {
            Value = reference,
            Height = markdownAttr?.EditorHeight ?? "200px",
            Placeholder = markdownAttr?.Placeholder ?? "Enter content (supports Markdown formatting)",
            ShowPreview = markdownAttr?.ShowPreview ?? false,
            TrackChangesEnabled = markdownAttr?.TrackChanges ?? false,
            Readonly = property.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false
        };
    }

    private static UiControl RenderMarkdownDisplay(PropertyInfo property, JsonPointerReference reference)
    {
        return new MarkdownControl(reference);
    }
    private static readonly Dictionary<Type, Func<LayoutAreaHost, PropertyInfo, JsonPointerReference, object, UiControl>>
        ListControls = new()
        {
            {typeof(SelectControl), (host,property, reference,options)=> RenderListControl(host, (r,o)=>new SelectControl(r,o){Required = property.HasAttribute<RequiredAttribute>(), Readonly = property.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false },  reference, options)},
            {typeof(RadioGroupControl), (host,property, reference,options)=> RenderListControl(host, (d,o)=>Controls.RadioGroup(d,o, property.PropertyType.Name), reference, options)},
            {typeof(ComboboxControl), (host,property, reference,options)=> RenderListControl(host, (r,o)=>new ComboboxControl(r,o){Required = property.HasAttribute<RequiredAttribute>(), Readonly = property.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false }, reference, options)},
            {typeof(ListboxControl), (host,property, reference,options)=> RenderListControl(host, (r,o) =>new ListboxControl(r,o){Required = property.HasAttribute<RequiredAttribute>(), Readonly = property.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false }, reference, options)},
        };


    private static TControl RenderListControl<TControl>(
        LayoutAreaHost host,
        Func<object, object, TControl> controlFactory,
       object data,
        object options)
    where TControl : ListControlBase<TControl>
    {
        if (options is string id)
            return controlFactory.Invoke(data, new JsonPointerReference(LayoutAreaReference.GetDataPointer(id)));
        if (options is JsonPointerReference)
            return controlFactory.Invoke(data, options);

        if (options is ICollection collection)
        {
            id = Guid.NewGuid().AsString();
            host.UpdateData(id, ConvertToOptions(collection));
            return controlFactory.Invoke(data, new JsonPointerReference(LayoutAreaReference.GetDataPointer(id)));
        }

        throw new ArgumentException(
            $"No implementation to parse dimension options of type {options.GetType().FullName}.");
    }

    private static readonly Dictionary<Type, Func<JsonPointerReference, PropertyInfo, object, UiControl>>
        BasicControls = new()
        {
            {
                typeof(SliderControl),
                (reference, property, _) => property.GetCustomAttribute<SliderAttribute>() is { } slider
                    ? new SliderControl(reference)
                    {
                        Min = slider.Min, Max = slider.Max, Step = slider.Step,
                        Format = slider.Format, Unit = slider.Unit, ShowNumberInput = true,
                        Readonly = property.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false,
                    }
                    : new SliderControl(reference) { ShowNumberInput = true }
            },
            {
                typeof(DateTimeControl),
                (reference, property, _) => new DateTimeControl(reference)
                {
                    Required =
                        property.HasAttribute<RequiredMemberAttribute>() ||
                        property.HasAttribute<RequiredAttribute>(),
                    Readonly =
                        property.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false ||
                        property.HasAttribute<KeyAttribute>()
                }
            },
            {
                typeof(TextFieldControl),
                (reference, property, _) => new TextFieldControl(reference)
                {
                    Required =
                        property.HasAttribute<RequiredMemberAttribute>() ||
                        property.HasAttribute<RequiredAttribute>(),
                    Readonly =
                        property.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false ||
                        property.HasAttribute<KeyAttribute>()
                }
            },
            {
                typeof(TextAreaControl),
                (reference, property, _) => new TextAreaControl(reference)
                {
                    Required =
                        property.HasAttribute<RequiredMemberAttribute>() ||
                        property.HasAttribute<RequiredAttribute>(),
                    Readonly =
                        property.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false ||
                        property.HasAttribute<KeyAttribute>()
                }
            },
            {
                typeof(NumberFieldControl),
                (reference, property, type) => new NumberFieldControl(reference, type)
                {
                    Required =
                        property.HasAttribute<RequiredMemberAttribute>() ||
                        property.HasAttribute<RequiredAttribute>(),
                    Readonly =
                        property.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false ||
                        property.HasAttribute<KeyAttribute>()
                }
            },
            {
                typeof(CheckBoxControl),
                (reference, property, _) => new CheckBoxControl(reference)
                {
                    Required =
                        property.HasAttribute<RequiredMemberAttribute>() ||
                        property.HasAttribute<RequiredAttribute>(),
                    Readonly = property.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false ||
                               property.HasAttribute<KeyAttribute>()
                }
            },
        };


    private static IReadOnlyCollection<Option> ConvertToOptions(InstanceCollection instances, ITypeDefinition dimensionType)
    {
        var displayNameSelector =
            typeof(INamed).IsAssignableFrom(dimensionType.Type)
                ? (Func<object, string>)(x => ((INamed)x).DisplayName)
                : o => o.ToString()!;

        var keyType = dimensionType.GetKeyType();
        var optionType = typeof(Option<>).MakeGenericType(keyType);
        var sortProperty = dimensionType.Type.GetProperties()
            .Select(p => (Sort: p.GetCustomAttribute<SortAttribute>(), Property: p))
            .Where(x => x.Sort is not null && x.Sort.Sortable)
            .ToArray();

        IEnumerable<KeyValuePair<object, object>> i = instances.Instances;
        if (sortProperty.Any())
            i = GetOrderedExpression(i, sortProperty);
        return i
            .Select(kvp => (Option)Activator.CreateInstance(optionType, [kvp.Key, displayNameSelector(kvp.Value)])!).ToArray();
    }

    private static IEnumerable<KeyValuePair<object, object>> GetOrderedExpression(IEnumerable<KeyValuePair<object, object>> instances, (SortAttribute? Sort, PropertyInfo Property)[] sortProperty)
    {
        var sort = sortProperty[0]; // TODO V10: what to do when we have many? (26.09.2025, Roland Buergi)

        return sort.Sort!.SortDirection switch
        {
            SortDirection.Ascending => instances.OrderBy(x => sort.Property.GetValue(x.Value)),
            SortDirection.Descending => instances.OrderByDescending(x => sort.Property.GetValue(x.Value)),
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    #region MapToToggleableControl

    /// <summary>
    /// Creates a control that toggles between read-only and edit modes.
    /// Read-only displays a LabelControl; click switches to edit mode.
    /// Edit mode shows an appropriate input control; blur switches back to read-only.
    /// Markdown properties (SeparateEditView) use a Done button instead of blur.
    /// </summary>
    /// <param name="serviceProvider">Service provider for resolving dependencies.</param>
    /// <param name="property">The property to create the control for.</param>
    /// <param name="dataId">The data ID used for data binding.</param>
    /// <param name="canEdit">Whether editing is allowed based on permissions.</param>
    /// <param name="host">The layout area host.</param>
    /// <param name="isToggleable">If true (default), starts read-only and toggles on click/blur. If false, stays in edit mode.</param>
    /// <param name="boundDataContext">When supplied, field read/writes go directly to this node-bound data context path instead of the layout-area /data/{dataId} pointer.</param>
    /// <returns>A reactive control that switches between read and edit modes.</returns>
    public static UiControl MapToToggleableControl(
        this IServiceProvider serviceProvider,
        PropertyInfo property,
        string dataId,
        bool canEdit,
        LayoutAreaHost host,
        bool isToggleable = true,
        string? boundDataContext = null)
    {
        var propName = property.Name.ToCamelCase()!;
        var editStateId = $"editState_{dataId}_{propName}";

        // Initialize the edit-state value only once per layout-area session so a re-render
        // doesn't reset edit mode. The "already seeded" set lives on the host (per-session
        // instance state), not a process-wide static set — see NoStaticState.md.
        // NB: edit-state ALWAYS lives in /data (keyed by dataId), never on the node — it is
        // transient view state, not node content. Only the field VALUE binding is redirected to
        // the node when boundDataContext is supplied.
        if (host.TryMarkEditStateInitialized(editStateId))
            host.UpdateData(editStateId, !isToggleable); // Start in edit mode when not toggleable

        // Get the edit state stream. StartWith the initial (seeded) value so the field renders
        // IMMEDIATELY and never stalls "awaiting first data" when the transient /data edit-state
        // seed hasn't replayed to THIS subscription — which happens on a re-render (the seed is
        // gated to once-per-session by TryMarkEditStateInitialized above, so the second
        // GetDataStream subscription gets no replay) and under cross-silo cache timing. Edit-state
        // is transient VIEW state: the view must DEFAULT and then react to toggles, never block on
        // the /data seed. Same default-then-react pattern as OverviewLayoutArea.BuildTitle.
        //
        // 🚨 The underlying rule is pinned by GetDataStreamUnsetIdTest (test/MeshWeaver.Layout.Test),
        // not by this comment: a never-written id emits NOTHING (a never-set bool is not `false`)
        // and never completes — so `GetDataStream(id).Take(1)` blocks the FIRST run, not a duplicate.
        // Read the assertions there before removing this StartWith.
        var editStateStream = host.Stream.GetDataStream<bool>(editStateId)
            .StartWithInline(!isToggleable) // matches the seed at line above; read-only when toggleable
            .DistinctUntilChanged();

        var isEditable = canEdit && AllowsEditing(property);

        // Handle MeshNodeCollectionAttribute - full width inline collection view
        if (property.GetCustomAttribute<MeshNodeCollectionAttribute>() != null)
        {
            return BuildCollectionSection(host, property, dataId, isEditable, boundDataContext: boundDataContext);
        }

        // A list of records on a node: one row of fields per element, bound into the node's array.
        if (isEditable && BuildRecordListSection(host, property, dataId, boundDataContext) is { } recordList)
            return recordList;

        // Handle markdown properties - full width with Done button
        var uiControlAttr = property.GetCustomAttribute<UiControlAttribute>();
        if (IsMarkdownProperty(property))
        {
            return BuildMarkdownToggle(host, property, dataId, editStateId, editStateStream, isEditable, isToggleable, boundDataContext);
        }

        // Regular property: Label + reactive read/edit view
        var displayName = GetToggleableDisplayName(property, host);

        // Apply style from UiControlAttribute if present - minimal padding for alignment
        var containerStyle = "padding: 4px 0;";
        if (!string.IsNullOrEmpty(uiControlAttr?.Style))
        {
            containerStyle += " " + uiControlAttr.Style;
        }

        return Controls.Stack
            .WithStyle(containerStyle)
            .WithView(Controls.Label(displayName)
                .WithStyle("font-weight: 600; color: var(--neutral-foreground-hint); font-size: 0.875rem;"))
            .WithView((h, _) => editStateStream
                .Select(isEditing => isEditing && isEditable
                    ? BuildEditControl(h, property, dataId, editStateId, isToggleable, boundDataContext)
                    : BuildReadonlyControl(h, property, dataId, editStateId, isEditable, boundDataContext)));
    }

    /// <summary>
    /// The DataContext a form control binds against: the node-bound <paramref name="boundDataContext"/>
    /// when supplied (the field reads/writes go straight to the node stream — see
    /// <see cref="LayoutAreaReference.MeshNodePrefix"/>), otherwise the layout-area
    /// <c>/data/{dataId}</c> pointer. One helper so every control in the toggleable machinery picks
    /// the same target without each callsite re-deciding.
    /// </summary>
    private static string EffectiveDataContext(string dataId, string? boundDataContext)
        => boundDataContext ?? LayoutAreaReference.GetDataPointer(dataId);

    /// <summary>
    /// Returns true if the property should render as markdown.
    /// This includes properties with [Markdown] attribute (SeparateEditView)
    /// and string properties named "Description" (by convention).
    /// </summary>
    internal static bool IsMarkdownProperty(PropertyInfo property)
        => property.GetCustomAttribute<UiControlAttribute>()?.SeparateEditView == true
           || (property.PropertyType == typeof(string)
               && property.Name.Equals("Description", StringComparison.OrdinalIgnoreCase)
               && property.GetCustomAttribute<UiControlAttribute>() == null);

    /// <summary>
    /// The viewer's language for label resolution on a render path. Read off the AccessContext
    /// that <c>LayoutAreaHost</c> captured for THIS subscriber, never from ambient culture — a
    /// layout-area render hops the hub scheduler, where an AsyncLocal culture would not survive
    /// and one user's UI could pick up another user's language.
    /// </summary>
    private static string? ViewerLocaleOf(LayoutAreaHost host)
        => host.ViewerLocale();

    /// <summary>
    /// The viewer's language for a form built WITHOUT a host (the <see cref="IServiceProvider"/> and
    /// <see cref="IMessageHub"/> overloads): the ambient AccessContext, which is the viewer's only
    /// while the caller runs on the render turn. A layout area that builds its form after an async
    /// gate calls the <see cref="LayoutAreaHost"/> overloads instead, which pass the language of the
    /// viewer the host captured (MeshWeaver#7383).
    /// </summary>
    private static string AmbientViewerLocale(IServiceProvider serviceProvider)
        => serviceProvider.GetService<AccessService>().ViewerLocale();

    /// <summary>
    /// Whether the property's own declaration lets it be edited: no <c>[Editable(false)]</c>, no
    /// <c>[Key]</c>. One rule for the node content editor, the Edit macro and the toolbar (#9327).
    /// </summary>
    private static bool AllowsEditing(PropertyInfo property)
        => property.GetCustomAttribute<EditableAttribute>()?.AllowEdit != false
           && !property.HasAttribute<KeyAttribute>();

    private static string GetToggleableDisplayName(PropertyInfo property, LayoutAreaHost host)
    {
        return LocalizedCaption(property.GetCustomAttribute<DisplayAttribute>()?.Name, ViewerLocaleOf(host))
               ?? property.LocalizedDescription(ViewerLocaleOf(host))
               ?? property.Name.Wordify();
    }

    /// <summary>
    /// Builds the read-only view for a property with click-to-edit support.
    /// </summary>
    private static UiControl BuildReadonlyControl(
        LayoutAreaHost host,
        PropertyInfo property,
        string dataId,
        string editStateId,
        bool isEditable,
        string? boundDataContext = null)
    {
        var propName = property.Name.ToCamelCase()!;
        var propType = property.PropertyType;

        var dimAttr = property.GetCustomAttribute<DimensionAttribute>();
        var uiAttr = property.GetCustomAttribute<UiControlAttribute>();
        var displayFormatAttr = property.GetCustomAttribute<DisplayFormatAttribute>();

        UiControl readOnlyControl;

        if (dimAttr != null)
        {
            readOnlyControl = BuildDimensionReadOnlyLabel(host, propName, dataId, dimAttr);
        }
        else if (property.GetCustomAttribute<MeshNodeAttribute>() != null
                 && propType == typeof(string))
        {
            readOnlyControl = new LabelControl(new JsonPointerReference(propName))
            {
                DataContext = EffectiveDataContext(dataId, boundDataContext)
            }.WithStyle("padding: 8px; min-height: 32px;");
        }
        else if (uiAttr?.Options != null)
        {
            readOnlyControl = BuildOptionsReadOnlyLabel(host, propName, dataId, uiAttr.Options);
        }
        else if (propType == typeof(DateTime) || propType == typeof(DateTime?))
        {
            var format = displayFormatAttr?.DataFormatString ?? "{0:d}";
            readOnlyControl = BuildFormattedDateLabel(host, propName, dataId, format);
        }
        else if (propType.IsIntegerType() || propType.IsRealType())
        {
            // A numeric scalar (int/decimal/double/… and their nullable variants) bound straight into a
            // string LabelControl renders BLANK: the client's ConvertJson<string> can't deserialize a JSON
            // number token to System.String (issue #322). Pre-stringify — honouring [DisplayFormat] so the
            // read-only Overview matches the DataGrid (PropertyViewBuilder) — into a display /data slot and
            // bind the label to that string, mirroring the DateTime/options branches.
            readOnlyControl = BuildFormattedNumberLabel(host, propName, dataId, displayFormatAttr?.DataFormatString);
        }
        else if (propType == typeof(bool) || propType == typeof(bool?))
        {
            readOnlyControl = new LabelControl(new JsonPointerReference(propName))
            {
                DataContext = EffectiveDataContext(dataId, boundDataContext)
            }.WithStyle("padding: 8px; min-height: 32px;");
        }
        else
        {
            // Generic (free-text) read-only label: wrap long values instead of clipping so the
            // content is readable without entering edit mode (see issue #195).
            readOnlyControl = new LabelControl(new JsonPointerReference(propName))
            {
                DataContext = EffectiveDataContext(dataId, boundDataContext)
            }.WithStyle("padding: 8px; min-height: 32px; background: var(--neutral-fill-rest); border-radius: 4px; white-space: pre-wrap; word-break: break-word;");
        }

        if (isEditable)
        {
            var clickableStack = Controls.Stack
                .WithStyle("cursor: pointer;")
                .WithView(readOnlyControl)
                .WithClickAction(ctx =>
                {
                    ctx.Host.UpdateData(editStateId, true);
                    return Task.CompletedTask;
                });
            return clickableStack;
        }

        return readOnlyControl;
    }

    private static UiControl BuildDimensionReadOnlyLabel(
        LayoutAreaHost host,
        string propName,
        string dataId,
        DimensionAttribute dimensionAttr)
    {
        var collectionName = host.Workspace.DataContext.GetCollectionName(dimensionAttr.Type);

        if (string.IsNullOrEmpty(collectionName))
        {
            return new LabelControl(new JsonPointerReference(propName))
            {
                DataContext = LayoutAreaReference.GetDataPointer(dataId)
            }.WithStyle("padding: 8px; min-height: 32px;");
        }

        var displayLabelId = $"displayLabel_{dataId}_{propName}";
        FeedDimensionDisplayName(host, propName, dataId, collectionName, displayLabelId);

        return new LabelControl(new JsonPointerReference(LayoutAreaReference.GetDataPointer(displayLabelId)))
            .WithStyle("padding: 8px; min-height: 32px;");
    }

    /// <summary>
    /// The data half of <see cref="BuildDimensionReadOnlyLabel"/>: resolves the bound key against
    /// the dimension collection and writes its display name into <c>/data/{displayLabelId}</c>,
    /// which the label is bound to. Builds no control — the label renders at once and follows
    /// every change of the key or the collection.
    /// </summary>
    private static void FeedDimensionDisplayName(
        LayoutAreaHost host, string propName, string dataId, string collectionName, string displayLabelId)
    {
        var dataStream = host.Stream.GetDataStream<JsonElement>(dataId);
        var collectionStream = host.Workspace.GetStream(new CollectionReference(collectionName));

        if (collectionStream != null)
        {
            // Use ReplaceDisposable to prevent duplicate subscriptions when control is rebuilt
            // Use DistinctUntilChanged to prevent endless emissions from CombineLatest
            string? lastDisplayName = null;
            host.ReplaceDisposable(displayLabelId,
                host.FeedData(null, displayLabelId, dataStream.CombineLatest(collectionStream, (data, collection) =>
                {
                    if (data.ValueKind == JsonValueKind.Undefined || collection?.Value == null)
                        return "";

                    if (!data.TryGetProperty(propName, out var valueElement))
                        return "";

                    var keyValue = valueElement.ValueKind switch
                    {
                        JsonValueKind.String => valueElement.GetString(),
                        JsonValueKind.Number => valueElement.TryGetInt64(out var l) ? (object)l : valueElement.GetDouble(),
                        _ => null
                    };

                    if (keyValue == null)
                        return "";

                    if (collection.Value.Instances.TryGetValue(keyValue, out var instance))
                    {
                        if (instance is INamed named)
                            return named.DisplayName;
                        return instance.ToString() ?? "";
                    }

                    return keyValue.ToString() ?? "";
                }),
                displayName =>
                {
                    // Manual DistinctUntilChanged to avoid endless emissions
                    if (displayName == lastDisplayName)
                        return;
                    lastDisplayName = displayName;
                    host.UpdateData(displayLabelId, displayName);
                }));
        }
        else
        {
            host.UpdateData(displayLabelId, "");
        }
    }

    private static UiControl BuildOptionsReadOnlyLabel(
        LayoutAreaHost host,
        string propName,
        string dataId,
        object options)
    {
        var displayLabelId = $"displayLabel_{dataId}_{propName}";
        var optionsList = ConvertOptionsForToggle(options);

        var dataStream = host.Stream.GetDataStream<JsonElement>(dataId);
        // Use ReplaceDisposable to prevent duplicate subscriptions when control is rebuilt
        string? lastDisplayName = null;
        host.ReplaceDisposable(displayLabelId,
            host.FeedData(null, displayLabelId, dataStream.Select(data =>
            {
                if (data.ValueKind == JsonValueKind.Undefined)
                    return "";

                if (!data.TryGetProperty(propName, out var valueElement))
                    return "";

                var keyValue = valueElement.ValueKind == JsonValueKind.String
                    ? valueElement.GetString()
                    : valueElement.ToString();

                var option = optionsList.FirstOrDefault(o => o.GetItem()?.ToString() == keyValue);
                return option?.Text ?? keyValue ?? "";
            }),
            displayName =>
            {
                // Manual DistinctUntilChanged to avoid unnecessary emissions
                if (displayName == lastDisplayName)
                    return;
                lastDisplayName = displayName;
                host.UpdateData(displayLabelId, displayName);
            }));

        return new LabelControl(new JsonPointerReference(LayoutAreaReference.GetDataPointer(displayLabelId)))
            .WithStyle("padding: 8px; min-height: 32px;");
    }

    private static UiControl BuildFormattedDateLabel(
        LayoutAreaHost host,
        string propName,
        string dataId,
        string format)
    {
        var displayLabelId = $"displayLabel_{dataId}_{propName}";

        var dataStream = host.Stream.GetDataStream<JsonElement>(dataId);
        // Use ReplaceDisposable to prevent duplicate subscriptions when control is rebuilt
        string? lastFormattedDate = null;
        host.ReplaceDisposable(displayLabelId,
            host.FeedData(null, displayLabelId, dataStream.Select(data =>
            {
                if (data.ValueKind == JsonValueKind.Undefined)
                    return "";

                if (!data.TryGetProperty(propName, out var valueElement))
                    return "";

                if (valueElement.ValueKind == JsonValueKind.Null)
                    return "";

                if (valueElement.TryGetDateTime(out var dateTime))
                {
                    try
                    {
                        return string.Format(format, dateTime);
                    }
                    catch
                    {
                        return dateTime.ToShortDateString();
                    }
                }

                return valueElement.ToString();
            }),
            formattedDate =>
            {
                // Manual DistinctUntilChanged to avoid unnecessary emissions
                if (formattedDate == lastFormattedDate)
                    return;
                lastFormattedDate = formattedDate;
                host.UpdateData(displayLabelId, formattedDate);
            }));

        return new LabelControl(new JsonPointerReference(LayoutAreaReference.GetDataPointer(displayLabelId)))
            .WithStyle("padding: 8px; min-height: 32px;");
    }

    /// <summary>
    /// Read-only display for a numeric scalar property: pre-stringifies the value into a display
    /// <c>/data</c> slot and binds a <see cref="LabelControl"/> to it, mirroring
    /// <see cref="BuildFormattedDateLabel"/>. Binding a JSON number straight into a string-typed label
    /// renders BLANK (the client cannot deserialize a number token to <see cref="string"/> — issue #322),
    /// so the value is formatted server-side here instead. When a <paramref name="format"/> from
    /// <c>[DisplayFormat]</c> is supplied it is honoured (consistent with the DataGrid); a null/absent
    /// numeric renders EMPTY, never <c>"0"</c>.
    /// </summary>
    private static UiControl BuildFormattedNumberLabel(
        LayoutAreaHost host,
        string propName,
        string dataId,
        string? format)
    {
        var displayLabelId = $"displayLabel_{dataId}_{propName}";

        var dataStream = host.Stream.GetDataStream<JsonElement>(dataId);
        // Use ReplaceDisposable to prevent duplicate subscriptions when the control is rebuilt.
        string? lastFormatted = null;
        host.ReplaceDisposable(displayLabelId,
            host.FeedData(null, displayLabelId, dataStream.Select(data =>
            {
                if (data.ValueKind == JsonValueKind.Undefined)
                    return "";

                if (!data.TryGetProperty(propName, out var valueElement))
                    return "";

                // A nullable numeric that is null → EMPTY (not "0"); an unexpected shape → its raw text.
                if (valueElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    return "";
                if (valueElement.ValueKind != JsonValueKind.Number)
                    return valueElement.ToString();

                // No [DisplayFormat] → the JSON's own numeric text (no spurious ".0", no culture drift).
                if (string.IsNullOrEmpty(format))
                    return valueElement.GetRawText();

                // [DisplayFormat] → format a real numeric value; decimal preserves precision for currency.
                try
                {
                    if (valueElement.TryGetDecimal(out var dec))
                        return string.Format(format, dec);
                    if (valueElement.TryGetDouble(out var dbl))
                        return string.Format(format, dbl);
                }
                catch (FormatException)
                {
                    // Malformed format string — fall through to the raw numeric text.
                }
                return valueElement.GetRawText();
            }),
            formatted =>
            {
                // Manual DistinctUntilChanged to avoid unnecessary emissions.
                if (formatted == lastFormatted)
                    return;
                lastFormatted = formatted;
                host.UpdateData(displayLabelId, formatted);
            }));

        return new LabelControl(new JsonPointerReference(LayoutAreaReference.GetDataPointer(displayLabelId)))
            .WithStyle("padding: 8px; min-height: 32px;");
    }

    /// <summary>
    /// Builds the edit view for a property with optional blur action for auto-switching back to read mode.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="property">The property to create the control for.</param>
    /// <param name="dataId">The data ID used for data binding.</param>
    /// <param name="editStateId">The edit state ID for toggling.</param>
    /// <param name="isToggleable">If true, blur switches back to read-only mode. If false, stays in edit mode.</param>
    /// <param name="boundDataContext">When supplied, field read/writes go directly to this node-bound data context path instead of the layout-area /data/{dataId} pointer.</param>
    private static UiControl BuildEditControl(
        LayoutAreaHost host,
        PropertyInfo property,
        string dataId,
        string editStateId,
        bool isToggleable,
        string? boundDataContext = null)
    {
        var propName = property.Name.ToCamelCase()!;
        var jsonPointer = new JsonPointerReference(propName);
        var propType = property.PropertyType;
        var isRequired = property.HasAttribute<RequiredMemberAttribute>() || property.HasAttribute<RequiredAttribute>();
        var typeRegistry = host.Hub.ServiceProvider.GetRequiredService<ITypeRegistry>();

        UiControl editCtrl;

        var uiAttr = property.GetCustomAttribute<UiControlAttribute>();
        // Only use CreateEditControlFromUiAttribute if a control type is actually specified
        if (uiAttr != null && uiAttr.SeparateEditView != true && (uiAttr.EditControlType != null || uiAttr.DisplayControlType != null || uiAttr.Options != null))
        {
            editCtrl = CreateEditControlFromUiAttribute(host, uiAttr, property, jsonPointer, isRequired, editStateId, isToggleable);
        }
        else if (property.GetCustomAttribute<ContentItemAttribute>() is { } contentItemAttr
                 && propType == typeof(string))
        {
            editCtrl = CreateContentItemControl(host, jsonPointer, dataId, editStateId, isRequired, isToggleable, contentItemAttr.Collection,
                GetToggleableDisplayName(property, host));
        }
        else if (property.GetCustomAttribute<DimensionAttribute>() is { } dimAttr)
        {
            editCtrl = CreateDimensionSelectControl(host, jsonPointer, dimAttr, isRequired, dataId, editStateId, isToggleable);
        }
        else if (property.GetCustomAttribute<MeshNodeAttribute>() is { } meshNodeAttr
                 && propType == typeof(string))
        {
            var nodeNamespace = host.Hub.Address.ToString();
            editCtrl = new MeshNodePickerControl(jsonPointer)
            {
                Queries = MeshNodeAttribute.ResolveQueries(meshNodeAttr.Queries, nodeNamespace, nodeNamespace),
                Required = isRequired,
                Layout = meshNodeAttr.Layout,
                Open = meshNodeAttr.Open,
                DefaultToFirst = meshNodeAttr.DefaultToFirst
            };
        }
        else if (PickableEnumType(propType) is { } enumType)
        {
            // #4284: an enum matched none of the branches and landed in the TextFieldControl
            // fallthrough — a free-text box for a closed set, where a typo binds to nothing and
            // nothing shows the valid values. The same shape as #777, one property type over.
            // MeshNodeContentEditorControl.FromType already renders an enum as a picker; this
            // path now agrees with it. Options are stable-keyed like the dimension select so a
            // rebuild of the control re-uses the same data slot instead of leaking one per edit.
            var optionsId = $"enumOpts_{dataId}_{jsonPointer.Pointer}";
            host.UpdateData(optionsId, ConvertEnumToOptions(enumType, ViewerLocaleOf(host)));
            var selectCtrl = new SelectControl(jsonPointer, new JsonPointerReference(LayoutAreaReference.GetDataPointer(optionsId)))
            {
                Required = isRequired
            };
            editCtrl = isToggleable
                ? selectCtrl.WithBlurAction(ctx => SwitchToReadOnlyMode(ctx, editStateId))
                : selectCtrl;
        }
        else if ((propType.IsIntegerType() || propType.IsRealType())
                 && property.GetCustomAttribute<SliderAttribute>() is { } slider)
        {
            // [Slider(min, max, step)]: a slider with a number input beside it, bound to the same value.
            var sliderCtrl = new SliderControl(jsonPointer)
            {
                Min = slider.Min, Max = slider.Max, Step = slider.Step,
                Format = slider.Format, Unit = slider.Unit, ShowNumberInput = true,
                Required = isRequired,
            };
            editCtrl = isToggleable
                ? sliderCtrl.WithBlurAction(ctx => SwitchToReadOnlyMode(ctx, editStateId))
                : sliderCtrl;
        }
        else if (propType.IsIntegerType() || propType.IsRealType())
        {
            var numCtrl = new NumberFieldControl(jsonPointer, typeRegistry.GetOrAddType(propType))
            {
                Required = isRequired,
                Immediate = true,
                AutoFocus = isToggleable // Only auto-focus when toggleable (user just clicked)
            };
            editCtrl = isToggleable
                ? numCtrl.WithBlurAction(ctx => SwitchToReadOnlyMode(ctx, editStateId))
                : numCtrl;
        }
        else if (propType == typeof(DateTime) || propType == typeof(DateTime?))
        {
            var dateCtrl = new DateTimeControl(jsonPointer)
            {
                Required = isRequired
            };
            editCtrl = isToggleable
                ? dateCtrl.WithBlurAction(ctx => SwitchToReadOnlyMode(ctx, editStateId))
                : dateCtrl;
        }
        else if (propType == typeof(bool) || propType == typeof(bool?))
        {
            editCtrl = new CheckBoxControl(jsonPointer) { Required = isRequired };
        }
        else if (propType != typeof(string)
                 && typeof(System.Collections.IEnumerable).IsAssignableFrom(propType))
        {
            // #777: a collection has no scalar text form. The TextFieldControl fallthrough below binds
            // it Immediate, so a single keystroke overwrites the whole list with a string and corrupts
            // the node's content (the node then fails to deserialize and the form degrades to editing
            // JsonElement internals). Render the value read-only — the same LabelControl the display
            // path uses — so an edit can never destroy the list. A list of records bound to a node
            // never gets here: it has a real editor (BuildRecordListSection, #9585).
            editCtrl = new LabelControl(jsonPointer);
        }
        else if (IsObjectValued(propType))
        {
            // #8831: a record / class value is a JSON OBJECT. The TextFieldControl fallthrough below is
            // a string-typed box: TextFieldView deserialises the bound value to string, so an object
            // throws JsonException (StartObject) on every bind, and with Immediate = true the first
            // keystroke would overwrite the whole object with a string (the #777 corruption). Same
            // defect class as #777 (collections) and #4284 (enums), one property type over. Render the
            // value read-only — a LabelControl shows an object as its JSON text — until a real editor
            // for it exists.
            editCtrl = new LabelControl(jsonPointer);
        }
        else
        {
            var textCtrl = new TextFieldControl(jsonPointer)
            {
                Required = isRequired,
                Immediate = true,
                AutoFocus = isToggleable // Only auto-focus when toggleable
            };
            editCtrl = isToggleable
                ? textCtrl.WithBlurAction(ctx => SwitchToReadOnlyMode(ctx, editStateId))
                : textCtrl;
        }

        // 🚨 The accessible name for the CLICK-TO-EDIT form (MeshWeaver#3863). Here the caption is
        // painted as a SIBLING LabelControl above the input (MapToToggleableControl) — a FluentLabel
        // that carries no `for`, with no id to point it at — so without this the field renders as a
        // bare `textbox` with no accessible name at all, exactly as the skinned path did. Read from
        // GetToggleableDisplayName, the SAME single source that caption comes from, so the two can
        // never drift apart (WCAG label-in-name).
        editCtrl = WithAccessibleName(editCtrl, GetToggleableDisplayName(property, host));

        // Apply style from UiControlAttribute if present, otherwise no default constraints
        var attrStyle = property.GetCustomAttribute<UiControlAttribute>()?.Style;
        editCtrl = editCtrl with
        {
            DataContext = EffectiveDataContext(dataId, boundDataContext),
            Style = attrStyle
        };

        return editCtrl;
    }

    private static Task SwitchToReadOnlyMode(UiActionContext ctx, string editStateId)
    {
        ctx.Host.UpdateData(editStateId, false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Creates a text field + "Browse" button for [ContentItem] properties.
    /// The Browse button opens a modal dialog with a FileBrowser for the collection.
    /// </summary>
    private static UiControl CreateContentItemControl(
        LayoutAreaHost host,
        JsonPointerReference jsonPointer,
        string dataId,
        string editStateId,
        bool isRequired,
        bool isToggleable,
        string collection,
        string accessibleName)
    {
        return ContentItemRow(host, new TextFieldControl(jsonPointer)
        {
            Required = isRequired,
            Immediate = true,
            DataContext = LayoutAreaReference.GetDataPointer(dataId),
            // The row is a composite (field + Browse), so BuildEditControl's blanket naming cannot
            // reach the input — name it here instead of leaving it unnamed (MeshWeaver#3863).
            AriaLabel = accessibleName
        }, collection);
    }

    /// <summary>
    /// The <c>[ContentItem]</c> row: <paramref name="textCtrl"/> beside a "Browse" button that opens
    /// the collection's file browser in a dialog. ONE builder for the content editor
    /// (<see cref="CreateContentItemControl"/>, bound to its own <c>/data</c> id) and the Edit macro
    /// (<c>MapToControl</c>, bound to the editor's data context) — MeshWeaver#9327: the macro had no
    /// branch, so a <c>[ContentItem]</c> string fell through to a bare text field with no Browse.
    /// </summary>
    private static UiControl ContentItemRow(LayoutAreaHost host, TextFieldControl textCtrl, string collection)
    {
        var browseButton = Controls.Button(host.Localize("ui.browse"))
            .WithAppearance(Appearance.Outline)
            .WithStyle("flex-shrink: 0;")
            .WithClickAction(ctx =>
            {
                var fileBrowser = new FileBrowserControl(collection);
                var dialog = Controls.Dialog(fileBrowser, "Select File")
                    .WithSize("L")
                    .WithClosable(true);
                ctx.Host.UpdateArea(DialogControl.DialogArea, dialog);
                return Task.CompletedTask;
            });

        var row = Controls.Stack
            .WithOrientation(Orientation.Horizontal)
            .WithStyle("gap: 8px; align-items: center; width: 100%;")
            .WithView(textCtrl.WithStyle("flex: 1;"))
            .WithView(browseButton);

        return row;
    }

    private static UiControl CreateEditControlFromUiAttribute(
        LayoutAreaHost host,
        UiControlAttribute attr,
        PropertyInfo property,
        JsonPointerReference jsonPointer,
        bool isRequired,
        string editStateId,
        bool isToggleable)
    {
        var controlType = attr.EditControlType ?? attr.DisplayControlType;

        if (controlType == typeof(TextAreaControl))
        {
            var textArea = new TextAreaControl(jsonPointer)
            {
                Required = isRequired,
                AutoFocus = isToggleable
            };
            return isToggleable
                ? textArea.WithBlurAction(ctx => SwitchToReadOnlyMode(ctx, editStateId))
                : textArea;
        }

        // SelectControl with options (either explicit SelectControl type or just Options set)
        if ((controlType == typeof(SelectControl) || controlType == null) && attr.Options != null)
        {
            var optionsId = Guid.NewGuid().AsString();
            host.UpdateData(optionsId, ConvertOptionsForToggle(attr.Options));
            var selectCtrl = new SelectControl(jsonPointer, new JsonPointerReference(LayoutAreaReference.GetDataPointer(optionsId)))
            {
                Required = isRequired
            };
            return isToggleable
                ? selectCtrl.WithBlurAction(ctx => SwitchToReadOnlyMode(ctx, editStateId))
                : selectCtrl;
        }

        // Default to TextField
        var textField = new TextFieldControl(jsonPointer)
        {
            Required = isRequired,
            Immediate = true,
            AutoFocus = isToggleable
        };
        return isToggleable
            ? textField.WithBlurAction(ctx => SwitchToReadOnlyMode(ctx, editStateId))
            : textField;
    }

    private static UiControl CreateDimensionSelectControl(
        LayoutAreaHost host,
        JsonPointerReference jsonPointer,
        DimensionAttribute dimensionAttr,
        bool isRequired,
        string dataId,
        string editStateId,
        bool isToggleable)
    {
        var collectionName = host.Workspace.DataContext.GetCollectionName(dimensionAttr.Type);
        if (string.IsNullOrEmpty(collectionName))
        {
            var fallback = new TextFieldControl(jsonPointer)
            {
                Required = isRequired,
                Immediate = true,
                AutoFocus = isToggleable
            };
            return isToggleable
                ? fallback.WithBlurAction(ctx => SwitchToReadOnlyMode(ctx, editStateId))
                : fallback;
        }

        var registrationKey = $"dimensionOptions_{dataId}_{jsonPointer.Pointer}";
        var optionsId = $"dimOpts_{dataId}_{jsonPointer.Pointer}"; // Use stable ID instead of Guid
        FeedDimensionOptions(host, collectionName, dimensionAttr, registrationKey, optionsId);

        var ctrl = new SelectControl(jsonPointer, new JsonPointerReference(LayoutAreaReference.GetDataPointer(optionsId)))
        {
            Required = isRequired
        };
        return isToggleable
            ? ctrl.WithBlurAction(ctx => SwitchToReadOnlyMode(ctx, editStateId))
            : ctrl;
    }

    /// <summary>
    /// The data half of <see cref="CreateDimensionSelectControl"/>: projects the dimension
    /// collection into select options at <c>/data/{optionsId}</c>, which the select is bound to.
    /// Builds no control. <c>ReplaceDisposable</c> keeps one subscription per key when the
    /// control is rebuilt.
    /// </summary>
    private static void FeedDimensionOptions(
        LayoutAreaHost host, string collectionName, DimensionAttribute dimensionAttr,
        string registrationKey, string optionsId)
    {
        // A dimension whose collection has no stream, whose stream emits no collection, or whose
        // type is not registered is a misconfigured dimension: each of these threw before (a null
        // dereference) and still throws — now naming what is missing. The feed runs through
        // FeedData, so a fault on a later emission reaches its error arm and is logged, never an
        // unhandled exception on the hub.
        var dimensions = host.Workspace.GetStream(new CollectionReference(collectionName))
            ?? throw new InvalidOperationException(
                $"No data stream for the dimension collection '{collectionName}'.");
        host.ReplaceDisposable(registrationKey,
            host.FeedData(null, optionsId, dimensions
                .Select(x => ConvertDimensionToOptionsForToggle(
                    x.Value ?? throw new InvalidOperationException(
                        $"The dimension collection '{collectionName}' emitted no instances."),
                    host.Workspace.DataContext.TypeRegistry.GetTypeDefinition(dimensionAttr.Type)
                        ?? throw new InvalidOperationException(
                            $"The dimension type '{dimensionAttr.Type.Name}' is not registered.")))));
    }

    /// <summary>
    /// Builds a full-width section for a collection property marked with [MeshNodeCollection].
    /// Renders items inline as chips/tags from the bound data.
    /// If editable, adds x buttons per item for deletion and a + button to add new items.
    /// </summary>
    /// <param name="host">The layout area host.</param>
    /// <param name="property">The collection property to render.</param>
    /// <param name="dataId">The data ID used for data binding.</param>
    /// <param name="isEditable">Whether delete and add controls are shown.</param>
    /// <param name="showCaption">Whether the section paints its own caption; false where a property skin already paints it.</param>
    /// <param name="boundDataContext">When supplied, the items are read from and written to this bound node, never to <c>/data</c>.</param>
    private static UiControl BuildCollectionSection(
        LayoutAreaHost host,
        PropertyInfo property,
        string dataId,
        bool isEditable,
        bool showCaption = true,
        string? boundDataContext = null)
    {
        var field = new CollectionField(dataId, property.Name.ToCamelCase()!, boundDataContext);
        var stack = Controls.Stack
            .WithWidth("100%")
            .WithStyle("margin-top: 16px;");
        if (showCaption)
            stack = stack.WithView(Controls.Label(GetToggleableDisplayName(property, host))
                .WithStyle("font-weight: 600; color: var(--neutral-foreground-hint); font-size: 0.875rem; margin-bottom: 8px;"));
        stack = stack.WithView((h, _) =>
            field.Observe(h).Select(items => BuildCollectionChips(h, items, field, isEditable)));

        // Add "+" button when editable
        if (isEditable)
        {
            var collectionAttr = property.GetCustomAttribute<MeshNodeCollectionAttribute>();
            if (collectionAttr != null)
            {
                stack = stack.WithView(Controls.Button(host.Localize("ui.plusAdd"))
                    .WithAppearance(Appearance.Lightweight)
                    .WithStyle("align-self: flex-start; margin-top: 4px; font-size: 0.85rem;")
                    .WithClickAction(ctx =>
                    {
                        ShowAddCollectionItemDialog(ctx, property, collectionAttr, field);
                        return Task.CompletedTask;
                    }));
            }
        }

        return stack;
    }

    private static UiControl BuildCollectionChips(
        LayoutAreaHost host,
        JsonElement? items,
        CollectionField field,
        bool isEditable)
    {
        if (items is not { ValueKind: JsonValueKind.Array } arr)
            return Controls.Hint(host.Localize("ui.none"));

        var chipStack = Controls.Stack
            .WithOrientation(Orientation.Horizontal)
            .WithStyle("flex-wrap: wrap; gap: 6px; align-items: center;");

        var index = 0;
        foreach (var item in arr.EnumerateArray())
        {
            var itemLabel = GetCollectionItemLabel(item);
            var label = itemLabel ?? host.Localize("ui.empty");
            var isDenied = item.ValueKind == JsonValueKind.Object
                           && item.TryGetProperty("denied", out var d) && d.ValueKind == JsonValueKind.True;
            var capturedIndex = index;

            // A collection item is a neutral badge; a denied one is struck through.
            var chip = Controls.Badge(label).WithAppearance("Neutral");
            if (isDenied)
                chip = chip.WithStyle("text-decoration: line-through; opacity: 0.6;");

            if (isEditable)
            {
                // The badge + an × button that removes the item.
                var chipRow = Controls.Stack
                    .WithOrientation(Orientation.Horizontal)
                    .WithStyle("display: inline-flex; align-items: center; gap: 0;")
                    .WithView(chip)
                    .WithView(Controls.Button("×")
                        // The glyph is all a reader sees; the label is the button's tooltip and accessible name.
                        // Naming the item also makes the button of another item a DIFFERENT control: an equal
                        // one is not re-rendered and would keep the click of the item it replaced.
                        .WithLabel($"{host.Localize("common.remove")}: {label}")
                        .WithAppearance(Appearance.Stealth)
                        .WithStyle("min-width: 18px; padding: 0 2px; height: 20px; font-size: 14px; line-height: 1;")
                        .WithReactiveClickAction(ctx =>
                            RemoveCollectionItem(ctx.Host, field, capturedIndex, itemLabel)));
                chipStack = chipStack.WithView(chipRow);
            }
            else
            {
                chipStack = chipStack.WithView(chip);
            }

            index++;
        }

        if (index == 0)
            return Controls.Hint(host.Localize("ui.none"));

        return chipStack;
    }

    /// <summary>The text of a collection item: a bare node path is its own label; null when there is none.</summary>
    private static string? GetCollectionItemLabel(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
            return item.GetString() is { Length: > 0 } path ? path : null;
        if (item.ValueKind != JsonValueKind.Object)
            return null;

        // Try common property names for the display label
        foreach (var name in new[] { "role", "group", "name", "id", "value" })
        {
            if (item.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.String)
            {
                var str = val.GetString();
                if (!string.IsNullOrEmpty(str))
                    return str;
            }
        }
        // Don't show raw JSON — the caller shows a placeholder
        return null;
    }

    /// <summary>
    /// The list a collection section shows and edits: the bound node's own field when the form is bound to
    /// a node, otherwise the property of the edited object at the form's <c>/data</c> id. On a node page
    /// <c>/data</c> is only a one-way mirror of the node, so an edit written there never reached it (#10063).
    /// </summary>
    private sealed record CollectionField(string DataId, string PropName, string? BoundDataContext)
    {
        public IObservable<JsonElement?> Observe(LayoutAreaHost host)
            => BoundDataContext is null
                ? host.Stream.GetDataStream<JsonElement>(DataId)
                    .Select(data => data.TryGetProperty(PropName, out var items) ? items : (JsonElement?)null)
                : NodeFields(host).Observe(host.Hub, BoundDataContext, PropName);

        /// <summary>
        /// Applies <paramref name="edit"/> to the CURRENT items and writes them back; an edit answering
        /// false changes nothing. Returned, never subscribed here: the click owns the subscription, so a
        /// refusal reaches the person as the click's own.
        /// </summary>
        public IObservable<Unit> Update(LayoutAreaHost host, Func<System.Text.Json.Nodes.JsonArray, bool> edit)
            => BoundDataContext is null
                ? host.Stream.GetDataStream<JsonElement>(DataId).Take(1).Do(data =>
                {
                    var edited = System.Text.Json.Nodes.JsonNode.Parse(data.GetRawText())!.AsObject();
                    if (Edited(data.TryGetProperty(PropName, out var items) ? items : null, edit) is not { } changed)
                        return;
                    edited[PropName] = changed;
                    host.UpdateData(DataId, JsonSerializer.Deserialize<JsonElement>(edited.ToJsonString()));
                }).Select(_ => Unit.Default)
                : NodeFields(host).Update(host.Hub, BoundDataContext, PropName, items => Edited(items, edit));

        private static System.Text.Json.Nodes.JsonArray? Edited(
            JsonElement? items, Func<System.Text.Json.Nodes.JsonArray, bool> edit)
        {
            var array = items is { ValueKind: JsonValueKind.Array } current
                ? System.Text.Json.Nodes.JsonNode.Parse(current.GetRawText())!.AsArray()
                : new System.Text.Json.Nodes.JsonArray();
            return edit(array) ? array : null;
        }

        private static INodeBoundFields NodeFields(LayoutAreaHost host)
            => host.Hub.ServiceProvider.GetRequiredService<INodeBoundFields>();
    }

    /// <summary>
    /// The chip's × click: takes the item it was drawn for out of the list. The list may have changed since
    /// the chip was drawn, so the position counts only while it still holds that item; otherwise the first
    /// item with the same label goes, and none when it is already gone.
    /// </summary>
    private static IObservable<Unit> RemoveCollectionItem(
        LayoutAreaHost host, CollectionField field, int index, string? label)
        => field.Update(host, items =>
        {
            bool IsIt(int i) => string.Equals(
                GetCollectionItemLabel(JsonSerializer.SerializeToElement(items[i])), label, StringComparison.Ordinal);
            var position = index < items.Count && IsIt(index)
                ? index
                : Enumerable.Range(0, items.Count).Where(IsIt).DefaultIfEmpty(-1).First();
            if (position < 0)
                return false;
            items.RemoveAt(position);
            return true;
        });

    /// <summary>
    /// Shows a dialog with a MeshNodePickerControl to select a node, then adds it as a new item
    /// in the collection array.
    /// </summary>
    private static void ShowAddCollectionItemDialog(
        UiActionContext ctx,
        PropertyInfo property,
        MeshNodeCollectionAttribute collectionAttr,
        CollectionField field)
    {
        var formId = $"add_collection_{Guid.NewGuid().AsString()}";
        ctx.Host.UpdateData(formId, new Dictionary<string, object?> { ["selectedItem"] = "" });

        // Resolve queries with the node's namespace
        var nodeNamespace = ctx.Hub.Address.ToString();
        var queries = MeshNodeCollectionAttribute.ResolveQueries(collectionAttr.Queries, nodeNamespace, nodeNamespace);

        // The field's own caption, in the viewer's language, names the picker and the dialog.
        var caption = GetToggleableDisplayName(property, ctx.Host);

        // Determine the element type and its key property name (first string property)
        var elementType = GetCollectionElementType(property);
        var keyPropName = GetCollectionKeyPropertyName(elementType);

        var formContent = Controls.Stack.WithStyle("gap: 16px; padding: 16px;")
            .WithView(new MeshNodePickerControl(new JsonPointerReference("selectedItem"))
            {
                Queries = queries,
                Label = caption,
                Required = true,
                DataContext = LayoutAreaReference.GetDataPointer(formId)
            });

        var actions = Controls.Stack
            .WithOrientation(Orientation.Horizontal)
            .WithStyle("justify-content: flex-end; gap: 8px;")
            .WithView(Controls.Button(ctx.Host.Localize("ui.add"))
                .WithAppearance(Appearance.Accent)
                .WithReactiveClickAction(addCtx =>
                    addCtx.Host.Stream.GetDataStream<Dictionary<string, object?>>(formId)
                        .Take(1)
                        .SelectMany(formValues =>
                        {
                            var selectedValue = formValues.GetValueOrDefault("selectedItem")?.ToString()?.Trim();
                            if (string.IsNullOrEmpty(selectedValue))
                            {
                                var errorDialog = Controls.Dialog(
                                    Controls.Markdown(ctx.Host.Localize("ui.selectItem")),
                                    ctx.Host.Localize("dialog.validationError")
                                ).WithSize("S").WithClosable(true);
                                addCtx.Host.UpdateArea(DialogControl.DialogArea, errorDialog);
                                return Observable.Return(Unit.Default);
                            }
                            addCtx.Host.UpdateArea(DialogControl.DialogArea, null!);
                            return AddCollectionItem(addCtx.Host, field, elementType, keyPropName, selectedValue);
                        })))
            .WithView(Controls.Button(ctx.Host.Localize("common.cancel"))
                .WithAppearance(Appearance.Neutral)
                .WithClickAction(cancelCtx =>
                {
                    cancelCtx.Host.UpdateArea(DialogControl.DialogArea, null!);
                    return Task.CompletedTask;
                }));

        var dialog = Controls.Dialog(formContent, $"{ctx.Host.Localize("ui.add")}: {caption}")
            .WithSize("M")
            .WithActions(actions);

        ctx.Host.UpdateArea(DialogControl.DialogArea, dialog);
    }

    /// <summary>
    /// Adds a new item to the collection.
    /// Creates a default instance of the element type with the key property set to the selected value.
    /// </summary>
    private static IObservable<Unit> AddCollectionItem(
        LayoutAreaHost host,
        CollectionField field,
        Type? elementType,
        string? keyPropName,
        string selectedValue)
    {
        return field.Update(host, items =>
        {
            // Build the new item JSON
            System.Text.Json.Nodes.JsonNode? newItem;
            if (elementType == typeof(string))
            {
                // A list of bare node paths: the item IS the path.
                newItem = System.Text.Json.Nodes.JsonValue.Create(selectedValue);
            }
            else if (elementType != null)
            {
                // Create a default instance and set the key property
                var instance = Activator.CreateInstance(elementType)!;
                if (!string.IsNullOrEmpty(keyPropName))
                {
                    var prop = elementType.GetProperty(keyPropName);
                    prop?.SetValue(instance, selectedValue);
                }
                // The hub's own options: the item must carry the same member names (camelCase) as the
                // items already in the list, or the chip finds no label to show.
                newItem = JsonSerializer.SerializeToNode(instance, elementType, host.Hub.JsonSerializerOptions);
            }
            else
            {
                newItem = new System.Text.Json.Nodes.JsonObject
                {
                    [keyPropName ?? "value"] = selectedValue
                };
            }

            items.Add(newItem);
            return true;
        });
    }

    /// <summary>
    /// The editor of a list of records that is bound to a NODE (MeshWeaver#9585): a row of fields per
    /// element, a remove button in every row and an add button below. The row is declared once and the
    /// client repeats it over the node's own array, so every field reads from and writes to the node;
    /// adding and removing go through the node stream. Nothing is copied into <c>/data</c>.
    ///
    /// <para>Null — the caller then shows the value read-only, as before — when the form is not bound
    /// to a node, when the hub has no mesh to write to, or when an element has a member no row field
    /// can edit (see <see cref="RecordListMembers"/>): a row that silently left a member out would
    /// look complete.</para>
    /// </summary>
    private static UiControl? BuildRecordListSection(
        LayoutAreaHost host, PropertyInfo property, string dataId, string? boundDataContext)
    {
        if (LayoutAreaReference.TryParseMeshNodeDataContext(boundDataContext) is not { } node
            || property.GetCustomAttribute<UiControlAttribute>() is { EditControlType: not null } or { DisplayControlType: not null }
            || RecordListMembers(property) is not { } members
            || host.Hub.ServiceProvider.GetService<INodeBoundListWriter>() is not { } writer)
            return null;

        var propName = property.Name.ToCamelCase()!;
        var listContext = LayoutAreaReference.GetMeshNodeDataContext(node.NodePath, node.BindContent,
            string.IsNullOrEmpty(node.SubPath) ? propName : $"{node.SubPath}/{propName}");
        var rowDataId = $"{dataId}_{propName}";

        var row = Controls.Stack
            .WithOrientation(Orientation.Horizontal)
            .WithWidth("100%")
            .WithStyle("flex-wrap: wrap; gap: 8px; align-items: flex-end;");
        foreach (var member in members.Members)
        {
            var label = GetToggleableDisplayName(member, host);
            var field = IsReadOnlyMember(member)
                ? new LabelControl(new JsonPointerReference(member.Name.ToCamelCase()!))
                // The row's context comes from the client, which appends the row's index to the list's.
                : BuildEditControl(host, member, rowDataId, $"editState_{rowDataId}_{member.Name}", isToggleable: false)
                    with { DataContext = null };
            row = row.WithView(field is IFormControl form ? (UiControl)form.WithLabel(label) : field);
        }

        row = row.WithView(Controls.Button(host.Localize("common.remove"))
            .WithAppearance(Appearance.Lightweight)
            .WithReactiveClickAction(ctx => ctx.Row is { } clicked
                ? writer.Remove(ctx.Hub, listContext, clicked)
                : Observable.Throw<Unit>(new InvalidOperationException("The click does not say which row it came from."))));

        return Controls.Stack
            .WithWidth("100%")
            .WithStyle("padding: 4px 0; gap: 8px;")
            .WithView(Controls.Label(GetToggleableDisplayName(property, host))
                .WithStyle("font-weight: 600; color: var(--neutral-foreground-hint); font-size: 0.875rem;"))
            .WithView(new ItemTemplateControl(row, new JsonPointerReference("")) { DataContext = listContext })
            .WithView(Controls.Button(host.Localize("ui.plusAdd"))
                .WithAppearance(Appearance.Lightweight)
                .WithStyle("align-self: flex-start;")
                .WithReactiveClickAction(ctx => writer.Add(
                    ctx.Hub, listContext, NewRecord(members.ElementType, ctx.Hub.JsonSerializerOptions))));
    }

    /// <summary>
    /// The element type and the members a row of <paramref name="property"/>'s list shows, or null when
    /// the property is not a list of records whose every member a single field can hold.
    /// </summary>
    internal static (Type ElementType, IReadOnlyList<PropertyInfo> Members)? RecordListMembers(PropertyInfo property)
    {
        if (property.PropertyType == typeof(string) || property.HasAttribute<MeshNodeCollectionAttribute>())
            return null;
        var element = property.PropertyType.GetInterfaces().Append(property.PropertyType)
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            .Select(i => i.GetGenericArguments()[0])
            .FirstOrDefault();
        if (element is null || element.IsAbstract || !IsObjectValued(element)
            || element.IsDefined(typeof(System.Text.Json.Serialization.JsonPolymorphicAttribute), inherit: false))
            return null;
        var members = element.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0
                        && p.GetCustomAttribute<BrowsableAttribute>()?.Browsable != false
                        && p.GetCustomAttribute<System.Text.Json.Serialization.JsonIgnoreAttribute>() is not
                            { Condition: System.Text.Json.Serialization.JsonIgnoreCondition.Always })
            .ToArray();
        return members.Length > 0 && members.All(IsRowMember) ? (element, members) : null;
    }

    /// <summary>A member one field of a row can show and write.</summary>
    private static bool IsRowMember(PropertyInfo member)
    {
        var type = member.PropertyType;
        // The Browse button of a [ContentItem] writes to the form's own /data entry, not to the row.
        if (member.HasAttribute<ContentItemAttribute>())
            return false;
        return type == typeof(string) || type.IsIntegerType() || type.IsRealType()
               || type == typeof(bool) || type == typeof(bool?)
               || type == typeof(DateTime) || type == typeof(DateTime?)
               || PickableEnumType(type) is not null;
    }

    private static bool IsReadOnlyMember(PropertyInfo member)
        => !member.CanWrite || member.HasAttribute<KeyAttribute>()
           || member.GetCustomAttribute<EditableAttribute>()?.AllowEdit == false;

    /// <summary>
    /// A new, empty element as JSON. A <c>required</c> member gets the empty value of its type, because
    /// the node's content could not be read back without it.
    /// </summary>
    private static System.Text.Json.Nodes.JsonObject NewRecord(Type elementType, JsonSerializerOptions options)
    {
        var canCreate = elementType.IsValueType || elementType.GetConstructor(Type.EmptyTypes) is not null;
        var json = (canCreate
                       ? JsonSerializer.SerializeToNode(Activator.CreateInstance(elementType), elementType, options)
                       : null) as System.Text.Json.Nodes.JsonObject
                   ?? new System.Text.Json.Nodes.JsonObject();
        foreach (var member in elementType.GetProperties().Where(p => p.HasAttribute<RequiredMemberAttribute>()))
        {
            var name = member.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>()?.Name
                       ?? options.PropertyNamingPolicy?.ConvertName(member.Name) ?? member.Name;
            json[name] ??= member.PropertyType == typeof(string)
                ? ""
                : member.PropertyType.IsValueType
                    ? JsonSerializer.SerializeToNode(Activator.CreateInstance(member.PropertyType), member.PropertyType, options)
                    : null;
        }

        return json;
    }

    /// <summary>
    /// Gets the element type of a collection property (e.g., IReadOnlyList&lt;RoleAssignment&gt; → RoleAssignment).
    /// </summary>
    private static Type? GetCollectionElementType(PropertyInfo property)
    {
        var propType = property.PropertyType;
        if (propType.IsGenericType)
        {
            return propType.GetGenericArguments().FirstOrDefault();
        }
        if (propType.IsArray)
        {
            return propType.GetElementType();
        }
        // Try interfaces
        var listInterface = propType.GetInterfaces()
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyList<>));
        return listInterface?.GetGenericArguments().FirstOrDefault();
    }

    /// <summary>
    /// Gets the key property name of a collection element type (the first string property).
    /// For RoleAssignment → "Role", for MembershipEntry → "Group".
    /// </summary>
    private static string? GetCollectionKeyPropertyName(Type? elementType)
    {
        if (elementType == null) return null;
        return elementType.GetProperties()
            .Where(p => p.PropertyType == typeof(string))
            .Select(p => p.Name)
            .FirstOrDefault();
    }

    /// <param name="host">The layout area host.</param>
    /// <param name="property">The markdown property to render.</param>
    /// <param name="dataId">The data ID used for data binding.</param>
    /// <param name="editStateId">The edit state ID for toggling.</param>
    /// <param name="editStateStream">Observable stream of edit state.</param>
    /// <param name="isEditable">Whether the property is editable.</param>
    /// <param name="isToggleable">If true, allows toggling between read/edit. If false, stays in edit mode.</param>
    /// <param name="boundDataContext">When supplied, field read/writes go directly to this node-bound data context path instead of the layout-area /data/{dataId} pointer.</param>
    private static UiControl BuildMarkdownToggle(
        LayoutAreaHost host,
        PropertyInfo property,
        string dataId,
        string editStateId,
        IObservable<bool> editStateStream,
        bool isEditable,
        bool isToggleable,
        string? boundDataContext = null)
    {
        var propName = property.Name.ToCamelCase()!;
        var displayName = GetToggleableDisplayName(property, host);

        // When not toggleable and editable, always show edit view
        if (!isToggleable && isEditable)
        {
            return Controls.Stack
                .WithWidth("100%")
                .WithStyle("margin-top: 16px;")
                .WithView(BuildMarkdownEditView(host, property, dataId, editStateId, isToggleable, boundDataContext));
        }

        return Controls.Stack
            .WithWidth("100%")
            .WithStyle("margin-top: 16px;")
            .WithView((h, _) =>
                editStateStream
                    .DistinctUntilChanged()
                    .Select(isEditing =>
                        isEditing && isEditable
                            ? BuildMarkdownEditView(h, property, dataId, editStateId, isToggleable, boundDataContext)
                            : BuildMarkdownReadView(h, property, dataId, displayName, editStateId, isEditable, boundDataContext)));
    }

    private static UiControl BuildMarkdownReadView(
        LayoutAreaHost host,
        PropertyInfo property,
        string dataId,
        string displayName,
        string editStateId,
        bool isEditable,
        string? boundDataContext = null)
    {
        var propName = property.Name.ToCamelCase()!;

        var markdownControl = new MarkdownControl(new JsonPointerReference(propName))
        {
            DataContext = EffectiveDataContext(dataId, boundDataContext)
        };

        var contentStack = Controls.Stack
            .WithWidth("100%")
            .WithStyle("background: var(--neutral-fill-rest); border-radius: 4px; padding: 12px;" + (isEditable ? " cursor: pointer;" : ""))
            .WithView(Controls.Label(displayName).WithStyle("font-weight: 600; color: var(--neutral-foreground-hint); font-size: 0.875rem; margin-bottom: 8px;"))
            .WithView(markdownControl);

        if (isEditable)
        {
            contentStack = contentStack.WithClickAction(ctx =>
            {
                ctx.Host.UpdateData(editStateId, true);
                return Task.CompletedTask;
            });
        }

        return contentStack;
    }

    private static UiControl BuildMarkdownEditView(
        LayoutAreaHost host,
        PropertyInfo property,
        string dataId,
        string editStateId,
        bool isToggleable,
        string? boundDataContext = null)
    {
        var propName = property.Name.ToCamelCase()!;
        var markdownAttr = property.GetCustomAttribute<MarkdownAttribute>();

        var editor = new MarkdownEditorControl()
            .WithHeight(markdownAttr?.EditorHeight ?? "400px")
            .WithMaxHeight("none")
            .WithTrackChanges(markdownAttr?.TrackChanges ?? false)
            .WithPlaceholder(markdownAttr?.Placeholder ?? "Enter content...") with
        {
            Value = new JsonPointerReference(propName),
            DataContext = EffectiveDataContext(dataId, boundDataContext)
        };

        var stack = Controls.Stack
            .WithWidth("100%")
            .WithView(editor);

        // Only show Done button when toggleable
        if (isToggleable)
        {
            stack = stack.WithView(Controls.Stack
                .WithOrientation(Orientation.Horizontal)
                .WithStyle("margin-top: 12px;")
                .WithView(Controls.Button(host.Localize("common.done"))
                    .WithAppearance(Appearance.Accent)
                    .WithClickAction(ctx =>
                    {
                        ctx.Host.UpdateData(editStateId, false);
                        return Task.CompletedTask;
                    })));
        }

        return stack;
    }

    private static IReadOnlyCollection<Option> ConvertOptionsForToggle(object options)
    {
        if (options is string[] strings)
            return strings.Select(s => (Option)new Option<string>(s, s)).ToArray();
        if (options is IEnumerable<Option> opts)
            return opts.ToArray();
        return Array.Empty<Option>();
    }

    /// <summary>
    /// The enum behind a property type, nullable-unwrapped, when it should render as a picker; else
    /// <c>null</c>. A <c>[Flags]</c> enum is a bit SET, not a closed list of one value, so a
    /// single-select would be wrong for it — it keeps whatever the caller renders otherwise.
    /// </summary>
    private static Type? PickableEnumType(Type propType)
    {
        var t = Nullable.GetUnderlyingType(propType) ?? propType;
        return t.IsEnum && !t.IsDefined(typeof(FlagsAttribute), inherit: false) ? t : null;
    }

    /// <summary>
    /// True when a property type's JSON form is an OBJECT of its own members — a record, class or struct
    /// (nullable-unwrapped) — so the generated edit form must not bind it to a string-typed free-text
    /// box (#8831). False for: framework types (<c>string</c>, the numeric and date/time types,
    /// <c>Guid</c>, <c>Uri</c>, <c>object</c>, <c>JsonElement</c>, <c>JsonNode</c> …), enums, and any
    /// type that declares its own <c>[JsonConverter]</c> — their serialised form is not its
    /// members, so they keep whatever control the caller renders for them today. An
    /// interface-typed property keeps it too: the declared type does not tell the shape of its value.
    /// </summary>
    private static bool IsObjectValued(Type propType)
    {
        var t = Nullable.GetUnderlyingType(propType) ?? propType;
        var isFrameworkType = t.Namespace is { } ns
                              && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal));
        if (isFrameworkType
            || t.IsEnum
            || t.IsDefined(typeof(System.Text.Json.Serialization.JsonConverterAttribute), inherit: true))
            return false;
        return t.IsClass || t.IsValueType;
    }

    /// <summary>
    /// One <see cref="Option"/> per enum member (#4284). The ITEM is the member's WIRE name — what
    /// <c>EnumMemberJsonStringEnumConverter</c> writes for it, i.e. <c>[EnumMember(Value = …)]</c>
    /// when declared, else the C# name — so the select binds to exactly the string the property
    /// serializes to. The TEXT is the member's label through the same <c>[Display]</c> /
    /// <c>[Translation]</c> / <c>[Description]</c> seam the field caption uses, so members read
    /// localized rather than as raw identifiers, falling back to the name word-split.
    /// </summary>
    private static IReadOnlyCollection<Option> ConvertEnumToOptions(Type enumType, string? locale)
        => enumType.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (Option)new Option<string>(
                f.GetCustomAttribute<EnumMemberAttribute>()?.Value ?? f.Name,
                f.GetCustomAttribute<DisplayAttribute>()?.Name
                ?? f.LocalizedDescription(locale)
                ?? f.Name.Wordify()))
            .ToArray();

    private static IReadOnlyCollection<Option> ConvertDimensionToOptionsForToggle(InstanceCollection instances, ITypeDefinition dimType)
    {
        var displayName = typeof(INamed).IsAssignableFrom(dimType.Type)
            ? (Func<object, string>)(x => ((INamed)x).DisplayName)
            : o => o.ToString()!;
        var keyType = dimType.GetKeyType();
        var optionType = typeof(Option<>).MakeGenericType(keyType);

        return instances.Instances
            .Select(kvp => (Option)Activator.CreateInstance(optionType, kvp.Key, displayName(kvp.Value))!)
            .ToArray();
    }

    #endregion
}
