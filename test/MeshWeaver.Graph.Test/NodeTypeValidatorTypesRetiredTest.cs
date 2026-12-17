using System;
using System.Linq;
using System.Reactive.Linq;
using System.Reflection;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using Xunit;

namespace MeshWeaver.Graph.Test;

/// <summary>
/// Pins the retirement of <see cref="NodeTypeConfiguration"/>'s validator surface (MeshWeaver#8932).
///
/// <para><b>What went wrong.</b> <c>ValidatorTypes</c> and both <c>WithValidator</c> overloads were
/// declared and documented as "these validators run in addition to the globally registered ones", but no
/// create/update/delete route ever read the list: every route resolves validators from DI
/// (<c>GetServices&lt;INodeValidator&gt;()</c>). A per-NodeType validator added there was silently ignored,
/// and a node it should have refused was stored.</para>
///
/// <para><b>What is pinned.</b> The members stay — <see cref="NodeTypeConfiguration"/> is reachable from
/// runtime-compiled cells, so a public symbol is retired as a WARNING, never deleted and never
/// <c>error: true</c> — but each one now says, at every call site, that it does nothing. The forwarders
/// keep their old shape and still record what they are given, so code compiled against them keeps
/// compiling and behaving as before.</para>
/// </summary>
public class NodeTypeValidatorTypesRetiredTest
{
    /// <summary>
    /// Every retired member carries a non-error <see cref="ObsoleteAttribute"/> that names the issue and the
    /// DI route that does run.
    /// </summary>
    [Fact]
    public void EveryValidatorMemberIsObsoleteAsAWarningNamingTheDiRoute()
    {
        var type = typeof(NodeTypeConfiguration);
        MemberInfo[] members =
        [
            type.GetProperty("ValidatorTypes")!,
            .. type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name == "WithValidator"),
        ];

        members.Should().HaveCount(3, "the property and both WithValidator overloads are the retired surface");
        foreach (var member in members)
        {
            var obsolete = member.GetCustomAttribute<ObsoleteAttribute>();
            obsolete.Should().NotBeNull($"{member.Name} is never read and must say so at its call sites");
            obsolete!.IsError.Should().BeFalse(
                $"{member.Name} may be called from a runtime-compiled cell; an error would break it");
            obsolete.Message.Should().Contain("#8932").And.Contain("INodeValidator");
        }
    }

    /// <summary>
    /// The forwarders keep their shape: both overloads still append, and the Type overload still refuses a
    /// type that is not a validator.
    /// </summary>
    [Fact]
    public void TheForwardersKeepTheirShape()
    {
        var config = new NodeTypeConfiguration
        {
            NodeType = "RetiredValidatorProbe",
            DataType = typeof(object),
            HubConfiguration = c => c,
        };

#pragma warning disable CS0618 // exercising the retired surface is the point of this test
        var withBoth = config.WithValidator<RefuseEverything>().WithValidator(typeof(RefuseEverything));
        withBoth.ValidatorTypes.Should().Equal(typeof(RefuseEverything), typeof(RefuseEverything));

        Assert.Throws<ArgumentException>(() => config.WithValidator(typeof(string)));
#pragma warning restore CS0618
    }

    private sealed class RefuseEverything : INodeValidator
    {
        public IObservable<NodeValidationResult> Validate(NodeValidationContext context)
            => Observable.Return(NodeValidationResult.Invalid("refused"));

        public System.Collections.Generic.IReadOnlyCollection<NodeOperation> SupportedOperations => [];
    }
}
