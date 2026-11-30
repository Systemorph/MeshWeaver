using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🔴 <b>A NodeType compile failure is its SOURCE OWNER's, logged at Warning — owner decision
/// 2026-11-30.</b>
///
/// <para>The compile funnel logged every failure at <c>Error</c>, so the red-log watcher filed each
/// one as a public issue on the core repository under the logger's category
/// (<c>CompilationException in EmitPipeline.EmitCore</c>: #8662, #8658, #8529) — including a failure
/// whose source was a client's own space. The compiler was not faulty in any of them: one type's
/// <c>Source/</c> did not compile and that type parked. The owner of such a failure is the package's
/// repository or the space that authored the source.</para>
///
/// <para>These tests pin: the level is Warning for a package type AND for a space's own type; the
/// line carries the structured owner fields; the report text states the owner; and a space is never
/// named as an <c>OwningPackage</c>.</para>
/// </summary>
public class ACompileFailureIsTheSourceOwnersTest
{
    private static CompilationException Failure(string path) => new(
        path,
        $"Compilation failed for '{path}':\n"
        + "CS0246 Error (line 12): The type or namespace name 'Missing' could not be found");

    private static readonly ImmutableList<string> Queries = ImmutableList.Create("x/Source scope:descendants");
    private static readonly ImmutableList<string> Matched = ImmutableList.Create("x/Source/Areas");

    [Fact]
    public void APackageTypesFailure_IsAWarning_NamingThePackage()
    {
        var logger = new ScopeRecordingLogger();

        var level = CompileDiagnostics.ReportCompileFailure(
            logger, Failure("Edu/Exercise"), "Edu/Exercise", pendingRetirement: null,
            currentModuleVersion: "3.4.1", Queries, Matched);

        level.Should().Be(LogLevel.Warning);
        var line = logger.Records.Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning,
            "a package type that does not compile is its repository's defect (that repository's PR "
            + "gate compiles every NodeType), not core's — at Error it was filed on core");
        line.Message.Should().StartWith("Failed to compile assembly for node 'Edu/Exercise'.",
            "the first line is what the watcher's parser and every Loki query key on")
            .And.Contain("Owner: package 'Edu' (module 3.4.1)")
            .And.Contain("CS0246", "the compiler's verdict is still in the report");
        line.Scope.Should().Contain(new KeyValuePair<string, object?>("NodeTypePath", "Edu/Exercise"))
            .And.Contain(new KeyValuePair<string, object?>("CompileFailureOwner", CompileDiagnostics.PackageOwner))
            .And.Contain(new KeyValuePair<string, object?>("OwningPackage", "Edu"))
            .And.Contain(new KeyValuePair<string, object?>("OwningModuleVersion", "3.4.1"));
    }

    [Fact]
    public void ASpacesOwnTypesFailure_IsAWarning_AndNamesNoPackage()
    {
        var logger = new ScopeRecordingLogger();

        CompileDiagnostics.ReportCompileFailure(
            logger, Failure("globex/Analytics/Catalog"), "globex/Analytics/Catalog",
            pendingRetirement: null, currentModuleVersion: null, Queries, Matched);

        var line = logger.Records.Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning,
            "mesh-authored source in a space is the space owner's to fix and must never reach a public "
            + "ticket on the platform repository (#8658 was such a failure)");
        line.Message.Should().Contain("Owner: the space that authored this source");
        line.Scope.Should().Contain(new KeyValuePair<string, object?>("CompileFailureOwner", CompileDiagnostics.SpaceOwner))
            .And.Contain(new KeyValuePair<string, object?>("NodeTypePath", "globex/Analytics/Catalog"));
        line.Scope.Keys.Should().NotContain("OwningPackage",
            "a space is not a package; naming it as one would route it like one");
    }

    [Theory]
    [InlineData("Edu/Exercise", "1.0.0", "package", "Edu")]
    [InlineData("Edu/Exercise", null, "space", null)]
    [InlineData("Edu/Exercise", "", "space", null)]
    [InlineData("globex/Deep/Nested/Type", null, "space", null)]
    public void TheOwnerIsThePartitionRoot_OnlyWhenTheRootIsAVersionedPackage(
        string path, string? moduleVersion, string expectedKind, string? expectedPackage)
    {
        var owner = CompileDiagnostics.OwnerOf(path, moduleVersion);

        owner.Kind.Should().Be(expectedKind);
        owner.Package.Should().Be(expectedPackage,
            "CurrentModuleVersion is null for a mesh-authored type, so only a versioned root is a package");
    }

    /// <summary>Records each log call with the merged key/value pairs of the scopes open around it.</summary>
    private sealed class ScopeRecordingLogger : ILogger
    {
        private ImmutableList<IReadOnlyDictionary<string, object?>> scopes =
            ImmutableList<IReadOnlyDictionary<string, object?>>.Empty;

        private ImmutableList<(LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Scope)> records =
            ImmutableList<(LogLevel, string, IReadOnlyDictionary<string, object?>)>.Empty;

        public IReadOnlyList<(LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Scope)> Records => records;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull
        {
            var pairs = state is IEnumerable<KeyValuePair<string, object?>> kv
                ? kv.ToImmutableDictionary(p => p.Key, p => p.Value)
                : ImmutableDictionary<string, object?>.Empty;
            scopes = scopes.Add(pairs);
            return new Pop(this);
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var merged = scopes.SelectMany(s => s).GroupBy(p => p.Key)
                .ToImmutableDictionary(g => g.Key, g => g.Last().Value);
            records = records.Add((logLevel, formatter(state, exception), merged));
        }

        private sealed class Pop(ScopeRecordingLogger owner) : IDisposable
        {
            public void Dispose() => owner.scopes = owner.scopes.RemoveAt(owner.scopes.Count - 1);
        }
    }
}
