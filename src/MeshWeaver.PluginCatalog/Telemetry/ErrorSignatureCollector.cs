using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.PluginCatalog;

/// <summary>
/// The in-process error ledger behind instance error telemetry (<c>Doc/Architecture/InstanceTelemetry</c>):
/// every <c>Error</c>/<c>Critical</c> log record this process emits is folded into ONE entry per
/// SIGNATURE — category + event id + message template + exception type + top frame — with a count
/// and first/last seen. The <see cref="ErrorSignatureLoggerProvider"/> feeds it from the logging
/// pipeline; the <see cref="InstanceErrorReporter"/> drains what is NEW or ESCALATED into a digest.
///
/// <para>Bounded: at most <see cref="Capacity"/> distinct signatures. When full, the oldest entry that
/// has ALREADY BEEN REPORTED is evicted to make room; when every entry is still unreported the new
/// signature is dropped and counted in <see cref="Dropped"/> — a flood of distinct new errors is
/// itself the finding, and the count says so. Lock-free: a logger must never block on its sink.</para>
///
/// <para>Holds no log line. The template is the <c>{OriginalFormat}</c> of the structured log call
/// (placeholders, no values); a formatted message with no template is WITHHELD
/// (<see cref="ErrorSignatureLoggerProvider.WithheldTemplate"/>) and only its value-free shape is
/// hashed into the signature, so nothing here can carry a value, a secret or a person's name — see
/// <see cref="ErrorSignatureLoggerProvider"/>.</para>
/// </summary>
public sealed class ErrorSignatureCollector
{
    /// <summary>Default <see cref="Capacity"/>.</summary>
    public const int DefaultCapacity = 200;

    private readonly ConcurrentDictionary<string, SignatureEntry> entries = new(StringComparer.Ordinal);
    private long dropped;
    // Admission is a CAS on this counter, never a read of entries.Count: two loggers racing past a
    // Count check would both insert and overshoot the bound. A slot is reserved before TryAdd and
    // released when the add lost to a concurrent insert of the same signature or an entry is evicted.
    private int held;

    /// <summary>Creates a collector holding at most <paramref name="capacity"/> signatures.</summary>
    public ErrorSignatureCollector(int capacity = DefaultCapacity)
    {
        Capacity = capacity < 1 ? 1 : capacity;
    }

    /// <summary>The most distinct signatures kept at once.</summary>
    public int Capacity { get; }

    /// <summary>Distinct signatures currently held.</summary>
    public int Count => entries.Count;

    /// <summary>Records that arrived while the ledger was full of unreported signatures and were dropped.</summary>
    public long Dropped => Interlocked.Read(ref dropped);

    /// <summary>One held signature.</summary>
    /// <param name="ReportedCount">The <see cref="Count"/> at the last ACCEPTED digest, 0 when never reported.
    /// What <see cref="ErrorSignatureCollector.Pending"/> compares against.</param>
    public sealed record SignatureEntry(
        string Signature,
        string Category,
        int EventId,
        LogLevel Level,
        string Template,
        string? ExceptionType,
        string? TopFrame,
        long Count,
        DateTimeOffset FirstSeen,
        DateTimeOffset LastSeen,
        long ReportedCount)
    {
        /// <summary>True when this entry owes the registry a digest line: never reported, or the
        /// count has since doubled, or grown by a hundred — whichever comes first.</summary>
        public bool IsPending =>
            ReportedCount == 0 || Count >= ReportedCount * 2 || Count >= ReportedCount + 100;

        /// <summary>The exception's value-free code (a SQLSTATE), when it carried one — part of the
        /// signature, so two codes at one site are two signatures (MeshWeaver#9678).</summary>
        public string? ExceptionCode { get; init; }

        /// <summary>The wire shape of this entry.</summary>
        public ErrorSignature ToWire() => new(
            Signature, Category, EventId, Level.ToString(), Template, ExceptionType, TopFrame, Count, FirstSeen, LastSeen)
        {
            ExceptionCode = ExceptionCode
        };
    }

    /// <summary>
    /// The stable key of a signature: 16 hex characters of a SHA-256 over the five identity fields.
    /// The registry dedupes on it per instance, so it must be deterministic across processes and
    /// restarts — which is why it hashes the TEMPLATE and not the message.
    /// </summary>
    public static string ComputeSignature(string category, int eventId, string template, string? exceptionType, string? topFrame)
        => ComputeSignature(category, eventId, template, exceptionType, topFrame, exceptionCode: null);

