using System.Linq;
using MeshWeaver.Fixture;
using MeshWeaver.Graph;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// An instance's error digest names the cause and the package digest of a refused compile
/// (MeshWeaver#9037), never the path or the reason text. The watcher's own record is asserted end to end in
/// <c>UntrackedModuleContentNeverCompilesHereTest</c>.
/// </summary>
public class ACompileRefusalReportNamesItsCauseTest
{
    private const string Template = "Compile watcher: {HubPath} is refused by {Key}. {Reason}";
    private readonly ErrorSignatureCollector collector = new();

    private void Refuse(string? eventName, string path) =>
        new ErrorSignatureLoggerProvider(collector).CreateLogger("Watcher")
            .LogError(new EventId(0, eventName), Template, path, "Key", "reason QXZW");

    [Fact]
    public void OnePackageAndCause_IsOneSignature_AndNoValueLeaves()
    {
        var parked = CompileRefusalReport.EventNameOf(CompileRefusalReport.NoBundleForThisBuild, "Globex");
        Refuse(parked, "Globex/First");
        Refuse(parked, "Globex/Second");
        Refuse(CompileRefusalReport.EventNameOf(CompileRefusalReport.NoInstallRecord, "Globex"), "Globex/First");
        Refuse(CompileRefusalReport.EventNameOf(CompileRefusalReport.NoBundleForThisBuild, "Fabrikam"), "Fabrikam/First");

        var pending = collector.Pending();
        pending.Should().HaveCount(3);
        pending.Should().ContainSingle(s => s.Count == 2).Which.Template.Should().Be(
            $"Compile watcher: a type of package#{CompileRefusalReport.DigestOf("globex")} is refused by {{Key}}. Cause: no-bundle-for-this-build");
        pending.Select(s => s.Template).Should().NotContain(t =>
            t.Contains("Globex") || t.Contains("Fabrikam") || t.Contains("First") || t.Contains("QXZW"));
    }

    /// <summary>The digest is the one the documentation's shell line prints.</summary>
    [Fact]
    public void TheDigest_IsTheDocumentedOne() =>
        CompileRefusalReport.DigestOf("Feedback").Should().Be("59bda3f8");

    [Theory]
    [InlineData(null)]
    [InlineData("MeshWeaver.CompileRefusal:")]
    [InlineData("MeshWeaver.CompileRefusal:no-install-record")]
    [InlineData("MeshWeaver.CompileRefusal:no-install-record:Globex")]
    [InlineData("MeshWeaver.CompileRefusal:some other text:1f3a5b7c")]
    [InlineData("MeshWeaver.CompileRefusal:no-install-record:1f3a5b7c:more")]
    public void AnyOtherEventName_KeepsTheTemplate(string? eventName)
    {
        Refuse(eventName, "Globex/First");
        collector.Pending().Should().ContainSingle().Which.Template.Should().Be(Template);
    }
}
