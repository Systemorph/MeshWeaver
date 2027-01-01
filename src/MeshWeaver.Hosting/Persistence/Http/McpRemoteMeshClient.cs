using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Threading;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using MeshWeaver.Messaging;

namespace MeshWeaver.Hosting.Persistence.Http;

/// <summary>
/// Production <see cref="IRemoteMeshClient"/>: lazily opens an
/// <see cref="McpClient"/> against a remote MeshWeaver portal's <c>/mcp</c>
/// endpoint and forwards each call as a <c>CallToolAsync</c> on the standard
/// `get` / `create` / `update` / `delete` / `search` tools the
/// <c>McpMeshPlugin</c> already exposes.
///
/// <para>Auth is the receiving portal's <c>ApiTokenAuthenticationHandler</c>:
/// we send <c>Authorization: Bearer {remoteToken}</c> as an additional header on
/// every transport request.</para>
///
/// <para><b>Observable surface:</b> per the AsynchronousCalls.md convention every
/// public method returns <see cref="IObservable{T}"/>. The <see cref="McpClient"/>
/// SDK is Task-based, so each HTTP/MCP round-trip is bridged through the shared
/// <see cref="IIoPool"/> (the <c>Http</c> pool) — never a bare
/// <c>Observable.FromAsync</c> — so the remote wait runs off the calling hub
/// scheduler (the deadlock fix) and is bounded. See ControlledIoPooling.md.</para>
///
/// <para>The <see cref="McpClient"/> connect/handshake runs <b>exactly once</b>
/// via the <see cref="IIoPool"/> <i>promise-cache</i>: the first caller kicks the
/// connect off on the pool, every later caller composes off the same cached
/// <see cref="System.Reactive.Subjects.ReplaySubject{T}"/>-backed observable (<see cref="IoPoolExtensions.Run{T}"/>)
/// and replays the one connected client — the textbook replacement for a
/// <c>SemaphoreSlim(1,1)</c> connect gate. Disposed on <see cref="DisposeAsync"/>.
/// Reusable for the lifetime of one mirror operation.</para>
/// </summary>
public sealed partial class McpRemoteMeshClient : IRemoteMeshClient, IAsyncDisposable
{
    private readonly Uri _endpoint;
    private readonly string _remoteToken;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ILoggerFactory _loggerFactory;

    // Http I/O pool — every CallToolAsync leaf AND the one-shot connect handshake
    // route through it so the remote HTTP wait runs off the calling hub scheduler
    // (the deadlock fix) and is bounded. Falls back to the stateless unbounded pool
    // (still offloads) when constructed without a registry. See ControlledIoPooling.md.
    private readonly IIoPool _pool;

    // Promise-cache: the connect handshake observable, created lazily on the first
    // call and shared by every later caller. pool.Run(...) is eager + ReplaySubject-
    // backed (IoPoolExtensions.Run): it runs the connect ONCE on the Http pool and
    // replays the resulting client to all subscribers — so the connect happens
    // exactly once under concurrency with no SemaphoreSlim gate. The slot's Lazy
    // guards only the field assignment (a synchronous, never-awaited lazy init), so
    // pool.Run is never invoked twice; it never parks the action block.
    //
    // 🚨 PromiseSlot, not `_field ??= pool.Run(…)` under a lock: a ReplaySubject latches
    // OnError too, so the hand-rolled slot pinned ONE failed handshake — a portal
    // mid-restart, an expired token, a DNS blip — for the life of the process; the mirror
    // then never reconnected (#1369). The slot evicts a faulted promise, so the next call
    // dials again. It does NOT retry on its own.
    private readonly PromiseSlot<McpClient> _connect = new();

    /// <summary>The name this client introduces itself by, on the transport and in the MCP handshake.</summary>
    internal const string ClientName = "MeshWeaver Mirror";

