using System.Collections;
using MeshWeaver.Mesh;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MeshWeaver.PluginTester;

/// <summary>
/// 🚨 <b>The gate serves the type set its IMAGE serves</b> (MeshWeaver#9313).
///
/// <para><b>The defect this closes.</b> The combo gate runs this tester inside the candidate
/// image. The control image declares <see cref="ClosedTypeSet.ConfigKey"/><c>=true</c> as a
/// container environment variable (<c>Mesh__ClosedTypeSet=true</c>): the property travels with the
/// image, not with a record. The tester built its mesh on a bare <c>ConfigurationBuilder</c>, so it
/// never saw that variable and gated a CLOSED image as an OPEN mesh. Two things then went wrong on
/// every control-slot run:</para>
/// <list type="bullet">
///   <item>The installer withholds a package's NodeType rows only on a closed set
///     (<c>ClosedTypeSetPackageRows</c>, #6627). On the open gate mesh it wrote them, met the
///     control image's code-registered types at the same paths (<c>Store/Plugin</c>,
///     <c>Feedback/Feedback</c>, …) and REFUSED seven installs as a static/durable collision. The
///     live control instance installs the same packages and withholds those rows instead.</item>
///   <item>Every in-mesh NodeType was compiled, rendered and tested as though control served it.
///     A closed mesh serves none of them, so the verdict judged types the instance never runs.</item>
/// </list>
///
/// <para>Read ONCE, at the console boundary, from the process environment the image gave the
/// container — and only this one key: the gate does not import the image's whole configuration.
/// The parse IS the platform's: the value is handed to
/// <see cref="ClosedTypeSetExtensions.IsClosedTypeSet"/> through a one-key configuration, so the gate
/// and the instance cannot disagree about a value (an absent or unparsable one is OPEN on both).</para>
/// </summary>
public static class GateClosedTypeSet
{
    /// <summary>The environment-variable form of <see cref="ClosedTypeSet.ConfigKey"/>.</summary>
    public const string EnvironmentVariable = "Mesh__ClosedTypeSet";

    /// <summary>
    /// Whether <paramref name="environment"/> closes the type set. Names compare case-insensitively,
    /// as configuration's do; a name present twice modulo case resolves last-wins. The value is
    /// judged by the platform's own <see cref="ClosedTypeSetExtensions.IsClosedTypeSet"/>.
    /// </summary>
    /// <param name="environment">The process environment as name/value pairs.</param>
    public static bool FromEnvironment(IEnumerable<KeyValuePair<string, string?>> environment)
    {
        string? value = null;
        foreach (var (name, v) in environment)
            if (string.Equals(name, EnvironmentVariable, StringComparison.OrdinalIgnoreCase))
                value = v;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(ClosedTypeSet.ConfigKey, value)])
            .Build();
        using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .BuildServiceProvider();
        return services.IsClosedTypeSet();
    }

    /// <summary><see cref="FromEnvironment"/> over this process's environment.</summary>
    public static bool FromProcessEnvironment() =>
        FromEnvironment(Environment.GetEnvironmentVariables()
            .Cast<DictionaryEntry>()
            .Select(e => new KeyValuePair<string, string?>((string)e.Key, e.Value as string)));

    /// <summary>The run-log line, printed whether the set is closed or not.</summary>
    /// <param name="closed">Whether the set is closed.</param>
    public static string Describe(bool closed) => closed
        ? $"closed type set: ON — the image declares {EnvironmentVariable}=true, so this gate serves "
          + "only the NodeTypes the image registers in code, withholds packages' NodeType rows as the "
          + "instance does, and reports an in-mesh NodeType as not served (MeshWeaver#9313)"
        : "closed type set: off — in-mesh NodeTypes are compiled, rendered and tested";

    /// <summary>
    /// The verdict for a package NodeType on a closed type set: every check SKIPPED, with the reason
    /// in <see cref="NodeTypeResult.CompileDetail"/>. Skipped, not Failed: nothing about the type is
    /// wrong — this image never activates a database type definition. Not Passed either: nothing
    /// about the type was judged. A type the image registers in code is the image's own, verified
    /// by the image's build; this gate judges the installed content against it.
    /// </summary>
    /// <param name="result">The result so far.</param>
    /// <param name="registeredInCode">Whether the image registers a type at this path in code.</param>
    public static NodeTypeResult NotServed(NodeTypeResult result, bool registeredInCode) => result with
    {
        Compile = CheckOutcome.Skipped,
        Render = CheckOutcome.Skipped,
        Tests = CheckOutcome.Skipped,
        CompileDetail = registeredInCode
            ? $"registered in code by the image ({ClosedTypeSet.ConfigKey}=true): the package's row "
              + "is withheld and the image's own type serves this path — not judged by the combo"
            : $"not served on this image: {ClosedTypeSet.RefusalFor(result.Path)}",
    };
}
