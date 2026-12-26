using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using MeshWeaver.Mesh;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MeshWeaver.Compiler.Pipeline.Test;

/// <summary>
/// What <see cref="IncompatibleModule.From"/> says about a module whose install threw. Only a load or
/// binding fault names something THIS build lacks. A module whose own registration threw was reported
/// as "requires 'MeshWeaver.AI.IHarness', which this build does not have" while the build had it: the
/// quoted name came from the container's refusal of a duplicate registration, and the report sent its
/// readers after a version gap that did not exist (MeshWeaver.Plugins#8728).
/// </summary>
public class ARefusedModuleNamesAMissingMemberOnlyWhenOneIsMissingTest
{
    private interface IProbeHarness;

    private sealed class ProbeHarness : IProbeHarness;

    /// <summary>The measured case, produced by the real container: a factory registration whose
    /// implementation type is the service type.</summary>
    [Fact]
    public void ARegistrationTheContainerRefuses_IsNotAMissingMember()
    {
        var refused = Assert.Throws<ArgumentException>(() => new ServiceCollection()
            .TryAddEnumerable(ServiceDescriptor.Singleton<IProbeHarness>(_ => new ProbeHarness())));
        refused.Message.Should().Contain("'", "the refusal quotes the service type, which is what was misread");

        var module = IncompatibleModule.From("/modules/Acme.Probe.dll", refused);

        module.MissingMember.Should().BeNull();
        module.Report().Should().Contain(nameof(ArgumentException)).And.Contain(refused.Message)
            .And.NotContain("which this build does not have")
            .And.NotContain("move BOTH halves together", "no version gap was measured");
    }

    /// <summary>A file the module could not find is not an assembly this build lacks.</summary>
    [Fact]
    public void AMissingDataFile_IsNotAMissingMember()
    {
        var module = IncompatibleModule.From("/modules/Acme.Probe.dll",
            new FileNotFoundException("Could not find file '/data/settings.json'.", "/data/settings.json"));

        module.MissingMember.Should().BeNull();
        module.Report().Should().Contain("/data/settings.json").And.NotContain("which this build does not have");
    }

    /// <summary>Every fault that does name something missing.</summary>
    public static IEnumerable<object[]> Missing() =>
    [
        [new MissingMethodException("Method not found: 'Void Acme.Thing..ctor(Int32)'."), "Void Acme.Thing..ctor(Int32)"],
        [new MissingFieldException("Field not found: 'Acme.Thing.Count'."), "Acme.Thing.Count"],
        [new TypeLoadException("Could not load type 'Acme.Gone' from assembly 'Acme'."), "Acme.Gone"],
        [new FileNotFoundException("Could not load file or assembly 'Acme.Base, Version=1.0.0.0'.", "Acme.Base, Version=1.0.0.0"), "Acme.Base, Version=1.0.0.0"],
        [new FileLoadException("Could not load file or assembly 'Acme.Base, Version=2.0.0.0'.", "Acme.Base, Version=2.0.0.0"), "Acme.Base, Version=2.0.0.0"],
        [new TargetInvocationException(new MissingMethodException("Method not found: 'Void Acme.Thing.Run()'.")), "Void Acme.Thing.Run()"],
        [new TypeInitializationException("Acme.Module", new TypeLoadException("Could not load type 'Acme.Gone'.")), "Acme.Gone"],
        [new ReflectionTypeLoadException([null], [new TypeLoadException("Could not load type 'Acme.Gone'.")]), "Acme.Gone"],
    ];

    /// <summary>The positive control: a load or binding fault, bare or wrapped, still names the member.</summary>
    [Theory]
    [MemberData(nameof(Missing))]
    public void ALoadOrBindingFault_NamesWhatThisBuildLacks(Exception fault, string member)
    {
        var module = IncompatibleModule.From("/modules/Acme.Probe.dll", fault);

        module.MissingMember.Should().Be(member);
        module.Report().Should().Contain($"It requires '{member}', which this build does not have")
            .And.Contain("move BOTH halves together");
    }
}