    private static readonly string ClientVersion =
        typeof(McpRemoteMeshClient).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    /// <summary>
    /// Creates a remote-mesh client targeting a portal's MCP endpoint. The
    /// MCP connection is opened lazily on first use, not in the constructor.
    ///
    /// <para>Deliberately composes the <c>/mcp</c> COMPATIBILITY path, not the primary
    /// <c>/api/mcp</c>: this client dials REMOTE portals whose version is unknown, and
    /// <c>/mcp</c> is the alias every portal generation serves (the primary path exists only
    /// on portals carrying the <c>McpEndpointRoutes</c> alias). <c>/mcp</c> is permanent by
    /// contract — do not "modernize" this line.</para>
    /// </summary>
    /// <param name="remoteBaseUrl">Base URL of the remote MeshWeaver portal; <c>/mcp</c> is appended. Required.</param>
    /// <param name="remoteToken">API token sent as <c>Authorization: Bearer</c> on every request. Required.</param>
    /// <param name="jsonOptions">Serializer options used to (de)serialize nodes on the wire.</param>
    /// <param name="loggerFactory">Optional logger factory; a null factory is used when omitted.</param>
    /// <param name="pool">Optional Http I/O pool the connect handshake and every call route through; the unbounded pool is used when omitted.</param>
    public McpRemoteMeshClient(
        string remoteBaseUrl,
        string remoteToken,
        JsonSerializerOptions jsonOptions,
        ILoggerFactory? loggerFactory = null,
        IIoPool? pool = null)
    {
        if (string.IsNullOrWhiteSpace(remoteBaseUrl))
            throw new ArgumentException("Remote base URL is required.", nameof(remoteBaseUrl));
        if (string.IsNullOrWhiteSpace(remoteToken))
            throw new ArgumentException("Remote ApiToken is required.", nameof(remoteToken));

        _endpoint = new Uri(new Uri(remoteBaseUrl.TrimEnd('/') + "/"), "mcp");
        _remoteToken = remoteToken;
        _jsonOptions = jsonOptions;
        _loggerFactory = loggerFactory ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
        _pool = pool ?? IoPool.Unbounded;
    }

    /// <inheritdoc />
    public IObservable<MeshNode?> Get(string path) =>
        Get(path, text => JsonSerializer.Deserialize<MeshNode>(text, _jsonOptions));

    /// <inheritdoc />
    public IObservable<MeshNode?> GetWithRawContent(string path) =>
        Get(path, text =>
        {
            if (JsonSerializer.Deserialize<MeshNode>(text, _jsonOptions) is not { } node)
                return null;
            using var answer = JsonDocument.Parse(text);
            return answer.RootElement.EnumerateObject()
                .Where(p => string.Equals(p.Name, nameof(MeshNode.Content), StringComparison.OrdinalIgnoreCase)
                            && p.Value.ValueKind == JsonValueKind.Object)
                .Select(p => node with { Content = p.Value.Clone() })
                .FirstOrDefault(node);
        });

    private IObservable<MeshNode?> Get(string path, Func<string, MeshNode?> read) =>
        Connect().SelectMany(client =>
            _pool.Invoke(async ct =>
            {
                var result = await client.CallToolAsync(
                    "get",
                    new Dictionary<string, object?> { ["path"] = "@" + path }!,
                    progress: null, options: null, cancellationToken: ct).ConfigureAwait(false);

                var text = ExtractText(result);
                if (StatesAbsence(text))
                    return (MeshNode?)null;
                // Any other text is a refusal, or a file that lies at the same path: never absence, and
                // never JSON. Parsing it named neither the call nor the answer (MeshWeaver.Plugins#6902).
                if (!text.AsSpan().TrimStart().StartsWith("{"))
                    throw new InvalidOperationException(
                        $"Remote MeshWeaver MCP call failed (get({path})): {Excerpt(text)}");
                return read(text);
            }));

