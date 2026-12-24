using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// The console's <c>simple</c> formatter with the record's ERROR SIGNATURE printed at the end of the message's
/// first line: <c>… failed [sig 0123456789abcdef]</c>. It is the signature the instance's error digest reports the
/// same record under (<see cref="ErrorRecordIdentity"/>), so a reader of the log and the registry hold ONE key for
/// one fault (<c>Doc/Architecture/InstanceTelemetry</c>).
///
/// <para>Off by default (<see cref="EnabledKey"/>): a log reader that does not know the suffix sees it as part of
/// the message, and a fingerprint that includes the message changes. The readers ship first. A record the digest
/// does not collect is printed unchanged, and so is one whose signature cannot be computed: a line is never lost
/// for its suffix.</para>
/// </summary>
internal sealed class SignedConsoleFormatter(ConsoleFormatter inner) : ConsoleFormatter(inner.Name), IDisposable
{
    /// <summary>The configuration key that turns the suffix on.</summary>
    public const string EnabledKey = "Telemetry:ErrorReports:PrintSignature";

    /// <inheritdoc />
    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        if (SignatureOf(logEntry) is not { } signature)
        {
            inner.Write(logEntry, scopeProvider, textWriter);
            return;
        }
        var format = logEntry.Formatter;
        inner.Write(
            new LogEntry<TState>(logEntry.LogLevel, logEntry.Category, logEntry.EventId, logEntry.State, logEntry.Exception,
                (state, exception) => Sign(format(state, exception), signature)),
            scopeProvider, textWriter);
    }

    /// <summary><paramref name="message"/> with the suffix at the end of its first line that is not blank: a
    /// reader takes that line as the message, and a length limit cuts it last.</summary>
    internal static string Sign(string? message, string signature)
    {
        var text = message ?? "";
        var start = 0;
        while (start < text.Length && char.IsWhiteSpace(text[start]))
            start++;
        var end = start == text.Length ? -1 : text.IndexOfAny(['\r', '\n'], start);
        var line = end < 0 ? text : text[..end];
        return $"{line.TrimEnd()} [sig {signature}]{(end < 0 ? "" : text[end..])}";
    }

    private static string? SignatureOf<TState>(in LogEntry<TState> entry)
    {
        try
        {
            return ErrorSignatureLoggerProvider
                .IdentityOf(entry.Category, entry.LogLevel, entry.EventId, entry.State, entry.Exception, entry.Formatter)?.Signature;
        }
        catch (Exception)
        {
            // As in the digest's tap: a throw here would fault the call that is reporting an error. The line is
            // printed without its suffix, which reads as "no signature", never as another one.
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose() => (inner as IDisposable)?.Dispose();
}

/// <summary>Registration of <see cref="SignedConsoleFormatter"/>.</summary>
internal static class SignedConsoleFormatterExtensions
{
    /// <summary>
    /// Wraps the host's <c>simple</c> console formatter, keeping its name, so no logging configuration changes.
    /// With <see cref="SignedConsoleFormatter.EnabledKey"/> off the host gets the platform's own formatter. A host without that formatter
    /// (no console logging) is left as it is.
    /// </summary>
    public static IServiceCollection AddErrorSignatureToConsole(this IServiceCollection services)
    {
        for (var i = 0; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType != typeof(ConsoleFormatter) || descriptor.IsKeyedService
                || descriptor.ImplementationType is not { Name: "SimpleConsoleFormatter" } implementation)
                continue;
            services[i] = ServiceDescriptor.Singleton<ConsoleFormatter>(sp =>
            {
                var simple = (ConsoleFormatter)ActivatorUtilities.CreateInstance(sp, implementation);
                return bool.TryParse(sp.GetService<IConfiguration>()?[SignedConsoleFormatter.EnabledKey], out var on) && on
                    ? new SignedConsoleFormatter(simple)
                    : simple;
            });
        }
        return services;
    }
}
