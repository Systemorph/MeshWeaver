using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Graph.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// 🔴 <b>Parking a NodeType after its compile failed is logged at Warning, not Error — Systemorph/MeshWeaver#8904.</b>
///
/// <para>The owner decision of 2026-11-30 (<c>ACompileFailureIsTheSourceOwnersTest</c>) moved the
/// compile-failure REPORT to Warning, because a failed compile is one type's own source and belongs
/// to its owner: the package's repository or the space that authored it. The PARKED line that
/// <see cref="NodeTypeCompileParkRegistry"/> writes milliseconds later was missed and stayed at
/// Error. That kept a core-grade telemetry signature alive for every space whose own source did not
/// compile, and triage filed it on the core repository.</para>
///
/// <para>The test drives the real registry on a real mesh hub: a deterministic failure parks the
/// type, the PARKED line is written once at Warning, and nothing on that path logs at Error or above.
/// A second failure of the same type refreshes the park without a second line. Negative control:
/// with the registry back on <c>LogError</c>, <see cref="AParkedTypesLine_IsAWarning_AndIsWrittenOnce"/>
/// fails.</para>
/// </summary>
public sealed class AParkedCompileFailureIsAWarningTest(ITestOutputHelper output) : MonolithMeshTestBase(output)
{
    private const string TypePath = "globex/Analytics/Catalog";

    private const string Error =
        "Compilation failed for 'globex/Analytics/Catalog':\n"
        + "CS0246 Error (line 12): The type or namespace name 'Missing' could not be found";

    [Fact]
    public void AParkedTypesLine_IsAWarning_AndIsWrittenOnce()
    {
        var registry = new NodeTypeCompileParkRegistry();
        var logger = new RecordingLogger();

        registry.OnCompileFailed(Mesh, TypePath, Error, deterministic: true,
            recipientUserId: null, sources: null, logger);

        registry.IsParked(TypePath).Should().BeTrue("a deterministic compile failure parks the type");
        var parked = logger.Records.Where(r => r.Message.Contains("PARKED after compile failure")).ToList();
        parked.Should().ContainSingle("parking writes exactly one line");
        parked[0].Level.Should().Be(LogLevel.Warning,
            "a parked type is its source owner's to fix, never the platform's — at Error it was filed on "
            + "the core repository as a platform defect (#8904)");
        parked[0].Message.Should().Contain(TypePath).And.Contain("CS0246",
            "the line still names the type and carries the compiler's verdict");

        registry.OnCompileFailed(Mesh, TypePath, Error, deterministic: true,
            recipientUserId: null, sources: null, logger);
        logger.Records.Count(r => r.Message.Contains("PARKED after compile failure")).Should().Be(1,
            "a re-failure of a parked type refreshes the park; it never writes the line again");

        logger.Records.Where(r => r.Level >= LogLevel.Error).Should().BeEmpty(
            "nothing on the park path is incident-grade for the platform");
    }

    private sealed class RecordingLogger : ILogger
    {
        private ImmutableList<(LogLevel Level, string Message)> records =
            ImmutableList<(LogLevel Level, string Message)>.Empty;

        public IReadOnlyList<(LogLevel Level, string Message)> Records => records;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => Scope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            ImmutableInterlocked.Update(ref records, r => r.Add((logLevel, formatter(state, exception))));

        private sealed class Scope : IDisposable
        {
            public static readonly Scope Instance = new();
            public void Dispose() { }
        }
    }
}
