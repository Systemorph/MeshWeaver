using System;
using MeshWeaver.Hosting.Monolith.TestBase;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Diagnostics-only pin (Systemorph/MeshWeaver#8867): the sentence the OWNER_SHUTTING_DOWN_REENQUEUE and
/// LATE_SHUTTING_DOWN_REENQUEUE Warnings of <c>UpdateRemote</c> append names WHICH activation refused the
/// patch and WHICH local instance the teardown join would find - the two facts that tell "no local instance, so
/// the join answered at once" from "a local instance existed and routing still handed the re-ask to a disposing
/// activation". Nothing here changes behaviour.
/// </summary>
public class AShuttingDownRefusalNamesItsActivationAndTheLocalInstanceTest(ITestOutputHelper output)
    : MonolithMeshTestBase(output)
{
    private static string Refusal(Address owner, string detail) =>
        ShutdownNack.RejectingNow(owner, detail, "cannot process RawJson");

    [Fact(Timeout = 120_000)]
    public void WithNoLocalInstance_TheRefusingActivationIsNamedAndTheJoinHasNothingToWaitFor()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var text = Refusal(new Address("refusal-diag", "owner"), "RunLevel=DisposeHostedHubs, activation #006E1902");

        var described = ShuttingDownRefusalDiagnostics.Describe(text, localInstance: null);

        Assert.Contains("refusing activation: #006E1902", described);
        Assert.Contains("local instance of the address on the writing hub's host chain: none", described);
        Assert.Contains("the teardown join answers at once", described);
    }

    [Fact(Timeout = 120_000)]
    public void ALiveLocalInstanceThatIsTheRefuser_IsNamedAsTheRefuser()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var address = new Address("refusal-diag", Guid.NewGuid().ToString("N")[..8]);
        Mesh.GetHostedHub(address, c => c);
        var local = LocalTeardownJoin.LocalInstanceOf(Mesh, address);
        Assert.NotNull(local);
        var token = ShutdownNack.ActivationToken(local);
        var text = Refusal(address, $"RunLevel=DisposeHostedHubs, {ShutdownNack.FormatActivationTag(local)}");

        var described = ShuttingDownRefusalDiagnostics.Describe(text, local);

        Assert.Contains($"refusing activation: #{token}", described);
        Assert.Contains($"activation #{token} (it IS the refuser", described);
        Assert.Contains("RunLevel=", described);
    }

    [Fact(Timeout = 120_000)]
    public void ALiveLocalInstanceThatIsAnotherActivation_IsNamedAsNotTheRefuser()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var address = new Address("refusal-diag", Guid.NewGuid().ToString("N")[..8]);
        Mesh.GetHostedHub(address, c => c);
        var local = LocalTeardownJoin.LocalInstanceOf(Mesh, address);
        Assert.NotNull(local);
        var token = ShutdownNack.ActivationToken(local);
        var text = Refusal(address, "RunLevel=DisposeHostedHubs, activation #00000000");

        var described = ShuttingDownRefusalDiagnostics.Describe(text, local);

        Assert.Contains("refusing activation: #00000000", described);
        Assert.Contains($"activation #{token} (it is NOT the refuser", described);
    }

    [Fact(Timeout = 120_000)]
    public void ARefusalWithoutAnActivationTag_SaysSo()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var described = ShuttingDownRefusalDiagnostics.Describe("Hub x is shutting down. Rejecting now.", localInstance: null);

        Assert.Contains("the refusal carries no activation tag", described);
        Assert.Contains("none", described);
    }
}