    /// <summary>
    /// <see cref="ComputeSignature(string, int, string, string?, string?)"/> with the exception's
    /// value-free code joined in. A <c>null</c> code hashes EXACTLY as the five-field form, so every
    /// signature that carries no code keeps the key it always had; a code makes a distinct signature
    /// (a <c>57P01</c> restart and a <c>42883</c> query defect at one site are two findings — #9678).
    /// </summary>
    public static string ComputeSignature(string category, int eventId, string template, string? exceptionType, string? topFrame,
        string? exceptionCode)
    {
        var material = string.Join('\n', category, eventId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            template, exceptionType ?? "", topFrame ?? "");
        if (exceptionCode is not null)
            material += "\ncode:" + exceptionCode;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)))[..16].ToLowerInvariant();
    }

    /// <summary>Folds one error record into the ledger. Never throws, never blocks.</summary>
    /// <param name="localShape">For a record whose text is withheld: the value-free shape that tells
    /// this site apart from the next. Hashed into the signature, never stored and never shipped.</param>
    /// <param name="exceptionCode">The exception's value-free code (a SQLSTATE); anything not
    /// <see cref="ErrorDigestPayloads.WellFormedCode"/> is dropped.</param>
    public void Record(string category, int eventId, LogLevel level, string template, string? exceptionType, string? topFrame, DateTimeOffset at,
        string? localShape = null, string? exceptionCode = null)
        => Record(ErrorRecordIdentity.Of(category, eventId, template, exceptionType, topFrame, localShape, exceptionCode), eventId, level, at);

    /// <summary>Folds one identified error record into the ledger. Never throws, never blocks.</summary>
    internal void Record(ErrorRecordIdentity identity, int eventId, LogLevel level, DateTimeOffset at)
    {
        var (signature, boundedCategory, boundedTemplate, boundedException, boundedFrame, code) = identity;

        while (true)
        {
            if (entries.TryGetValue(signature, out var existing))
            {
                var next = existing with
                {
                    Count = existing.Count + 1,
                    LastSeen = at > existing.LastSeen ? at : existing.LastSeen,
                    Level = level > existing.Level ? level : existing.Level,
                };
                if (entries.TryUpdate(signature, next, existing))
                    return;
                continue; // lost the CAS to a concurrent record — re-read and fold again
            }

            if (!TryReserveSlot())
            {
                Interlocked.Increment(ref dropped);
                return;
            }

            var fresh = new SignatureEntry(signature, boundedCategory, eventId, level, boundedTemplate,
                boundedException, boundedFrame, 1, at, at, 0) { ExceptionCode = code };
            if (entries.TryAdd(signature, fresh))
                return;
            // a concurrent record added the same signature first — give the slot back, fold into it
            Interlocked.Decrement(ref held);
        }
    }

    /// <summary>The category an unclean end is reported under: the recorder that noticed it.</summary>
    public const string UncleanEndCategory = "MeshWeaver.Mesh.BootProgress";

    /// <summary>What an unclean end says, before the build. The signature hashes THIS, so a crash loop that
    /// spans two builds stays one signature.</summary>
    public const string UncleanEndTemplate = "A process of this instance ended without a clean shutdown";

    /// <summary>What is added when the container was at its memory limit. It names a cause, so it is a
    /// signature of its own; an end nothing explains keeps the one it always had.</summary>
    public const string UncleanEndAtMemoryLimit = ", while its container was at its memory limit";

    /// <summary>
    /// Enters what <c>BootProgress</c> found of the processes BEFORE this one (MeshWeaver#9928) — the one
    /// entry not folded from a log record, because the process it is about can no longer log. It carries
    /// the host's own count, so a crash loop is one signature with a count. Returns the signature.
    /// </summary>
    /// <param name="end">The unclean end.</param>
    public string RecordUncleanEnd(MeshWeaver.Mesh.UncleanEnd end)
    {
        var exceptionType = end.ExceptionType is null
            ? null
            : Clip(TelemetryRedaction.Mask(end.ExceptionType), ErrorDigestPayloads.MaxFieldLength);
        var said = end.Cause == MeshWeaver.Mesh.UncleanEndCauses.ContainerMemoryLimit
            ? UncleanEndTemplate + UncleanEndAtMemoryLimit
            : UncleanEndTemplate;
        var signature = ComputeSignature(UncleanEndCategory, 0, said, exceptionType, topFrame: null);
        var template = Clip(TelemetryRedaction.Mask($"{said} (build {end.Build})"), ErrorDigestPayloads.MaxTemplateLength);
        if (!TryReserveSlot())
            Interlocked.Increment(ref dropped);
        else if (!entries.TryAdd(signature, new SignatureEntry(signature, UncleanEndCategory, 0, LogLevel.Critical,
                     template, exceptionType, null, end.Count, end.FirstAt, end.LastAt, 0)))
            Interlocked.Decrement(ref held);
        return signature;
    }

    /// <summary>Atomically takes one of the <see cref="Capacity"/> slots, evicting a reported entry
    /// when none is free; false when every held entry is still unreported.</summary>
    private bool TryReserveSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref held);
            if (current >= Capacity)
            {
                if (!EvictOneReported())
                    return false;
                continue;
            }
            if (Interlocked.CompareExchange(ref held, current + 1, current) == current)
                return true;
        }
    }

    /// <summary>The entries that owe a digest line, most frequent first.</summary>
    public ImmutableList<ErrorSignature> Pending() =>
        entries.Values
            .Where(entry => entry.IsPending)
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.FirstSeen)
            .Select(entry => entry.ToWire())
            .ToImmutableList();

    /// <summary>Every held entry, for diagnostics.</summary>
    public ImmutableList<SignatureEntry> Snapshot() =>
        entries.Values.OrderByDescending(entry => entry.LastSeen).ToImmutableList();

    /// <summary>
    /// Marks the given signatures as reported at the count the digest carried, so they stop being
    /// pending until they escalate. Called only after the registry ACCEPTED the digest — a refused
    /// digest leaves everything pending for the next one.
    /// </summary>
    public void MarkReported(IEnumerable<ErrorSignature> accepted)
    {
        foreach (var signature in accepted)
        {
            while (entries.TryGetValue(signature.Signature, out var existing))
            {
                var reported = Math.Max(existing.ReportedCount, signature.Count);
                if (reported == existing.ReportedCount
                    || entries.TryUpdate(signature.Signature, existing with { ReportedCount = reported }, existing))
                    break;
            }
        }
    }

    private bool EvictOneReported()
    {
        var victim = entries.Values
            .Where(entry => entry.ReportedCount > 0 && !entry.IsPending)
            .OrderBy(entry => entry.LastSeen)
            .FirstOrDefault();
        if (victim is null || !entries.TryRemove(new KeyValuePair<string, SignatureEntry>(victim.Signature, victim)))
            return false;
        Interlocked.Decrement(ref held);
        return true;
    }

    internal static string Clip(string value, int max)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}