    /// <inheritdoc />
    public IObservable<Unit> Create(MeshNode node) =>
        Connect().SelectMany(client =>
            _pool.Invoke(async ct =>
            {
                var nodeJson = JsonSerializer.Serialize(node, _jsonOptions);
                var result = await client.CallToolAsync(
                    "create",
                    new Dictionary<string, object?> { ["node"] = nodeJson }!,
                    progress: null, options: null, cancellationToken: ct).ConfigureAwait(false);
                ThrowUnlessWritten(result, "Created: ", $"create({node.Path})");
                return Unit.Default;
            }));

    /// <inheritdoc />
    public IObservable<Unit> Update(MeshNode node) =>
        Connect().SelectMany(client =>
            _pool.Invoke(async ct =>
            {
                var nodesJson = JsonSerializer.Serialize(new[] { node }, _jsonOptions);
                var result = await client.CallToolAsync(
                    "update",
                    new Dictionary<string, object?> { ["nodes"] = nodesJson }!,
                    progress: null, options: null, cancellationToken: ct).ConfigureAwait(false);
                ThrowUnlessWritten(result, "Updated: ", $"update({node.Path})");
                return Unit.Default;
            }));

    /// <inheritdoc />
    public IObservable<Unit> Delete(string path) =>
        Connect().SelectMany(client =>
            _pool.Invoke(async ct =>
            {
                var result = await client.CallToolAsync(
                    "delete",
                    DeleteArguments(path),
                    progress: null, options: null, cancellationToken: ct).ConfigureAwait(false);
                ThrowIfError(result, $"delete({path})");
                // The tool reports a refused path as a text line of an otherwise successful result.
                if (DeleteFailure(ExtractText(result)) is { } failure)
                    throw new InvalidOperationException(
                        $"Remote MeshWeaver MCP call failed (delete({path})): {failure}");
                return Unit.Default;
            }));

    /// <inheritdoc />
    public IObservable<IReadOnlyList<string>> SearchPaths(string query) =>
        Search(query).Select(result => (IReadOnlyList<string>)result.Hits.Select(h => h.Path).ToList());

