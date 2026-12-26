using System;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.PluginCatalog;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// Whoever sees a bundle read END — in an error or completed — finds its spool file already gone.
/// <c>Observable.Using</c> alone passes the end on first and closes the file after it, so a caller that looked at once
/// could still find the file, and <c>ADamagedArchive_LandsNothing_AndLeavesNoSpool</c> failed now and then.
/// </summary>
public sealed class ASpooledBundleIsReleasedBeforeItsOutcomeTest : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "mw-spool-" + Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    private int SpoolFiles => Directory.EnumerateFiles(directory).Count();

    private SpooledBundle Archive()
    {
        var archive = SpooledBundle.Create(directory, ex => throw ex);
        SpoolFiles.Should().Be(1, "precondition: the archive is a file in the spool directory");
        return archive;
    }

    [Fact]
    public void AFailedRead_HasReleasedTheFile_WhenTheErrorArrives()
    {
        int? atError = null;
        using var _ = Archive().Reading(_ => Observable.Throw<Unit>(new InvalidDataException("damaged")))
            .Subscribe(_ => { }, _ => atError = SpoolFiles);
        atError.Should().Be(0);
    }

    [Fact]
    public void ACompletedRead_KeepsTheFileForItsValues_AndHasReleasedItWhenItCompletes()
    {
        int? atValue = null, atEnd = null;
        using var _ = Archive().Reading(a => Observable.Return(a.Length))
            .Subscribe(_ => atValue = SpoolFiles, () => atEnd = SpoolFiles);
        atValue.Should().Be(1, "a value may still be read from the archive");
        atEnd.Should().Be(0);
    }

    [Fact]
    public void AnAbandonedRead_ReleasesTheFile()
    {
        var reading = Archive().Reading(_ => Observable.Never<Unit>()).Subscribe();
        SpoolFiles.Should().Be(1);
        reading.Dispose();
        SpoolFiles.Should().Be(0);
    }
}
