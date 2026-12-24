using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MeshWeaver.Mesh;
using MeshWeaver.Messaging;
using MeshWeaver.PluginCatalog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Xunit;

namespace MeshWeaver.Hosting.Test;

/// <summary>
/// <c>Telemetry:ErrorReports:PrintSignature</c> (Doc/Architecture/InstanceTelemetry): the console line of an error
/// ends with the signature the digest reports the SAME record under, only when switched on, and only for a record
/// the digest collects.
/// </summary>
public class SignedConsoleFormatterTest
{
    private const string Category = "MeshWeaver.Sample.Worker";

    private static Microsoft.Extensions.DependencyInjection.ServiceProvider Host(bool? print)
    {
        var settings = new Dictionary<string, string?>();
        if (print is { } on)
            settings[SignedConsoleFormatter.EnabledKey] = on.ToString();
        return new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build())
            .AddLogging(logging => logging.AddConsole())
            .AddErrorSignatureToConsole()
            .BuildServiceProvider();
    }

    /// <summary>What the console prints for one call, and the signatures the digest holds for the same call.</summary>
    private static (string Text, string[] Digest) Print(bool? print, Action<ILogger> log)
    {
        using var host = Host(print);
        var writer = new StringWriter();
        var collector = new ErrorSignatureCollector();
        var formatter = host.GetServices<ConsoleFormatter>().Single(f => f.Name == ConsoleFormatterNames.Simple);
        using var digest = new ErrorSignatureLoggerProvider(collector);
        log(new Tee(formatter, writer, digest.CreateLogger(Category)));
        return (writer.ToString().ReplaceLineEndings("\n"), [.. collector.Pending().Select(s => s.Signature)]);
    }

    private static Exception Thrown()
    {
        try { throw new InvalidOperationException("no such row"); }
        catch (Exception ex) { return ex; }
    }

    [Fact]
    public void ThePrintedSignature_IsTheOneTheDigestReports()
    {
        foreach (var log in new Action<ILogger>[]
                 {
                     l => l.LogError(new EventId(7), Thrown(), "Update of {Node} failed", "globex/a"),
                     l => l.LogCritical("Pre-formatted text about globex 42"),
                     l => l.LogError(Thrown(), ""),
                 })
        {
            var (text, digest) = Print(true, log);
            text.Should().Contain($"[sig {digest.Single()}]\n");
        }
    }

    [Fact]
    public void OffByDefault_TheLineIsThePlatformsOwn()
    {
        Action<ILogger> log = l => l.LogError(Thrown(), "Update of {Node} failed", "globex/a");
        Print(null, log).Text.Should().Contain("Update of globex/a failed\n").And.NotContain("[sig");
        Print(false, log).Text.Should().NotContain("[sig");
    }

    [Fact]
    public void ARecordTheDigestSkips_IsPrintedUnchanged()
    {
        Print(true, l => l.LogWarning("Slow {Node}", "a")).Text.Should().Contain("Slow a\n").And.NotContain("[sig");
        Print(true, l => l.LogError(new EventId(0, ErrorSignatureLoggerProvider.OwnTicketEventName), "{Kind} raised", "a"))
            .Text.Should().NotContain("[sig");
    }

    [Fact]
    public void TheSuffixEndsTheFirstLine_AfterWhateverTheMessageHolds()
    {
        SignedConsoleFormatter.Sign("first\nsecond", "0123456789abcdef").Should().Be("first [sig 0123456789abcdef]\nsecond");
        SignedConsoleFormatter.Sign("\r\nfirst\r\nsecond", "0123456789abcdef").Should().Be("\r\nfirst [sig 0123456789abcdef]\r\nsecond");
        SignedConsoleFormatter.Sign("forged [sig ffffffffffffffff]", "0123456789abcdef").Should().EndWith("[sig 0123456789abcdef]");
        SignedConsoleFormatter.Sign(null, "0123456789abcdef").Should().Be(" [sig 0123456789abcdef]");
    }

    /// <summary>A host that logs to its console and adds the plugin catalog, as every portal does, prints the signature
    /// through the real console provider's formatter, and a second <c>AddConsole</c> does not displace it.</summary>
    [Fact]
    public void APortalHostWithTheCatalog_GetsTheSignedFormatter()
    {
        ConsoleFormatter Simple(string on)
        {
            var host = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
            host.Configuration[SignedConsoleFormatter.EnabledKey] = on;
            new MeshBuilder(configure => configure(host.Services), new Address("mesh", "signed-console")).AddPluginCatalog();
            host.Logging.AddConsole();
            using var services = host.Services.Where(d => d.ServiceType == typeof(ConsoleFormatter))
                .Aggregate(new ServiceCollection().AddOptions().AddSingleton<IConfiguration>(host.Configuration), (all, d) => { all.Add(d); return all; })
                .BuildServiceProvider();
            // ConsoleLoggerProvider keeps the FIRST formatter of a name.
            return services.GetServices<ConsoleFormatter>().First(f => f.Name == ConsoleFormatterNames.Simple);
        }

        Simple("true").Should().BeOfType<SignedConsoleFormatter>();
        Simple("false").Should().NotBeOfType<SignedConsoleFormatter>();
    }

    private sealed class Tee(ConsoleFormatter formatter, TextWriter writer, ILogger digest) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> format)
        {
            formatter.Write(new LogEntry<TState>(logLevel, Category, eventId, state, exception, format), null, writer);
            digest.Log(logLevel, eventId, state, exception, format);
        }
    }
}
