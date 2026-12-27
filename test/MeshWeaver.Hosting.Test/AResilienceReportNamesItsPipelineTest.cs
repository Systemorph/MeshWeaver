using System.Linq;
using System.Text.Json;
using MeshWeaver.Fixture;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// An instance's error digest names the pipeline of a resilience record (MeshWeaver#8990). Every caller of a
/// process shares Polly's one category and template, so the digest said that a pipeline had timed out and
/// never which.
/// </summary>
public class AResilienceReportNamesItsPipelineTest
{
    // Polly.Extensions' own templates, 8.6.5.
    private const string Event = "Resilience event occurred. EventName: '{EventName}', Source: '{PipelineName}/{PipelineInstance}/{StrategyName}', Operation Key: '{OperationKey}', Result: '{Result}'";
    private const string Attempt = "Execution attempt. Source: '{PipelineName}/{PipelineInstance}/{StrategyName}', Operation Key: '{OperationKey}', Result: '{Result}', Handled: '{Handled}', Attempt: '{Attempt}', Execution Time: {ExecutionTimeMs}ms";

    private readonly ErrorSignatureCollector collector = new();

    private ILogger Logger(string category = "Polly") => new ErrorSignatureLoggerProvider(collector).CreateLogger(category);

    [Fact]
    public void TwoPipelines_AreTwoSignatures_AndEachIsNamed()
    {
        Logger().LogError(Event, "OnTimeout", "-standard", "deployment-report", "Standard-TotalRequestTimeout", "GET /globex-QXZW", "reason QXZW");
        Logger().LogError(Event, "OnTimeout", "-standard", "self-update-handover", "Standard-TotalRequestTimeout", "", "");

        var pending = collector.Pending();
        pending.Should().HaveCount(2);
        pending.Select(s => s.Signature).Distinct().Should().HaveCount(2);
        pending.Should().ContainSingle(s => s.Template.StartsWith(
            "Resilience event occurred. EventName: 'OnTimeout', Source: '-standard/deployment-report/Standard-TotalRequestTimeout'"));
        pending.Should().ContainSingle(s => s.Template.Contains("'-standard/self-update-handover/Standard-TotalRequestTimeout'"));
        JsonSerializer.Serialize(pending.Select(s => s.Bounded()), ErrorDigestPayloads.Json).Should().NotContain("QXZW");
    }

    [Fact]
    public void AnAttemptAndTheUnnamedClient_AreNamedToo()
    {
        Logger().LogError(Attempt, "-standard", "(unnamed)", "Standard-Retry", "", "503", true, 3, 12.5);
        collector.Pending().Should().ContainSingle().Which.Template
            .Should().StartWith("Execution attempt. Source: '-standard/(unnamed)/Standard-Retry'").And.Contain("{Result}");
    }

    /// <summary>The HTTP clients this repository names are all reported by name (MeshWeaver#10361).</summary>
    [Theory]
    [InlineData(OciRegistryClient.DefaultHttpClientName)]
    [InlineData(InstanceRegistrationClient.HttpClientName)]
    [InlineData(InstanceRegistrationClient.BundleHttpClientName)]
    [InlineData(DeploymentReportService.HttpClientName)]
    public void EveryClientOfThePluginCatalog_IsNamed(string client)
    {
        Logger().LogError(Event, "OnTimeout", "-standard", client, "Standard-TotalRequestTimeout", "", "");
        collector.Pending().Should().ContainSingle().Which.Template
            .Should().Contain($"'-standard/{client}/Standard-TotalRequestTimeout'");
    }

    /// <summary>What is not shaped like a name in code stays a placeholder.</summary>
    [Theory]
    [InlineData("portal.example.com")]
    [InlineData("https://portal.example.com")]
    [InlineData("jane@example.com")]
    [InlineData("globex/report")]
    [InlineData("two words")]
    [InlineData("10.0.0.1:443")]
    [InlineData("6f1c2f2e-0000-4000-8000-000000000000")]
    [InlineData("af1c2f2e-0000-4000-8000-000000000000")]
    [InlineData("abcdef0123456789abcdef")]
    [InlineData("name\n")]
    [InlineData("")]
    public void AValueThatIsNoName_StaysAPlaceholder(string instance)
    {
        Logger().LogError(Event, "OnTimeout", "-standard", instance, "Standard-Retry", "", "");
        collector.Pending().Should().ContainSingle().Which.Template
            .Should().Contain("'-standard/{PipelineInstance}/Standard-Retry'");
    }

    /// <summary>Any other category keeps its template, even with the same placeholder.</summary>
    [Fact]
    public void AnotherCategory_KeepsItsTemplate()
    {
        Logger("Sample").LogError("Pipeline {PipelineName} failed", "deployment-report");
        var one = collector.Pending().Should().ContainSingle().Which;
        one.Template.Should().Be("Pipeline {PipelineName} failed");
        one.Signature.Should().Be(ErrorSignatureCollector.ComputeSignature("Sample", 0, one.Template, null, null));
    }
}