    /// <inheritdoc />
    public IObservable<RemoteSearchResult> Search(string query, int limit = 50) =>
        Connect().SelectMany(client =>
            _pool.Invoke(async ct =>
            {
                var result = await client.CallToolAsync(
                    "search",
                    new Dictionary<string, object?> { ["query"] = query, ["limit"] = limit }!,
                    progress: null, options: null, cancellationToken: ct).ConfigureAwait(false);
                var text = ExtractText(result);
                if (string.IsNullOrEmpty(text)) return new RemoteSearchResult([], Truncated: false);
                // The remote REFUSES an unanchored query (MeshOperations.Search, MeshWeaver #4274)
                // with an "Error: …" string in the text block. Surface that as the refusal it is —
                // the query that was sent, and the remote's remedy — rather than letting the JSON
                // parse below fault the stream with a JsonException that names neither.
                if (text.StartsWith("Error:", StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"Remote MeshWeaver MCP call failed (search('{query}')): {text}");

                // The search tool returns the envelope {count, limit, truncated, results:[...]}
                // (MeshOperations.Search); a bare array is tolerated for older remotes.
                var jsonNode = JsonNode.Parse(text);
                var (items, truncated) = jsonNode switch
                {
                    JsonObject envelope => (
                        envelope["results"] as JsonArray,
                        envelope["truncated"]?.GetValue<bool>() ?? false),
                    JsonArray bare => (bare, false),
                    _ => (null, false),
                };
                if (items is null) return new RemoteSearchResult([], Truncated: truncated);

                var hits = new List<RemoteSearchHit>(items.Count);
                foreach (var item in items)
                {
                    if (item is not JsonObject obj
                        || obj["path"]?.GetValue<string>() is not { Length: > 0 } path)
                        continue;
                    hits.Add(new RemoteSearchHit(
                        path,
                        obj["nodeType"]?.GetValue<string>(),
                        obj["version"]?.GetValue<long>() ?? 0,
                        obj["lastModified"]?.GetValue<DateTimeOffset>()));
                }
                return new RemoteSearchResult(hits, truncated);
            }));

    /// <summary>
    /// The connect/handshake promise — opens the <see cref="McpClient"/> exactly
    /// once on the Http <see cref="IIoPool"/> and replays the connected client to
    /// every caller. The slot's lazy guards only the field assignment (synchronous,
    /// never awaited); <c>pool.Run</c> being eager + ReplaySubject-backed means the
    /// handshake runs a single time even under concurrent first calls. A FAILED
    /// handshake is evicted, so the next call dials for real instead of replaying it.
    /// </summary>
    private IObservable<McpClient> Connect()
        => _connect.GetOrCreate(() => _pool.Run(ConnectAsync));

    private async Task<McpClient> ConnectAsync(CancellationToken ct)
    {
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer " + _remoteToken
        };
        // 🚨 The SDK logs its OWN failed handshake at Error — once per failed connect, under a top frame that
        // differs by how the remote was down (TCP refused, an HTTP error status, the transport's auto-detect),
        // so one restart of a remote became three Error signatures in the instance's telemetry
        // (Plugins#7427, #7428, #7711). An unreachable remote is not an error of THIS process: the caller owns
        // the verdict (the instance-sync worker logs it at Warning and backs off), and this client re-dials on
        // the next call. So WHILE THE HANDSHAKE RUNS the SDK's Error records are written at Debug and the
        // failure is reported once below, with the exception; after it, the SDK's records keep their level.
        var sdkLogs = new ConnectPhaseLoggerFactory(_loggerFactory);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = _endpoint,
                Name = ClientName,
                AdditionalHeaders = headers,
            },
            sdkLogs);
        try
        {
            // 🚨 Only a SUCCESSFUL connect ends the phase. The factory belongs to this one attempt, so whatever
            // the SDK still writes after a failure (its transport closing, a background read) is about the
            // connect that was reported below, never about a session (#9723).
            return await sdkLogs.EndAfter(() => McpClient.CreateAsync(
                transport,
                new McpClientOptions { ClientInfo = new Implementation { Name = ClientName, Version = ClientVersion } },
                sdkLogs,
                ct)).ConfigureAwait(false);
        }
        // The CALLER's cancellation is not a failure to report; an HttpClient timeout surfaces as a
        // TaskCanceledException with the caller's token untouched, and that IS an unreachable remote.
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // "Failed", not "could not be reached": a refused token and a protocol error end here too (#9723).
            _loggerFactory.CreateLogger<McpRemoteMeshClient>().LogWarning(ex,
                "[RemoteMesh] the connect to the remote mesh {Endpoint} failed ({Error}: {Message}); the next call dials again",
                _endpoint.GetLeftPart(UriPartial.Authority), ex.GetType().Name, ex.Message);
            throw;
        }
    }

    /// <summary>
    /// The arguments of the remote <c>delete</c> tool: ONE argument, <c>paths</c>, holding a JSON
    /// array as a string. A singular <c>path</c> is refused by the remote as an unknown argument.
    /// </summary>
    internal static Dictionary<string, object?> DeleteArguments(string path) =>
        new() { ["paths"] = JsonSerializer.Serialize(new[] { "@" + path }) };

    /// <summary>
    /// Whether a <c>get</c> answer states that there is no node at the path. Besides <c>Not found:</c>,
    /// the tool answers a path with a <c>content/</c> segment with the missing FILE or COLLECTION: it
    /// reads such a path as a file first, then looks for a node, and gives the file's error only when
    /// there is no node either (<c>MeshOperations.ReadNodeOrUnified</c>).
    /// </summary>
    internal static bool StatesAbsence(string text) =>
        string.IsNullOrEmpty(text)
        || text.StartsWith("Not found", StringComparison.OrdinalIgnoreCase)
        || AbsentBelowContent().IsMatch(text);

    [GeneratedRegex(@"\AError: (File '.*' not found in collection '[^']*'|Content collection '[^']*' not found)\z",
        RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex AbsentBelowContent();

    /// <summary>The start of an answer: it can be a whole file, and it ends up in a status and a log line.</summary>
    private static string Excerpt(string text) => text.Length <= 300 ? text : text[..300] + "…";

    /// <summary>
    /// The failure a <c>delete</c> answer reports, or null when the path is gone. The tool answers one
    /// line per path; only <c>Deleted:</c> and <c>Nothing to delete at</c> mean that it no longer exists.
    /// </summary>
    internal static string? DeleteFailure(string text) =>
        text.StartsWith("Deleted:", StringComparison.Ordinal)
        || text.StartsWith("Nothing to delete at", StringComparison.Ordinal)
            ? null
            : string.IsNullOrWhiteSpace(text) ? "(empty answer)" : text;

    private static string ExtractText(CallToolResult result)
    {
        if (result.IsError == true)
            ThrowMcpError(result, operation: "callTool");
        if (result.Content is null) return string.Empty;
        // The MCP tools we call return a single text block. Grab the first one;
        // if there are multiple, concatenate.
        var text = string.Empty;
        foreach (var block in result.Content)
        {
            if (block is TextContentBlock t)
                text += t.Text;
        }
        return text;
    }

    /// <summary>
    /// The write tools report a refusal as the text of an otherwise successful result, and only one start of the
    /// answer means that the page was written. Anything else was taken for a delivered page (MeshWeaver.Plugins#6902).
    /// Each call sends one page, and the tools write that start only after the owner committed it: what follows can
    /// only be the note on dead links.
    /// </summary>
    private static void ThrowUnlessWritten(CallToolResult result, string written, string operation)
    {
        ThrowIfError(result, operation);
        var text = ExtractText(result);
        if (!text.StartsWith(written, StringComparison.Ordinal))
            throw new InvalidOperationException($"Remote MeshWeaver MCP call failed ({operation}): "
                + (string.IsNullOrWhiteSpace(text) ? "(empty answer)" : Excerpt(text)));
    }

    private static void ThrowIfError(CallToolResult result, string operation)
    {
        if (result.IsError == true)
            ThrowMcpError(result, operation);
    }

    private static void ThrowMcpError(CallToolResult result, string operation)
    {
        var detail = string.Empty;
        if (result.Content is not null)
        {
            foreach (var block in result.Content)
                if (block is TextContentBlock t) detail += t.Text;
        }
        throw new InvalidOperationException(
            $"Remote MeshWeaver MCP call failed ({operation}): " +
            (string.IsNullOrEmpty(detail) ? "(no error detail returned)" : detail));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Snapshot + clear the connect promise so no leaf composes off a disposing
        // client. The cached observable is ReplaySubject-backed, so this Take(1)
        // replays the already-connected client (no re-connect) if it ran.
        // TryTake is atomic — exactly one concurrent disposer wins and closes the client once.
        if (!_connect.TryTake(out var connect)) return;

        McpClient? client = null;
        try
        {
            // The connect already ran (or is running) on the pool; observe its single
            // result to dispose it. No re-connect — the ReplaySubject replays.
            // 🚨 ObserveCompletion, never an Rx-to-Task bridge (maintainer, 2026-08-30: "no
            // ToTask ever"). Rx's bridge resumes this disposal INLINE on whichever thread the
            // connect promise signalled from — and the rest of DisposeAsync then runs there,
            // disposing an MCP client on a foreign scheduler.
            client = await connect.FirstOrDefaultAsync()
                .ObserveCompletion(
                    ex => _loggerFactory.CreateLogger<McpRemoteMeshClient>().LogDebug(ex,
                        "MCP connect faulted AFTER the disposal wait settled — reported, not orphaned"))
                .ConfigureAwait(false);
        }
        catch { /* connect failed — nothing to dispose */ }

        if (client is not null)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); }
            catch { /* swallow — adapter cleanup is best-effort */ }
        }
    }
}
