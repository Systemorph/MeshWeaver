using System.Reactive.Linq;
using MeshWeaver.Data;
using MeshWeaver.Kernel;
using MeshWeaver.Mesh;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// Provides configuration for Code nodes in the graph.
/// Code nodes represent source code files attached to NodeType definitions.
/// </summary>
public static class CodeNodeType
{
    /// <summary>
    /// The NodeType value used to identify code nodes. Aliases
    /// <see cref="Compiler.CodeConventions.CodeNodeType"/> — the compile toolchain keys on the
    /// same convention (#1707), and a const alias cannot drift.
    /// </summary>
    public const string NodeType = Compiler.CodeConventions.CodeNodeType;

    /// <summary>
    /// Registers the built-in "Code" MeshNode on the mesh builder.
    /// </summary>
    public static TBuilder AddCodeType<TBuilder>(this TBuilder builder) where TBuilder : MeshBuilder
    {
        builder.AddMeshNodes(CreateMeshNode());
        builder.AddAutocompleteExcludedTypes(NodeType);
        return builder;
    }

    /// <summary>
    /// The sub-namespace for source code files. Code nodes live under
    /// <c>{NodeTypePath}/Source/</c> alongside (not inside) their parent NodeType.
    /// This is a content folder, not a satellite namespace.
    /// </summary>
    public const string SourceSubNamespace = Compiler.CodeConventions.SourceSubNamespace;

    /// <summary>
    /// The sub-namespace for test code files. Tests live under
    /// <c>{NodeTypePath}/Test/</c> alongside (not inside) their parent NodeType.
    /// This is a content folder, not a satellite namespace.
    /// </summary>
    public const string TestSubNamespace = Compiler.CodeConventions.TestSubNamespace;

    /// <summary>
    /// Creates a MeshNode definition for the Code node type.
    /// Code nodes are primary content (source files), not satellite metadata —
    /// they are browsable, addressable, and first-class children of their NodeType.
    /// </summary>
    public static MeshNode CreateMeshNode() => new(NodeType)
    {
        Name = "Code",
        Icon = "/static/NodeTypeIcons/code.svg",
        IsSatelliteType = false,
        ExcludeFromContext = new HashSet<string> { "search", "create", "content" },
        HubConfiguration = config => config
            .AddMeshDataSource(source => source
                .WithContentType<CodeConfiguration>())
            .AddDefaultLayoutAreas()
            .ApplyNodeHubContributions(NodeType)
            .WithHandler<ExecuteScriptRequest>(HandleExecuteScript)
    };

    /// <summary>
    /// The address a Code node's <see cref="SubmitCodeRequest"/> is dispatched to, by language.
    /// C# (the default) — and any non-executing language (json/sql/markdown) — has no separate runtime,
    /// so it runs in-process on the Activity hub's Roslyn kernel (its own <paramref name="activityPath"/>).
    /// A foreign language routes to the stable address where its worker participant registers over the
    /// mesh (the gRPC bridge), which executes and patches the SAME ActivityLog so output surfaces
    /// identically regardless of language:
    /// <list type="bullet">
    ///   <item><c>python</c> → <c>py/python-kernel</c> (clients/python: <c>meshweaver.worker</c>).</item>
    ///   <item><c>javascript</c> / <c>typescript</c> → <c>node/node-kernel</c> (clients/typescript worker).</item>
    /// </list>
    /// </summary>
    public static Address ResolveKernelAddress(string? language, string activityPath) =>
        language?.ToLowerInvariant() switch
        {
            "python" => new Address("py", "python-kernel"),
            "javascript" or "typescript" => new Address("node", "node-kernel"),
            _ => new Address(activityPath),
        };

    /// <summary>
    /// True when <paramref name="language"/> runs on a foreign-language worker (a connected gate)
    /// rather than in-process on the Activity hub's Roslyn kernel — i.e. when
    /// <see cref="ResolveKernelAddress"/> routes to a stable <c>py/*</c> or <c>node/*</c> address.
    /// The in-process C# path always writes a terminal status (its kernel calls
    /// <c>ActivityLogLogger.Complete</c>); a foreign run reaches a terminal status ONLY if a worker
    /// is connected, so the dispatch must reconcile the ActivityLog when one is not.
    /// </summary>
    private static bool IsForeignLanguage(string? language) =>
        language?.ToLowerInvariant() is "python" or "javascript" or "typescript";

    /// <summary>Log channel for every dispatch-side diagnostic emitted by this type.</summary>
    private const string LoggerCategory = "MeshWeaver.Graph.CodeNodeType";

