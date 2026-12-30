using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reactive.Linq;
using System.Reflection;
using MeshWeaver.Fixture;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Orleans.Serialization.Configuration;
using Orleans.Serialization.TypeSystem;
using Xunit;

namespace MeshWeaver.Hosting.Orleans.Test;

/// <summary>
/// Makes a silo of a test cluster the PREVIOUS generation the way it differs on the wire: its serializer
/// does not have the invokables a later build added (#6189, #10454). One process cannot load two builds.
/// </summary>
internal static class PreviousGeneration
{
    /// <summary>
    /// Removes the invokables under <c>("inv", GrainReference, interface)</c> whose method alias
    /// <paramref name="lacks"/> selects, with every codec, copier and activator of them. (Leaving those
    /// registered with no alias makes the serializer refuse to start: it formats every registered type.)
    /// Asserts that exactly <paramref name="expected"/> were present: a strip that matched nothing would
    /// leave the "previous" silo current and every case vacuous.
    /// </summary>
    /// <param name="options">The silo's type manifest.</param>
    /// <param name="lacks">Selects by alias.</param>
    /// <param name="expected">How many invokables that is.</param>
    /// <param name="interfaces">The names of the grain interfaces.</param>
    public static void Strip(TypeManifestOptions options, Func<string, bool> lacks, int expected, params string[] interfaces)
    {
        var children = typeof(CompoundTypeAliasTree).GetField("_children", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("CompoundTypeAliasTree._children not found — the Orleans layout changed; re-derive the skew model.");
        Dictionary<object, CompoundTypeAliasTree> Of(CompoundTypeAliasTree node) =>
            (Dictionary<object, CompoundTypeAliasTree>?)children.GetValue(node)
            ?? throw new InvalidOperationException($"alias tree node '{node.Key}' has no children");

        var targets = Of(Of(Of(options.CompoundTypeAliases)["inv"])[typeof(GrainReference)])
            .Where(kv => kv.Key is Type t && interfaces.Contains(t.Name))
            .Select(kv => Of(kv.Value))
            .ToArray();
        targets.Should().HaveCount(interfaces.Length, "every named interface must be in the alias tree for the skew to be modelled");
        var invokables = ImmutableHashSet<Type>.Empty;
        foreach (var target in targets)
            foreach (var alias in target.Keys.OfType<string>().Where(lacks).ToArray())
            {
                invokables = invokables.Add(target[alias].Value
                    ?? throw new InvalidOperationException($"alias {alias} names no invokable type"));
                target.Remove(alias);
            }
        invokables.Should().HaveCount(expected, "each selected alias must exist exactly once to be stripped");

        bool Serves(Type registered) => registered.GetInterfaces()
            .Any(i => i.IsGenericType && i.GetGenericArguments().Any(invokables.Contains));
        var removed = 0;
        foreach (var set in new[] { options.Serializers, options.FieldCodecs, options.Copiers, options.Activators, options.Converters })
            removed += set.RemoveWhere(Serves);
        removed.Should().BeGreaterThanOrEqualTo(invokables.Count,
            "each stripped invokable has at least a codec — removing none means the skew was not applied");
    }
}

/// <summary>
/// Captures one log category at or above a level on the silo it is registered with — the
/// <c>Orleans.Runtime.Messaging.Connection</c> errors on the previous generation (the incident's log
/// site) and the <c>ClusterManifestProvider</c> fetch-failure warnings on the current one. An instance
/// owned by its cluster, never static.
/// </summary>
internal sealed class LogCapture(string category, LogLevel minimum) : ILoggerProvider
{
    private readonly ConcurrentQueue<string> lines = new();
    private readonly System.Reactive.Subjects.ReplaySubject<string> stream = new();

    public IReadOnlyCollection<string> Lines => lines.ToArray();
    public IObservable<string> Stream => stream.AsObservable();

    public ILogger CreateLogger(string categoryName) =>
        categoryName == category ? new Logger(this, minimum) : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public void Dispose() { }

    private void Add(string line)
    {
        lines.Enqueue(line);
        stream.OnNext(line);
    }

    private sealed class Logger(LogCapture owner, LogLevel minimum) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= minimum)
                owner.Add($"{formatter(state, exception)} | {exception?.GetType().Name}: {exception?.Message}");
        }
    }
}