/// <summary>
/// The identity of ONE error record: its signature and the masked, bounded fields it is hashed over. The one
/// place both users of a signature get it from — the digest (<see cref="ErrorSignatureCollector"/>) and the
/// console line (<see cref="SignedConsoleFormatter"/>) — so the two can never disagree about a record.
/// </summary>
internal sealed record ErrorRecordIdentity(
    string Signature, string Category, string Template, string? ExceptionType, string? TopFrame, string? ExceptionCode)
{
    public static ErrorRecordIdentity Of(string category, int eventId, string template, string? exceptionType, string? topFrame,
        string? localShape, string? exceptionCode)
    {
        var code = ErrorDigestPayloads.WellFormedCode(exceptionCode);
        // MASK, then clip: clipping first could cut a quoted credential in half and leave the half
        // that no quote-aware pattern matches any more. Masked text is clipped safely.
        var boundedTemplate = Clip(TelemetryRedaction.Mask(template), ErrorDigestPayloads.MaxTemplateLength);
        var boundedCategory = Clip(TelemetryRedaction.Mask(category), ErrorDigestPayloads.MaxFieldLength);
        var boundedException = exceptionType is null ? null : Clip(TelemetryRedaction.Mask(exceptionType), ErrorDigestPayloads.MaxFieldLength);
        var boundedFrame = topFrame is null ? null : Clip(TelemetryRedaction.Mask(topFrame), ErrorDigestPayloads.MaxFieldLength);
        var hashedTemplate = localShape is null ? boundedTemplate : boundedTemplate + '\n' + localShape;
        return new(
            ErrorSignatureCollector.ComputeSignature(boundedCategory, eventId, hashedTemplate, boundedException, boundedFrame, code),
            boundedCategory, boundedTemplate, boundedException, boundedFrame, code);
    }

    private static string Clip(string value, int max) => ErrorSignatureCollector.Clip(value, max);
}