    /// <summary>
    /// Wall-clock budget for the <see cref="PartitionDefinition"/> lookup that decides where a
    /// run's Activity node is written. The lookup is a LIVE workspace query
    /// (<see cref="PartitionRegistry.GetPartition"/>) and a live query that never converges
    /// simply never emits — before #841 the dispatch chain sat on that non-emission forever:
    /// no Activity node, no response, no log line, nothing at Warning+. The budget converts
    /// that silent stop into a <see cref="TimeoutException"/> that reaches the caller AND the
    /// logger. It is a diagnosability boundary, not a retry: nothing is re-attempted.
    /// </summary>
    private static readonly TimeSpan ActivityParentLookupTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Resolves the namespace a script run's <c>Activity</c> node is written under. Three
    /// layers, in order: the Code node's own <see cref="CodeConfiguration.ActivityParentPath"/>,
    /// the partition's <see cref="PartitionDefinition.DefaultActivityParentPath"/>, then the
    /// partition root. The <c>{viewer}</c> sentinel at either configured layer expands to
    /// <paramref name="viewerHome"/> (falling back to <paramref name="partitionRoot"/> when no
    /// viewer identity is available).
    ///
    /// <para>Extracted so the ONE way this can stop without producing an answer — a partition
    /// lookup that never emits — is pinned by a test rather than discovered in production. The
    /// stream is bounded by <paramref name="lookupBudget"/> and an empty completion resolves to
    /// "no definition" instead of completing without an emission; either way exactly one of
    /// <c>OnNext</c> / <c>OnError</c> always reaches the subscriber.</para>
    /// </summary>
    /// <param name="partitionDefinitions">Live stream of the partition's definition (null when none).</param>
    /// <param name="codeActivityParentPath">The Code node's configured override, if any.</param>
    /// <param name="viewerHome">The calling user's home partition, used to expand <c>{viewer}</c>.</param>
    /// <param name="partitionRoot">The Code node's own partition — the default and the fallback.</param>
    /// <param name="lookupBudget">Wall-clock budget for the partition lookup.</param>
    public static IObservable<string> ResolveActivityParent(
        IObservable<PartitionDefinition?> partitionDefinitions,
        string? codeActivityParentPath,
        string? viewerHome,
        string partitionRoot,
        TimeSpan lookupBudget) =>
        partitionDefinitions
            .Take(1)
            // A source that COMPLETES without emitting means "no partition definition", which
            // is the default case — not a reason to end the dispatch chain in silence.
            .DefaultIfEmpty()
            .Timeout(lookupBudget, Observable.Throw<PartitionDefinition?>(
                new TimeoutException(
                    $"Activity-parent resolution stalled: the PartitionDefinition lookup for "
                    + $"partition '{partitionRoot}' produced no answer within "
                    + $"{lookupBudget.TotalSeconds:F0}s. The script was NOT started and no Activity "
                    + "node was created.")))
            .Select(partition =>
            {
                var unresolved = codeActivityParentPath ?? partition?.DefaultActivityParentPath;
                return unresolved switch
                {
                    null => partitionRoot,
                    // Spelled through the constant, not the literal: the #3301 lookup that finds a
                    // cell's runs when the stamp did not land has to expand the sentinel THE SAME
                    // WAY, and two literals in two assemblies are free to drift silently.
                    CodeRunHistory.ViewerHomeSentinel when !string.IsNullOrEmpty(viewerHome) => viewerHome!,
                    CodeRunHistory.ViewerHomeSentinel => partitionRoot,
                    var p => p
                };
            });

    /// <summary>
    /// Runs the enclosed block as <paramref name="caller"/> — the identity the dispatch captured
    /// from its delivery. With no caller the ambient is CLEARED, never kept: a continuation of a
    /// shared emission must not borrow whichever identity the emitting thread carries (it then
    /// fails closed instead).
    /// </summary>
    private static IDisposable AsCaller(MeshWeaver.Messaging.AccessService? access, AccessContext? caller)
        => access?.SwitchAccessContext(caller) ?? System.Reactive.Disposables.Disposable.Empty;

    /// <summary>
    /// Runs the Code node's own script. Reads the local workspace for the node's
    /// <see cref="CodeConfiguration"/>, validates <c>IsExecutable</c>, dispatches
    /// <see cref="SubmitCodeRequest"/> to the <see cref="ResolveKernelAddress">language kernel</see>,
    /// and posts an <see cref="ExecuteScriptResponse"/> with the submission id + output-area
    /// reference so callers can subscribe to live progress without ever addressing
    /// the kernel themselves.
    /// </summary>
    private static IMessageDelivery HandleExecuteScript(
        IMessageHub hub, IMessageDelivery<ExecuteScriptRequest> request)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory);

        // 🚨 #841 — THE dispatch sink. Every branch that ends this dispatch without an
        // Activity node goes through one of these two, and both do BOTH things: answer
        // the caller AND leave a Warning+ trace. Before the fix the branches only posted
        // a response, and the canonical caller (MCP execute_script) never observed it —
        // a dispatch that produced no Activity node produced no evidence anywhere, which
        // is exactly what made this issue undiagnosable in production.
        void RefuseDispatch(string error)
        {
            logger?.LogWarning(
                "ExecuteScript refused on {Hub}: {Error} No Activity node was created.",
                hub.Address, error);
            hub.Post(new ExecuteScriptResponse { Success = false, Error = error },
                o => o.ResponseFor(request));
        }

        // Same sink for a FAULT rather than a refusal: the exception TYPE and full STACK
        // go to the logger, and the wire error keeps the type name. Reducing an abort to
        // `.Message` is what made the sibling compile NRE (#890) undiagnosable — see #892.
        void FaultDispatch(Exception exception, string context)
        {
            logger?.LogError(exception,
                "ExecuteScript faulted on {Hub}: {Context}. No Activity node was created.",
                hub.Address, context);
            hub.Post(
                new ExecuteScriptResponse
                {
                    Success = false,
                    Error = $"{context}: {exception.GetType().Name}: {exception.Message}"
                },
                o => o.ResponseFor(request));
        }

        // One-shot read of this hub's own MeshNode via GetDataRequest (posted to self) —
        // true request/response, no SubscribeRequest+immediate-unsubscribe. Handler
        // itself returns Processed() immediately; the callback below fires when the
        // response arrives.
        // Strict timeout (the default): a stalled read must NOT be answered as
        // "Not executable" — that tells the caller the script is misconfigured when in
        // fact the mesh never replied, and it is unfixable by the user. The error sink
        // below turns the timeout into a truthful failure response (and, being a
        // handler, gives the OnError somewhere to land instead of the timer thread).
        hub.GetMeshNode(hub.Address.ToString())
            .Subscribe(node =>
            {
                // Three distinct facts, three distinct verdicts. Folding them into one
                // "Not executable" line told a caller whose node had merely become
                // unreadable that their script was misconfigured.
                if (node is null)
                {
                    RefuseDispatch(
                        $"No readable node at '{hub.Address}': it does not exist, or the caller "
                        + "may not read it.");
                    return;
                }

                if (node.Content is not CodeConfiguration code)
                {
                    RefuseDispatch(
                        $"Node '{hub.Address}' carries {node.Content?.GetType().Name ?? "no content"}, "
                        + "not a CodeConfiguration — there is nothing to execute.");
                    return;
                }

                if (!code.IsExecutable)
                {
                    RefuseDispatch(
                        $"Not executable: '{hub.Address}' has CodeConfiguration.IsExecutable = false.");
                    return;
                }

                var submissionId = request.Message.SubmissionId ?? Guid.NewGuid().ToString("N");

                // Create an ActivityLog MeshNode for this run — scripts'
                // Log.LogInformation(...) calls will append to it, and callers
                // subscribe via GetRemoteStream<MeshNode, MeshNodeReference> to
                // watch progress live. Created via IMeshService.CreateNode so it
                // flows through the standard create pipeline (RLS, persistence).
                //
                // The Activity hub also HOSTS the kernel: ActivityNodeType.HubConfiguration
                // adds AddKernelSubHubHandlers, so SubmitCodeRequest sent to the activity
                // path lands inside the activity's own action block. Replies route
                // through the standard MeshNode chain — no `kernel/*` standalone hub.
                // Activities live under {ActivityParentPath}/_Activity/{guid}.
                // ActivityParentPath defaults to the partition root (the user's home)
                // when null — every script run shows up in the user's activity feed,
                // and the satellite path is shallow enough that routing materialises
                // it reliably. The originating Code node is preserved on MainNode
                // + ActivityLog.HubPath, so the link back is intact regardless of
                // where the activity is stored.
                // Resolve where to write the activity. Three layers, in order:
                //   1. Code-node config: code.ActivityParentPath wins if set.
                //   2. Partition-level: PartitionDefinition.DefaultActivityParentPath
                //      via the Replay-cached PartitionRegistry observable.
                //   3. Default: the partition root (first segment of the Code path).
                // The "{viewer}" sentinel at any layer expands to the calling
                // user's home (so docs partition can route runs into whoever's
                // browsing them). Resolution composes into the create-activity
                // chain — the per-partition lookup is async (workspace query)
                // so we keep it observable end-to-end.
                // 🚨 THE CALLER IS THE DELIVERY'S, captured ONCE here — never the ambient identity
                // of a later continuation. The chain below continues on emissions of SHARED
                // observables (the partition lookup is one replayed query per namespace), whose
                // thread may be running another caller's request; every write and post of this run
                // is issued explicitly as this caller. A hub principal is not a caller.
                var accessService = hub.ServiceProvider.GetService<MeshWeaver.Messaging.AccessService>();
                var caller = request.AccessContext is { } delivered
                             && !MeshWeaver.Messaging.AccessService.LooksLikeHubPrincipal(delivered.ObjectId)
                    ? delivered
                    : null;
                var viewerHome = caller?.ObjectId;
                var partitionRoot = hub.Address.Segments.Length > 0 ? hub.Address.Segments[0] : hub.Address.Path;

                var partitionRegistry = hub.ServiceProvider.GetService<PartitionRegistry>();
                var partitionDefaultStream = partitionRegistry?.GetPartition(partitionRoot)
                    ?? Observable.Return<PartitionDefinition?>(null);

                var meshService = hub.ServiceProvider.GetRequiredService<IMeshService>();
                ResolveActivityParent(
                        partitionDefaultStream,
                        code.ActivityParentPath,
                        viewerHome,
                        partitionRoot,
                        ActivityParentLookupTimeout)
                    .SelectMany(activityParentPath =>
                    {
                        var activityId = submissionId;
                        var activityNamespace = $"{activityParentPath}/_Activity";
                        var activityPath = $"{activityNamespace}/{activityId}";
                        // MainNode points to the activity's PARENT — the user's
                        // home or configured target. SatelliteAccessRule delegates
                        // access to MainNode, so this must be a node the viewer
                        // can read. ActivityLog.HubPath preserves the originating
                        // Code node so the link back is intact.
                        var activityNode = new MeshNode(activityId, activityNamespace)
                        {
                            Name = $"Script run {activityId[..Math.Min(8, activityId.Length)]}",
                            NodeType = ActivityNodeType.NodeType,
                            MainNode = activityParentPath,
                            State = MeshNodeState.Active,
                            Content = new ActivityLog("ScriptExecution")
                            {
                                Id = activityId,
                                HubPath = hub.Address.Path,
                                Status = ActivityStatus.Running
                            }
                        };
                        using (AsCaller(accessService, caller))
                            return meshService.CreateNode(activityNode)
                                .Select(created => (created, activityPath));
                    })
                    .Subscribe(
                        tuple =>
                        {
                            // Every post in this callback (SubmitCodeRequest, the stamp, the
                            // ExecuteScriptResponse) runs as the delivery's caller, whatever identity
                            // the emitting thread carries. The kernel's LATER answer is covered too:
                            // hub.Observe captures Context when called (inside this scope) and
                            // restores it on every emission, so FailActivity runs as the caller.
                            using var asCaller = AsCaller(accessService, caller);
                            var (_, activityPath) = tuple;
                            // Node created. Fire SubmitCodeRequest at the Activity
                            // hub (which now hosts the kernel handlers). Forward
                            // the caller-supplied Inputs so the script can read
                            // them off the `Inputs` global — the canonical channel
                            // for script-templated operations (export, import…).
                            // C# runs in-process on the Activity hub's Roslyn kernel; a foreign language
                            // routes to the worker that owns its runtime (see ResolveKernelAddress).
                            var submitTarget = ResolveKernelAddress(code.Language, activityPath);
                            var submit = new SubmitCodeRequest(code.Code ?? string.Empty)
                            {
                                Id = submissionId,
                                ActivityLogPath = activityPath,
                                Language = string.IsNullOrWhiteSpace(code.Language) ? "csharp" : code.Language,
                                Inputs = request.Message.Inputs
                            };

                            if (IsForeignLanguage(code.Language))
                            {
                                // Foreign-language run: the script executes on a connected worker
                                // (py/python-kernel, node/node-kernel), which patches the ActivityLog
                                // to a terminal status when done. But submitTarget is a STREAM-ROUTED
                                // address: on the distributed portal a post to it with NO subscriber is
                                // silently absorbed by the Orleans memory stream (no DeliveryFailure),
                                // so with no worker connected the run would stay Running forever — the
                                // opposite of the "nothing hangs" promise in
                                // Doc/Architecture/PythonCodeNodes. Fail fast on a presence miss, and
                                // Observe the response so a delivery fault (a monolith NotFound) still
                                // reconciles the ActivityLog instead of parking.
                                var presence = hub.ServiceProvider.GetService<IParticipantPresence>();
                                if (presence is not null && !presence.IsConnected(submitTarget))
                                {
                                    FailActivity(hub, activityPath,
                                        NoWorkerConnected(submit.Language, submitTarget.ToString()));
                                }
                                else
                                {
                                    // 🚨 The reply is the END of the execution, and a healthy cell may
                                    // compute for as long as it likes, so while the worker is known to
                                    // be there this wait has NO silence bound (#9204). "There" means the
                                    // CONNECTION this run was sent on (#9903): a gate that crashed is back
                                    // at the same address within seconds, and will never answer the old
                                    // run. Where the connection cannot be told — no presence service, or
                                    // one that does not name it — the request budget stays the bound,
                                    // because nothing else would ever end the run.
                                    var connection = presence?.ConnectionId(submitTarget);
                                    var wait = new System.Reactive.Disposables.CompositeDisposable();
                                    var overdue = false;
                                    void EndRun(LogMessage reason, Exception? fault = null)
                                    {
                                        wait.Dispose();
                                        using (AsCaller(accessService, caller))
                                            FailActivity(hub, activityPath, reason, fault);
                                    }
                                    if (presence is not null && connection is not null)
                                        wait.Add(ForeignRunWaits(
                                                hub.RequestBudgetElapsed(),
                                                () => string.Equals(presence.ConnectionId(submitTarget), connection,
                                                    StringComparison.Ordinal))
                                            .Subscribe(
                                                state =>
                                                {
                                                    if (state == ForeignRunWait.WorkerLost)
                                                        EndRun(WorkerLost(submit.Language, submitTarget.ToString()));
                                                    else if (!overdue)
                                                    {
                                                        // Once per run. The worker settles the activity BEFORE it
                                                        // replies, so from here on the activity is watched too: a
                                                        // reply lost with the connection must not turn a finished
                                                        // run into a lost one.
                                                        overdue = true;
                                                        wait.Add(StateOverdueUntilSettled(hub, activityPath, wait.Dispose));
                                                    }
                                                },
                                                // Unwatched, the unbounded wait below would have no end.
                                                ex => EndRun(RunFailed(submit.Language,
                                                    $"{ex.GetType().Name}: {ex.Message}"), ex)));
                                    wait.Add(hub.Observe<SubmitCodeResponse>(submit,
                                            o => connection is null
                                                ? o.WithTarget(submitTarget)
                                                : o.WithTarget(submitTarget).WithoutSilenceBound())
                                        .Take(1)
                                        .Finally(wait.Dispose)
                                        .Subscribe(
                                            // Success or a handled script error: the worker has already
                                            // patched the ActivityLog to its terminal status — nothing to do.
                                            _ => { },
                                            // The delivery faulted before any terminal write, or this hub is
                                            // going away (#9903). The latter ends the run too: a gate runs in
                                            // the portal's own pod, so it usually goes with it and nobody would
                                            // be left to settle the run. A worker that does live on still
                                            // writes its result over this one.
                                            ex => FailActivity(hub, activityPath,
                                                RunFailed(submit.Language, $"{ex.GetType().Name}: {ex.Message}"), ex)));
                                }
                            }
                            else
                            {
                                // C# in-process on the Activity hub's Roslyn kernel. When the kernel
                                // RUNS the script it settles the ActivityLog itself (Complete) - but
                                // not every failure reaches that point: the kernel container's own
                                // dispatch can fault and answer Success=false without touching the
                                // log, the Activity hub can answer DeliveryFailure (no kernel wired,
                                // a handler that threw), and routing can answer NotFound. This used
                                // to be a bare fire-and-forget Post on the assumption that the kernel
                                // always completes, so each of those left the run Running for ever,
                                // silently (the Education journey suite: every exercise Run). Observe
                                // the answer and reconcile every non-success onto the log, exactly as
                                // the foreign-language branch above does. FailActivity never
                                // overwrites a status the kernel already settled.
                                //
                                // 🚨 The reply is the END of the execution, and a healthy cell
                                // may compute for as long as it likes — so this wait has NO
                                // silence bound (PostOptions.WithoutSilenceBound). It used to be
                                // bounded by the hub's RequestTimeout and to treat its own
                                // TimeoutException as "not yet": a timeout terminal firing under
                                // every healthy cell that outlived the budget
                                // (Doc/Architecture/TimeoutIsError). What the deadline CAN say —
                                // nothing came back YET — is a NOTICE on its own timer
                                // (RequestBudgetElapsed), disarmed by the answer: it states the
                                // FACT on the Activity (ReplyOverdueSince, MarkAwaitingKernel), and
                                // the Activity's OWNER turns it into the keyed notice only while
                                // the run is still Running (KernelReplyOverdue) — the run is visibly
                                // waiting instead of silently Running (#7362), a late reply still
                                // settles it normally, and a notice never outlives the kernel's
                                // answer. The kernel container always answers (the executor's reply,
                                // or a failure when the executor was torn down without one), so the
                                // wait ends; the delivery faults (DeliveryFailure, NotFound) and a
                                // failed reply are the verdicts this path writes. This hub's own
                                // teardown is no verdict on the kernel's run.
                                var overdueNotice = hub.RequestBudgetElapsed().Subscribe(_ =>
                                {
                                    logger?.LogInformation(
                                        "CodeNodeType: no reply for C# run {Activity} within the request "
                                        + "budget — the run is still the kernel's; its Activity stays "
                                        + "authoritative and is settled when the script ends",
                                        activityPath);
                                    MarkAwaitingKernel(hub, activityPath);
                                });
                                hub.Observe<SubmitCodeResponse>(submit, o => o.WithTarget(submitTarget).WithoutSilenceBound())
                                    .Take(1)
                                    .Finally(overdueNotice.Dispose)
                                    .Subscribe(
                                        response =>
                                        {
                                            // A failed reply the kernel ALREADY recorded (a script
                                            // error, a cancellation) is left alone: this hub's copy
                                            // of the Activity can lag that terminal write, and a
                                            // reconcile computed from it would turn Cancelled into
                                            // Failed. Only a run nobody settled is failed here.
                                            if (!response.Message.Success && !response.Message.ActivitySettled)
                                                FailActivity(hub, activityPath,
                                                    RunFailed("C#", response.Message.Error));
                                        },
                                        ex =>
                                        {
                                            if (ex is HubDisposedBeforeResponseException)
                                                logger?.LogInformation(
                                                    "CodeNodeType: hub disposed while awaiting the reply for C# run "
                                                    + "{Activity} — the run is still the kernel's; its Activity stays "
                                                    + "authoritative and is settled when the script ends",
                                                    activityPath);
                                            else
                                                FailActivity(hub, activityPath,
                                                    RunFailed("C#", $"{ex.GetType().Name}: {ex.Message}"), ex);
                                        });
                            }

                            // Stamp Last{ExecutedAt,ExecutedBy,ActivityPath,ExecutedCodeHash} onto
                            // the Code MeshNode so the Content area can show
                            // "Last executed: <when> by <who>" and embed the last
                            // activity's Progress area for the Output pane —
                            // without separately querying activity children.
                            StampLastExecution(
                                hub, logger, activityPath, viewerHome, submit.Code, submit.Language);

                            hub.Post(
                                new ExecuteScriptResponse
                                {
                                    Success = true,
                                    SubmissionId = submissionId,
                                    OutputAreaReference = submissionId,
                                    ActivityLog = activityPath
                                },
                                o => o.ResponseFor(request));
                        },
                        // Covers BOTH pre-create stages: a stalled activity-parent resolution
                        // (TimeoutException from ResolveActivityParent) and a refused/failed
                        // CreateNode (UnauthorizedAccessException / InvalidOperationException
                        // from IMeshService). Previously this sink posted a `.Message`-only
                        // response that nobody observed and logged NOTHING — the exact shape
                        // of #841's "no Activity node, nothing at Warning+".
                        err => FaultDispatch(err, "Could not start the script run"));
            },
            // The self-read failed (timeout / access denial). Answer the caller with what
            // actually happened instead of the misleading "Not executable" verdict above,
            // and log it — a stalled mesh read is an infrastructure fault, not a config error.
            readError => FaultDispatch(readError, "Could not read the Code node to execute"));
        return request.Processed();
    }

    /// <summary>
    /// The ONE event id an operator can alert on for "a run happened and the cell does not know it".
    /// 3249 is the issue that made this observable; keeping the number means a Loki/Grafana rule
    /// written against it survives every future edit to the message text.
    /// </summary>
    internal static readonly EventId LastExecutionStampNotRecorded =
        new(3249, nameof(LastExecutionStampNotRecorded));

    /// <summary>
    /// The last-execution stamp, as a cold write — subscribe to run it.
    ///
    /// <para>🚨 <b>Typed <c>Update&lt;CodeConfiguration&gt;</c>, never <c>curr.Content is CodeConfiguration</c>.</b>
    /// The type test is the trap-door AGENTS.md rules out, and here it was the WORST of the stamp's
    /// failure paths: content that arrives as untyped JSON (the polymorphic converter degrading an
    /// unresolvable <c>$type</c>, the as-written <c>JsonObject</c> DOM, a same-named record from
    /// another collectible assembly) does not match, the lambda returns <c>curr</c>, <c>Update</c>
    /// short-circuits the no-op — and the stamp is dropped with <b>no exception and no log at all</b>.
    /// The two paths the issue names at least logged. The typed overload turns that silence into a
    /// terminal: it refuses to write and faults with a <c>MeshNodeStreamException</c> naming the
    /// runtime type and a JSON excerpt, which lands in the same sink as every other failure.</para>
    ///
    /// <para>It cannot write defaults over real content either — that is the overload's contract:
    /// unconvertible content FAILS the write rather than materialising a blank record
    /// (<c>MeshNodeStreamHandle.ResolveContent</c>), so recovering the degraded case costs nothing
    /// in the case where the node genuinely is not a cell.</para>
    /// </summary>
    /// <param name="stream">Handle to the Code node — the dispatching hub's OWN node.</param>
    /// <param name="activityPath">Path of the Activity node this run writes its transcript to.</param>
    /// <param name="executedBy">The viewer who triggered the run, if known.</param>
    /// <param name="code">The source that was ACTUALLY submitted.</param>
    /// <param name="language">The language it was submitted as.</param>
    // internal, not private: CodeNodeStampFailureTest drives this directly. A stamp failure cannot
    // be provoked through the dispatch — the handler refuses to dispatch at all unless the node
    // reads as an executable CodeConfiguration — so the seam is the only place the contract is
    // assertable.
    internal static IObservable<MeshNode> LastExecutionStamp(
        MeshNodeStreamHandle stream,
        string activityPath,
        string? executedBy,
        string? code,
        string? language)
        => stream.Update<CodeConfiguration>(cfg => cfg with
        {
            LastExecutedAt = DateTimeOffset.UtcNow,
            LastExecutedBy = executedBy,
            LastActivityPath = activityPath,
            // Fingerprint what was ACTUALLY submitted (submit.Code / submit.Language), not `cfg` —
            // the two agree today, but stamping the node's current content would silently record
            // "up to date" for a run of something else the moment any future path submits a
            // transformed source.
            LastExecutedCodeHash = CodeFingerprint.Of(code, language),
        });

    /// <summary>
    /// Runs the stamp and reports it when it does not land. Fire-and-forget by DESIGN: the run has
    /// already been dispatched and the caller has already been acknowledged
    /// (MeshWeaver.Plugins#1266 — a Run click is never silent), so this must not gate anything.
    ///
    /// <para>🚨 <b>Every way this can fail ends in <see cref="ReportStampNotRecorded"/>.</b> The
    /// synchronous throw (no workspace yet — the cold-start race), the write's <c>OnError</c> (a
    /// refused/failed partition write), and content that cannot be read as a
    /// <see cref="CodeConfiguration"/> at all all arrive at one sink. Two copies of a log call is
    /// how the third path came to have none.</para>
    ///
    /// <para><b>Why the failure is reported and not recovered</b> — the decision is written up in
    /// <c>Doc/Architecture/ScriptExecution</c> → "When the stamp does not land". In short: every
    /// scheme that puts a marker on the CELL is a second write to the node whose first write just
    /// failed, i.e. recovery in the same failure domain; the Activity is a different domain but its
    /// message list is re-asserted wholesale by <c>ActivityLogLogger</c>, so an append from here is
    /// clobbered by the next snapshot; and making the response carry the verdict means waiting for
    /// the stamp before acknowledging the click. The run's own durable record — the Activity node,
    /// which carries the cell's path on <c>ActivityLog.HubPath</c> — is NOT lost when the stamp
    /// fails. What is lost is the cell's pointer to it, and this line is where that fact lives.</para>
    /// </summary>
    private static void StampLastExecution(
        IMessageHub hub,
        ILogger? logger,
        string activityPath,
        string? executedBy,
        string? code,
        string? language)
    {
        try
        {
            // .Subscribe is mandatory: Update is Observable.Create — the partition write only runs
            // on Subscribe. Discarding the observable silently drops the stamp.
            LastExecutionStamp(
                    hub.GetWorkspace().GetMeshNodeStream(), activityPath, executedBy, code, language)
                .Subscribe(
                    _ => { },
                    ex => ReportStampNotRecorded(logger, hub.Address, activityPath, ex));
        }
        catch (Exception ex)
        {
            // Thrown before the write could even be composed — the workspace is not ready
            // (cold-start race), or its MeshNode reducer/data source is absent.
            ReportStampNotRecorded(logger, hub.Address, activityPath, ex);
        }
    }

    /// <summary>
    /// The ONE sink for a stamp that did not land, and — deliberately — the only place in the
    /// system where that fact exists.
    ///
    /// <para>🚨 <b>Error, not Warning, and the trade-off stated rather than assumed.</b> Both levels
    /// ship to Loki, so the storage cost is identical and the path is exceptional (the happy path
    /// logs nothing at all) — what changes is that this now trips error-rate alerting. That is the
    /// correct classification: the write is not retried by anything, the loss is permanent, and the
    /// consequence is a cell that will report itself to a human as never run. "Degraded but
    /// self-correcting" is what Warning claims, and none of it is true here.</para>
    ///
    /// <para>Operator-facing, therefore NOT localized — nothing here reaches a screen.</para>
    /// </summary>
    /// <param name="logger">The dispatch logger; a null logger degrades to no report, as everywhere.</param>
    /// <param name="hubAddress">The Code node whose record was lost.</param>
    /// <param name="activityPath">Where the run's transcript actually is.</param>
    /// <param name="exception">What went wrong — type and stack, never just <c>.Message</c>.</param>
    internal static void ReportStampNotRecorded(
        ILogger? logger, Address hubAddress, string activityPath, Exception exception) =>
        logger?.LogError(
            LastExecutionStampNotRecorded, exception,
            "CodeNodeType: the last-execution stamp for {Hub} did NOT land. The run itself is "
            + "unaffected and its transcript is at {Activity} (which records this cell on "
            + "ActivityLog.HubPath) — what is lost is the cell's own record of it, permanently: "
            + "nothing retries this write, so the cell reads as never run and cannot prove its "
            + "output is current until a later run stamps it. This line is the only place that "
            + "fact exists — see Doc/Architecture/ScriptExecution.",
            hubAddress, activityPath);

    /// <summary>
    /// The transcript entry for a run its kernel did not settle — keyed, so the Output pane renders
    /// it in the VIEWER's language (<c>LogMessage.Localize</c>); the English text is the stored
    /// fallback. <paramref name="reason"/> is verbatim (an exception or kernel message) and is not
    /// translated; <paramref name="language"/> is the language's own name.
    /// </summary>
    internal static LogMessage RunFailed(string language, string? reason) =>
        string.IsNullOrWhiteSpace(reason)
            ? new LogMessage($"{language} run failed: the kernel reported a failure without giving a reason.",
                    LogLevel.Error)
                .WithKey("activity.codeRun.failedNoReason", ("language", language))
            : new LogMessage($"{language} run failed: {reason}", LogLevel.Error)
                .WithKey("activity.codeRun.failed", ("language", language), ("reason", reason));

    /// <summary>
    /// States on a run's Activity that the kernel has not answered within this hub's request budget
    /// (#7362). This hub does NOT own the Activity, so its write runs on a mirror and ships a merge
    /// patch: it therefore writes only a FACT, <see cref="ActivityLog.ReplyOverdueSince"/>, and
    /// writes it unconditionally — a one-field patch that cannot touch the transcript or the status
    /// whatever the owner holds by the time it lands. The owning Activity hub folds it
    /// (<see cref="MeshWeaver.Kernel.Hub.KernelReplyOverdue"/>): a still-running run shows the
    /// keyed "no answer from the kernel yet" notice, a finished one shows nothing.
    ///
    /// <para>As System, in a SYNCHRONOUS scope around the Update call and its Subscribe: this runs
    /// from the reply wait's timeout, which fires on a timer thread that carries no user context —
    /// a write there would fail closed. It is infrastructure progress on the activity, the same
    /// identity <c>ActivityLogLogger</c> writes it with.</para>
    /// </summary>
    internal static void MarkAwaitingKernel(IMessageHub hub, string activityPath)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger(LoggerCategory);
        var access = hub.ServiceProvider.GetService<AccessService>();
        var overdueSince = DateTime.UtcNow;
        using (access?.ImpersonateAsSystem())
            hub.GetWorkspace().GetMeshNodeStream(activityPath).Update<ActivityLog>((node, log) =>
                    // null means ABSENT — the dispatcher created this activity before it posted, so
                    // there is no run to state anything about. Present-but-unreadable content faults
                    // the typed overload instead of being written over.
                    log is null ? node : node with { Content = log with { ReplyOverdueSince = overdueSince } })
                .Subscribe(
                    _ => { },
                    ex => logger?.LogWarning(ex,
                        "CodeNodeType: failed to state on ActivityLog {Activity} that its kernel has not answered yet",
                        activityPath));
    }

    /// <summary>
    /// States on a run nobody answered yet that its kernel is overdue (<see cref="MarkAwaitingKernel"/>),
    /// unless the run has settled already, and calls <paramref name="settled"/> once its activity is
    /// terminal. Dispose it with the wait.
    /// </summary>
    private static IDisposable StateOverdueUntilSettled(IMessageHub hub, string activityPath, Action settled)
    {
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory);
        var stated = false;
        using (hub.ServiceProvider.GetService<AccessService>()?.ImpersonateAsSystem())
            return hub.GetWorkspace().GetMeshNodeStream(activityPath)
                .Select(node => node?.ContentAs<ActivityLog>(hub.JsonSerializerOptions, logger))
                .Where(log => log is not null)
                .Subscribe(
                    log =>
                    {
                        if (log!.Status.IsTerminal())
                            settled();
                        else if (!stated)
                        {
                            stated = true;
                            MarkAwaitingKernel(hub, activityPath);
                        }
                    },
                    ex => logger?.LogWarning(ex,
                        "CodeNodeType: the overdue run {Activity} cannot be watched; its reply still settles it",
                        activityPath));
    }

    /// <summary>What an elapsed request budget says about a foreign-language run nobody answered yet.</summary>
    internal enum ForeignRunWait
    {
        /// <summary>No reply yet and the worker is there (or was a moment ago): the run is still its own.</summary>
        Overdue,

        /// <summary>The worker is gone: no reply can come.</summary>
        WorkerLost,
    }

    /// <summary>
    /// The states of a foreign-language run while its reply is awaited, one per elapsed budget (#9204).
    /// <see cref="ForeignRunWait.WorkerLost"/> needs the connection gone at TWO elapsed budgets in a row,
    /// so a result the worker wrote just before it disconnected has a whole budget to be seen first, and
    /// ends the sequence. Cold; the caller disposes it when the reply arrives.
    /// </summary>
    /// <param name="budgetElapsed">One tick, then completion, when one budget has elapsed; re-armed here.</param>
    /// <param name="workerConnected">Whether the connection the run was sent on is still there.</param>
    internal static IObservable<ForeignRunWait> ForeignRunWaits(
        IObservable<System.Reactive.Unit> budgetElapsed, Func<bool> workerConnected) =>
        budgetElapsed
            .Repeat()
            .Scan(0, (absent, _) => workerConnected() ? 0 : absent + 1)
            .Select(absent => absent >= 2 ? ForeignRunWait.WorkerLost : ForeignRunWait.Overdue)
            .TakeUntil(state => state == ForeignRunWait.WorkerLost);

    /// <summary>The transcript entry for a foreign-language run whose worker disconnected before it answered.</summary>
    internal static LogMessage WorkerLost(string language, string target) =>
        new LogMessage(
                $"The {language} worker at '{target}' disconnected before it finished this run. Run the cell again.",
                LogLevel.Error)
            .WithKey("activity.codeRun.workerLost", ("language", language), ("target", target));

    /// <summary>The transcript entry for a foreign-language run with no worker connected.</summary>
    internal static LogMessage NoWorkerConnected(string language, string target) =>
        new LogMessage(
                $"No {language} worker connected at '{target}'. The language gate is not running in "
                + "this deployment — see Doc/Architecture/PythonCodeNodes.",
                LogLevel.Error)
            .WithKey("activity.codeRun.noWorker", ("language", language), ("target", target));

    /// <summary>
    /// Reconcile a run's ActivityLog to a terminal <see cref="ActivityStatus.Failed"/> when the kernel
    /// never wrote one — no worker was connected, the submission delivery faulted, or the C# kernel
    /// answered a failure it did not record. A log already at a terminal status is left as it is.
    /// Writes through the external-node stream handle (routes to the ActivityLog's owning hub and
    /// carries the caller's AccessContext across the Subscribe boundary); the entry is appended and
    /// <c>End</c> stamped, so the Output pane leaves "Running…" with the reason.
    /// </summary>
    // internal, not private: MeshWeaver.Graph.Test drives this directly to pin the #3117
    // release and the ContentAs fix. Nothing outside the test assembly can see it.
    internal static void FailActivity(IMessageHub hub, string activityPath, LogMessage entry,
        Exception? exception = null)
    {
        var error = entry.Message;
        var logger = hub.ServiceProvider.GetService<ILoggerFactory>()
            ?.CreateLogger(LoggerCategory);
        // Log the REASON, not only a failure to record it: the activity content is visible
        // to whoever opens that node, but an operator grepping stdout for a run that never
        // produced output had nothing to find (#841). When a delivery fault drove us here,
        // the exception object carries type + stack to the logger — never just `.Message`.
        if (exception is null)
            logger?.LogWarning(
                "CodeNodeType: failing run {Activity} dispatched from {Hub}: {Error}",
                activityPath, hub.Address, error);
        else
            logger?.LogWarning(exception,
                "CodeNodeType: failing run {Activity} dispatched from {Hub}: {Error}",
                activityPath, hub.Address, error);
        var releaseMirror = ActivityLogAppender.PrepareMirrorRelease(hub, activityPath, logger);
        // UpdateAtomic: decided again on newer state, so the failure is still recorded when another write overtook it (#9206).
        hub.GetWorkspace().GetMeshNodeStream(activityPath).UpdateAtomic(curr =>
                // 🚨 ContentAs, never `is ActivityLog`. This lambda runs against a LOCAL mirror whose
                // Content can be a degraded JsonElement, and a plain type test is then null — the
                // lambda no-ops, no patch is sent, and the run this method exists to FAIL is left
                // Running for ever. Exactly the trap ActivityLogAppender.Append's own lambda names.
                // A status already settled in THIS mirror is never overwritten. The mirror can lag
                // the owner, so this is not what protects a kernel-settled run — callers never issue
                // the reconcile for one (SubmitCodeResponse.ActivitySettled); this only skips a write
                // that is visibly redundant.
                curr.ContentAs<ActivityLog>(hub.JsonSerializerOptions, logger) is { } log
                && !log.Status.IsTerminal()
                    ? curr with
                    {
                        Content = log.Append(entry) with
                        {
                            Status = ActivityStatus.Failed,
                            End = DateTime.UtcNow,
                        },
                    }
                    : curr)
            .Subscribe(
                _ => { },
                ex => logger?.LogWarning(ex,
                    "CodeNodeType: failed to reconcile ActivityLog {Activity} to Failed", activityPath),
                // #3117 — retire the activity's per-node hub on the terminal write rather than
                // leaving it to the 10-minute idle sweep. Completion, never emission.
                () => releaseMirror(ActivityStatus.Failed));
    }
}
