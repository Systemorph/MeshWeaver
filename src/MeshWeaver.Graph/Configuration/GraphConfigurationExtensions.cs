using MeshWeaver.ActionLinks;
using System.Reactive.Linq;
using MeshWeaver.Graph.Apps;
using MeshWeaver.Graph.Storage;
using MeshWeaver.Mesh.Storage;
using MeshWeaver.AI;   // IProviderKeyProtector & co keep their ORIGINAL namespace in MeshWeaver.Mesh.Contract (#2398 forwarders)
using MeshWeaver.ContentCollections;
using MeshWeaver.Data;
using MeshWeaver.Domain;
using MeshWeaver.Layout;
using MeshWeaver.Mesh;
using MeshWeaver.Graph.Security;
using MeshWeaver.Graph.Retention;
using MeshWeaver.Mesh.Security;
using MeshWeaver.Mesh.Services;
using MeshWeaver.Mesh.Services.LanguageServer;
using MeshWeaver.Messaging;
using MeshWeaver.NuGet;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using MeshWeaver.Compiler;
namespace MeshWeaver.Graph.Configuration;

/// <summary>
/// Extension methods for configuring graph node types and services.
/// </summary>
public static class GraphConfigurationExtensions
{
    /// <param name="builder">The mesh builder</param>
    extension<TBuilder>(TBuilder builder) where TBuilder : MeshBuilder
    {
        /// <summary>
        /// Registers all built-in graph node types and configures graph services.
        /// </summary>
        public TBuilder AddGraph()
        {
            builder
                .AddNodeTypeType()
                .AddCodeType()
                .AddScopeType()
                .AddReleaseType()
                .AddBuildType()
                .AddModuleBuildType()
                .AddMarkdownType()
                // Slide/Deck are NOT built-in any more: the Publish pack owns them as dynamic
                // NodeTypes (Publish/Slide, Publish/Deck) with in-mesh layout areas; V53 retyped
                // every bare instance mesh-wide (#1589). The compiled residue that stays:
                // SlideNodeType/DeckNodeType consts + Matches (persistence parser, export gates),
                // the content records (MarkdownFileParser), DeckSlidesCache (export templates),
                // and SlideShowControl with its Blazor view (the pack emits the control).
                // Comment / TrackedChange stay DECLARED here while the MeshWeaver.Markdown.Collaboration
                // MODULE owns every view and handler. The declaration cannot ride the module: this
                // repository ships _Comment content of its OWN (samples/Graph/Data/FutuRe/…,
                // Doc/DataMesh/CollaborativeEditing/…) and the content gate installs it on a host that
                // cannot reference a plugins-repo module — undeclared, the platform could not install
                // its own content ("NodeType 'Comment' is not registered"). CI caught that; review did
                // not. The rest of the platform-level residue: the records in MeshWeaver.Mesh.Contract,
                // their WithGraphTypes entries, the SatelliteAccessRule registrations below, and the
                // annotations table routing further down. See CommentNodeType.
                .AddCommentType()
                .AddTrackedChangeType()
                .AddRedirectType()
                .AddWhatsNewType()
                .AddAccessAssignmentType()
                // The per-granter mail budget of access-granted notifications (AccessGrantMailBudget).
                .AddAccessGrantMailSlotType()
                .AddPartitionAccessPolicyType()
                .AddUserType()
                .AddVUserType()
                .AddGroupType()
                .AddRoleType()
                .AddGroupMembershipType()
                // Approvals are the node-native `Approvals` package (MeshWeaver.Plugins): the
                // node type and every view are compiled live from its own Source/, so nothing is
                // registered here. The Approval RECORD and the _Approval → annotations satellite
                // mapping stay platform-level in MeshWeaver.Mesh.Contract, which is what keeps
                // approval data deserializing and routing wherever the package is not installed.
                .AddNotificationType()
                .AddNotificationSettingsType()
                .AddNotificationFeaturePreferenceType()
                .AddNotificationAppPreferenceType()
                .AddInboxPreferencesType()
                .AddCompletionMemoryType()
                // NotificationRule/NotificationChannel ride the MeshWeaver.Notifications.Channels
                // MODULE (Modules:Assemblies / AddNotificationChannels()) together with the triage
                // watcher — the bell + deterministic email above stay core. The compiled residue
                // that stays here: the NodeType const classes and NotificationService.HasRoutingRules.
                .AddInvitationType()
                .AddEventSubscriptionType()
                .AddEventFiringClaimType()
                .AddScheduledActionType()   // legacy — kept so existing Admin/ScheduledAction nodes still deserialize + migrate
                .AddEmailType()
                .AddEaCredentialType()
                // Approval step-up receipts + their consumption markers, and IStepUpService —
                // Doc/Architecture/ApprovalStepUp.
                .AddStepUpTypes()
                .AddInstanceSecretType()
                .AddTeamsConversationType()
                .AddGraphSubscriptionType()
                .AddActivityType()
                .AddActivityLogSegmentType()
                .AddUserActivityType()
                // Forward dependency edges Roslyn reads at the end of every NodeType compile —
                // Doc/Architecture/DependencyGraph.
                .AddDependencyEdgeSetType()
                // Durable streams = saved mesh nodes — Doc/Architecture/DurableStreams.
                .AddDurableStreamTypes()
                .AddHomeTabType()
                .AddHomeConfigType()
                .AddAppType()
                // The app directory ({user}/_Apps) + the per-viewer launcher arrangement —
                // MeshWeaver.Plugins Store/AppsOnTheInstance §4. What the home reads: Home:AppSource.
                .AddAppDirectory()
                // Per-user work at logon — the sibling of INodePostCreationHandler for users who
                // already exist. See Doc/Architecture/LogonActions.
                .AddLogonActionType()
                .AddKernel()
                .AddApiTokenType()
                // Non-person principals (Admin/_ServiceIdentity) — Doc/Architecture/ServiceIdentities.
                .AddServiceIdentityType()
                // Declared type-scoped grants (Admin/_GrantRule) — Doc/Architecture/AccessControl.
                .AddGrantRuleType()
                // Account locks (Admin/_AccountLock) — Doc/Architecture/AccountLockout.
                .AddAccountLockType()
                .AddLicenseType()
                .AddMeshWeaverInstanceType()
                .AddMeshDataSourceType()
                .AddPartitionType()
                .AddGlobalSettingsType()
                // The Admin partition root as the Admin app (never an empty Space).
                .AddAdminAppType()
                // Storage bindings ({partition}/_Storage, Admin/_Storage for the instance) + the
                // resolver every storage consumer asks — Doc/Architecture/StorageBindings.
                .AddStorageBindingType();

            // Data-contributed menu entries (UiContribution nodes, #1645) + the mesh-scoped live
            // catalog the menu aggregation maps (one query subscription per silo).
            builder.AddUiContributionType();
            // The action-handler chain (ActionHandlerRule nodes, read live) —
            // Doc/Architecture/ActionLinkContracts.
            builder.AddActionHandlerRuleType();
            builder.ConfigureServices(s => s.AddSingleton<UiContributionCatalog>());
            // Actions packages declare on content FILES (UiContribution, context File) — Doc/GUI/FileActions.
            builder.ConfigureServices(s => s.AddSingleton<MeshWeaver.ContentCollections.IFileActionSource, UiContributionFileActions>());
            // Tabs one package contributes to another package's catalog app (UiContribution, context AppTab).
            builder.ConfigureServices(s => s.AddSingleton<ICatalogAppContributions, CatalogAppContributions>());
            // The inbox's own item handlers — what Delete and Undo mean for the two item types
            // core owns. Every other type's handler arrives with its package (IInboxItemHandler).
            builder.ConfigureServices(s => s
                .AddSingleton<IInboxItemHandler, NotificationInboxItemHandler>()
                .AddSingleton<IInboxItemHandler, EmailInboxItemHandler>());
            // Type-scoped recycle (Admin/_Recycle): every process disposes the live activations it
            // HOSTS of the requested NodeTypes, read from its mesh hub's HostedHubsCollection.
            // Doc/Architecture/StaleStateUntilRecycle → "Recycling a type".
            builder.AddActivationRecycle();
            // #7598 — the read-only token principal audit, run as System for a platform admin.
            builder.AddTokenPrincipalAudit();
            // The installed-module fingerprint (#1644): resolves the mesh's InstalledModuleAssembly
            // set (empty when no modules) — stamped by compile write-backs as CompiledModulesHash.
            builder.ConfigureServices(s => s.AddSingleton(sp => InstalledModulesFingerprint.Live(sp)));
            // The live module swap (policy module-live-update-default): the default update path of
            // every module this process holds in its own load context. Mesh-scoped.
            builder.ConfigureServices(s => s.AddSingleton<ModuleLiveUpdater>());

            // Satellite permission delegation for the annotation satellites. Registered HERE and not
            // with their node types, for the same reason the key protector below is: the node types
            // are optional (they ride the MeshWeaver.Markdown.Collaboration module) and the access rule is
            // NOT. A _Comment / _Tracking row written before the module was delisted must keep
            // delegating its permissions to its MainNode; drop the rule with the node type and those
            // satellites fall through to the default rule instead — a silent access-control change
            // on data that is still there.
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<INodeTypeAccessRule>(sp =>
                    new SatelliteAccessRule(CommentsGate.CommentNodeTypeName, sp.GetRequiredService<IMessageHub>()));
                services.AddSingleton<INodeTypeAccessRule>(sp =>
                    new SatelliteAccessRule(CommentsGate.TrackedChangeNodeTypeName, sp.GetRequiredService<IMessageHub>()));
                return services;
            });

            // Encryption-at-rest for stored credentials: a model provider's ApiKey, a GitHub PAT,
            // the Entra EA credential, the plugin catalog's sync-token signing key. Registered
            // HERE rather than with any one of those, because every one of them is optional and
            // the protector is not — it rode AddModelProviderType(), i.e. AddAI(). That held only
            // while AI shipped in every image; the moment the engine leaves for a module (#2276) a
            // deployment without it would resolve NO protector, and every consumer's optional
            // GetService() null-check would then store its secret in PLAINTEXT without a word.
            //
            // With no master key configured (Ai:KeyProtection:MasterKey) both are pure
            // passthrough, so registering unconditionally changes nothing for a deployment that
            // has not set one. Swap in a KMS/Key Vault IMasterKeyProvider to harden.
            builder.ConfigureServices(s =>
            {
                s.TryAddSingleton<IMasterKeyProvider, ConfigMasterKeyProvider>();
                s.TryAddSingleton<IProviderKeyProtector, ProviderKeyProtector>();
                return s;
            });

            // The static-repo importer runs its bulk create/upsert traffic on a DEDICATED
            // hub (import/{meshHubId}) so it never floods the root mesh hub's action block —
            // the router must stay free (prod 2026-06-11 wedge). Declare its address-type as
            // stream-routed here, where the importer's module is enabled, so the silo's
            // RoutingGrain dispatches to it and its responses route back. See StaticRepoImporter.
            builder.AddStreamRoutedAddressType(StaticRepoImporter.ImportAddressType);

            // Register query routing rules for partition + table resolution
            builder
                // Rule: path/namespace → partition (first path segment)
                .AddQueryRoutingRule(query =>
                {
                    // A multi-path alternation (path:A|B|C) names several partitions: pinning to
                    // the first would drop the rest. Abstain (unpinned) so the provider narrows
                    // to the full set. Only a single partition pins.
                    if (query.Paths is { Count: > 1 })
                    {
                        var partitions = query.PathPartitions();
                        return partitions.Count == 1 ? new QueryRoutingHints { Partition = partitions[0] } : null;
                    }
                    var path = query.Path;
                    if (string.IsNullOrEmpty(path)) return null;
                    var slash = path.IndexOf('/');
                    var firstSeg = slash > 0 ? path[..slash] : path;
                    return string.IsNullOrEmpty(firstSeg) ? null : new QueryRoutingHints { Partition = firstSeg };
                })
                // Rule: nodeType → partition for Admin-only types
                .AddQueryRoutingRule(query =>
                {
                    var nt = query.ExtractNodeType();
                    return nt switch
                    {
                        "Partition" or "Role" or "GlobalSettings" => new QueryRoutingHints { Partition = "Admin" },
                        _ => null
                    };
                })
                // Rule: nodeType → satellite table resolution
                .AddQueryRoutingRule(query =>
                {
                    var nt = query.ExtractNodeType();
                    if (string.IsNullOrEmpty(nt)) return null;
                    var table = nt switch
                    {
                        "AccessAssignment" => "access",
                        "Thread" or "ThreadMessage" => "threads",
                        "Activity" or "ActivityLog" => "activities",
                        "UserActivity" => "user_activities",
                        "Comment" => "annotations",
                        "TrackedChange" or "Approval" => "annotations",
                        StorageBindingPaths.NodeType => StorageBindingPaths.Table,
                        _ => null
                    };
                    return table != null ? new QueryRoutingHints { Table = table } : null;
                });

            // Register Graph content types in the type registry for polymorphic
            // JSON serialization — on the mesh hub AND on every per-node hub.
            // The per-node overlay is essential: per-node hubs exchange Graph
            // content types (Code sources, NodeTypeDefinition, activity logs)
            // across hub boundaries, so without the ConfigureDefaultNodeHub
            // overlay those round-trips fail with "type 'X' is not registered in
            // this hub's TypeRegistry".
            builder.ConfigureHub(config => config.WithGraphTypes());
            // Every per-node hub gets MeshDataSource + Overview/Thumbnail/Settings/Search
            // as a baseline. Compiled NodeType HubConfigurations layer on top
            // (AddMeshDataSource is idempotent via its marker; WithView overrides
            // the default Overview/Settings when the NodeType provides its own).
            // Without this, per-instance hubs that activate before their NodeType
            // is compiled (or whose NodeType never compiles — seeded test definitions,
            // framework types that don't ship a Configuration string) get no
            // GetDataRequest handler at all → GetDataRequest returns NotFound,
            // ReadNodeAsync returns null. Repro: FileSystem_Organizations,
            // LinkedInProfile_NodeType_CompilesAndRendersOverview.
            builder.ConfigureDefaultNodeHub(config => config
                .WithGraphTypes()
                .AddDefaultLayoutAreas()
                // The Storage settings tab of a partition root (Update on the root).
                .AddPartitionStorageSettingsTab()
                // "Invite people" node-menu item on a Space + the invite form area it opens. The
                // provider self-gates (Space + Update), so it's inert on non-Space nodes.
                .AddLayout(layout => layout
                    .WithView(SpaceInviteLayoutArea.AreaName, SpaceInviteLayoutArea.Render))
                // Owner-injection at the sync chokepoint: lets SynchronizationStream.Update resolve the
                // node OWNER (CreatedBy) from the node already in its Current when no live/creation
                // context survives — the cold-start FIRST-write race (the owning hub establishes its
                // standing identity asynchronously). Per-node hub so Host.ServiceProvider has it.
                .WithServices(services =>
                {
                    services.AddSingleton<MeshWeaver.Data.Serialization.IStreamOwnerResolver,
                        MeshNodeStreamOwnerResolver>();
                    services.TryAddEnumerable(
                        ServiceDescriptor.Scoped<Mesh.INodeMenuProvider, SpaceInviteMenuProvider>());
                    return services;
                }));

            // Seed the built-in NodeCopy + Mirror script templates as Code MeshNodes
            // at Templates/Import/{NodeCopy,Mirror}. ImportLayoutArea fires
            // ExecuteScriptRequest at these to drive copy / mirror operations.
            // Stateless static helper, no DI provider — see
            // Doc/Architecture/AsynchronousCalls.md → "Static handlers compose".
            builder.AddMeshNodes(GraphImportTemplates.GetStaticNodes());

            // …and the access grant that lets an ordinary (non-admin) user actually RUN them.
            // ExecuteScriptRequest is gated on Permission.Execute on the template's own path, so
            // without this every non-admin's node copy failed "lacks Execute permission on
            // Templates/Import/NodeCopy" (issue #423). Seeded here, next to the nodes it guards,
            // because those nodes are in-memory statics that never reach Postgres — so a
            // migration could not cover them. IfAbsent: AddMarkdownExport() seeds the same
            // partition-level grant, and either call alone must land it exactly once.
            builder.AddMeshNodesIfAbsent(ScriptTemplates.PublicExecuteGrant());

            // Register services that don't need hub-level dependencies at the mesh level
            builder.ConfigureServices(services =>
            {
                // Content-integrity guard (app-integrity, not security — registered with
                // AddGraph, independent of AddRowLevelSecurity): rejects Create/Update of a
                // built-in-NodeType node whose Content carries a '$type' discriminator no
                // registry will ever resolve. Without it, such content persists verbatim
                // and every later load degrades it to an untyped JsonElement — the node
                // renders empty and cannot be edited (prod 2026-06-12: agent-authored
                // Markdown nodes with '$type': 'MarkdownConfiguration'). Scoped, like the
                // security validators: each hub scope resolves it with that hub's
                // IMessageHub, so the registry checked is the validating hub's own chain.
                services.AddScoped<INodeValidator, Security.ContentDiscriminatorValidator>();

                // …and its companion, which asks the OTHER half of "can a reader ever materialise
                // this?": not whether the content's own $type resolves here, but whether the
                // payload BINDS to the content type the node's NodeType declares — read off the
                // mesh-wide IMeshContentTypeRegistry, so it answers for an in-mesh compiled type
                // too (the discriminator guard exempts those by construction). A member holding a
                // value its declaration contradicts, and content NONE of whose members the
                // declared type knows, were both stored verbatim and then read as an empty node on
                // every consumer — Systemorph/MeshWeaver#4601, and the birth of the payload in
                // #4600. Same scope and lifetime as the guard above.
                services.AddScoped<INodeValidator, Security.ContentSchemaValidator>();

                // Configurable data retention (Doc/Architecture/DataRetention): finished
                // activities, version history and log-entry rows older than the declared windows
                // (Retention:* — the deployment record's config, per-partition rules over it) are
                // removed by a bounded, scheduled sweep.
                services.AddDataRetention();

                // 🚨 THE partition teardown, registered ONCE and matching every partition ROOT
                // structurally (#3436) — the deletion-side mirror of the single, centralized
                // OwnsPartitionProvisioningValidator. It used to be registered PER NODETYPE at
                // AddSpaceType ("Space") and AddUserType ("User"), which meant a partition root
                // of any other type deleted its nodes and silently kept its Postgres schema and
                // its Admin/Partition definition. The victims were Store/Plugin roots — an
                // IN-MESH NodeType, declared in package content, which no src/-side registration
                // and no NodeTypeDefinition.OwnsPartition scan could have enumerated (it does not
                // set OwnsPartition at all: the package installer provisions its schema). One
                // structural registration covers every type, including one installed after boot.
                services.AddSingleton<INodePostDeletionHandler>(sp =>
                    new PartitionDropPostDeletionHandler(
                        sp.GetRequiredService<IMessageHub>(),
                        sp.GetService<ILoggerFactory>()
                            ?.CreateLogger<PartitionDropPostDeletionHandler>()));
                // …and the verb for a partition that teardown never reached (#5073): deleting the
                // Admin/Partition RECORD of a partition whose root is gone — or was re-healed as an
                // ownerless shell — finishes its teardown with the same drop. A pre-#3436 delete
                // left the schema, its rows and this record behind; the bootstrap then re-rooted it
                // on the first child write, so every instrument reported it live and the bake sweep
                // compiled its NodeTypes on every roll. Only for a STRANDED partition — a live,
                // owned one keeps its store when its record is deleted. A DELETE VALIDATOR, not a
                // post-deletion handler: the drop runs before the record goes, and a drop that
                // fails refuses the delete so the record — the only retry handle — stays.
                services.AddScoped<INodeValidator, Security.StrandedPartitionTeardownValidator>();
                // …and the gate that refuses to start a mesh whose handler set does NOT cover an
                // arbitrary partition root. Its probe carries a NodeType no registration can have
                // enumerated, so a regression to per-type keying reds at boot instead of after
                // the next space deletion. See PartitionTeardownCoverageGate.
                services.AddHostedService<PartitionTeardownCoverageGate>();
                // …and its CREATION-side twin: a top-level instance of a partition-owning type
                // declared in mesh CONTENT (Crm/Client) gets what a Space's creator gets — the
                // Admin grant and its Admin/Partition definition. Structural for the same reason:
                // no src/ registration can name a type a package declares.
                services.AddSingleton<INodePostCreationHandler>(sp =>
                    new InMeshPartitionOwnerPostCreationHandler(
                        sp.GetRequiredService<IMessageHub>(),
                        sp.GetService<ILoggerFactory>()
                            ?.CreateLogger<InMeshPartitionOwnerPostCreationHandler>()));

                // Write-boundary guard for the OTHER collision class in the same family
                // (#2160/#2161/#2162, #2245, #2358): a NodeType declaration (Content IS a
                // NodeTypeDefinition) must never also claim, via its own MeshNode.NodeType, to
                // be an INSTANCE of a type. #2245 retyped the three known offenders and added a
                // static ratchet test, but nothing stopped a FUTURE create/update (a repair
                // path, a plugin install) from reintroducing the same collision at runtime,
                // where a static-registration-only ratchet cannot see it. Stateless, like
                // CodeNodeSegmentNameValidator below.
                services.AddScoped<INodeValidator, Security.NodeTypeDeclarationSelfTypingValidator>();

                // The authoring gate for NodeTypeDefinition.InstanceLocations (#3039): a declaration
                // of where a type's instances live is refused for every type the permission fold
                // enumerates mesh-wide (NeverNarrowedNodeTypes — the SAME set the storage planner
                // refuses at query time), naming the reason, so the mistake is a red import rather
                // than an inert declaration. Scoped, like the other content-integrity validators.
                services.AddScoped<INodeValidator, Security.InstanceLocationDeclarationValidator>();

                // The nodeType → instance-locations projection the storage layer narrows an
                // unanchored nodeType:X fan-out with (#3039; the planner is in MeshWeaver.Plugins and
                // resolves INodeTypeInstanceLocations with GetService, so this registration is what
                // arms it). One per mesh: the static fold plus the live definitions on this process.
                services.AddSingleton<NodeTypeInstanceLocations>();

                // A recycle wave shares each dependency-network read while it is in flight (#6520).
                services.AddSingleton<RecycleCascadeReads>();
                services.AddSingleton<INodeTypeInstanceLocations>(sp =>
                    sp.GetRequiredService<NodeTypeInstanceLocations>());

                // The UPDATE-path half of the NodeType existence rule (#2993). The create path
                // has always refused a NodeType that names nothing; update refused nothing, so
                // `update` was a supported route to CREATE a node whose type resolves to nothing —
                // which has no per-node hub, reads as Unavailable rather than failing, and renders
                // empty with nothing naming why (prod: rbuergi/_Draft/Globex_TeamProposalQA,
                // nodeType 'EmailDraft'). It judges a CHANGE of NodeType, never a state, so the
                // one repair route for an already-mistyped node (a full-node update naming a type
                // that DOES resolve — `patch` refuses nodeType outright) stays open. Scoped, like
                // the other content-integrity validators: each hub scope resolves it with that
                // hub's IMessageHub.
                services.AddScoped<INodeValidator, Security.DanglingNodeTypeValidator>();

                // 🚨 The content half of that same rule, and the reason the guard above could be
                // green while the defect shipped: "a node exists at the type's path" was the WHOLE
                // predicate, so a write naming a path a Store/Plugin root occupies (the bare
                // `Feedback`, whose declaration is `Feedback/Feedback`) was ACCEPTED here and then
                // REFUSED by activation, which has applied the content test since #2245 — so the
                // instance binds the OCCUPANT's hub configuration (or the collision overlay) and
                // serves the diagnostic instead of its type's views (#5008/#2231). The row still
                // reads; it is the hub that is wrong.
                // NodeTypeResolution cannot name NodeTypeDefinition — Graph.Contract references
                // Mesh.Contract, not the reverse — so the layer that owns the record supplies the
                // test through this seam. Scoped for the same reason the validator above is: it
                // reads a stored $type through the hub's OWN TypeRegistry, so it must be the hub
                // doing the asking — a singleton would pin one hub's registry (and one hub's
                // lifetime) for every scope. The predicate is shared verbatim with the activation
                // boundary's ProbeCollision.
                services.AddScoped<INodeTypeDeclarationProbe, NodeTypeDeclarationProbe>();

                // The RETROACTIVE half of the same fix (#2425/#2506): the validator above only
                // refuses NEW writes, and #2245 only fixed the STATIC registrations — a
                // declaration row PERSISTED self-typed before either landed keeps answering its
                // own instance query forever (prod: ~600 UserIdentityCache errors/hour on an
                // image already carrying both). This startup pass retypes such durable rows at
                // the storage seam (the serve path cannot reach them — the static claim shadows
                // the row, #2534), using the validator's own predicate so guard and repair can
                // never drift apart. One batched read per boot; writes nothing on a healthy
                // store.
                services.AddHostedService<Security.SelfTypedDeclarationDurableRepair>();

                // Keeps the batch bake's "the union is every Code node" claim true BY
                // CONSTRUCTION (issue #1235): a Code node named after a code-table routing
                // segment (Source/Test) lands in the code table but has a namespace that
                // carries no such segment, so no global source query can ever see it — while
                // a `shared=@X/Source` reference still selects it, yielding a PARTIAL source
                // set and a false CS0103. Stateless integrity rule, no hub dependency.
                services.AddScoped<INodeValidator, CodeNodeSegmentNameValidator>();

                // Keeps an icon that could only be active content out of the store (the write-side
                // second line behind the inert-image renderers): an inline SVG must parse and hold
                // drawing content only, a URL must be http(s)/relative/content:, a data: URI raster
                // or a clean SVG. Judges a CHANGE of icon, so a node whose stored icon predates the
                // rule stays editable. Stateless, like the guard above. See IconSafety.
                services.AddScoped<INodeValidator, Security.IconMarkupValidator>();

                // Keeps a membership or grant from naming a subject that does not exist EXACTLY: the
                // permission fold matches subjects ordinally, so `member: "MaxMuster"` for the account
                // `maxmuster` was accepted and conferred nothing, silently. Refuses at the add, naming
                // the id that does exist. Judges a CHANGE of subject; the platform's own writers
                // (System, hub, no context) are exempt. See AccessSubjectExistenceValidator.
                services.AddScoped<INodeValidator, Security.AccessSubjectExistenceValidator>();

                // Keeps a PartitionAccessPolicy out of any place the permission fold never reads (a
                // satellite namespace, or an id other than `_Policy`): stored there, a restriction such
                // as BreaksInheritance was silently ignored. Stateless. See PolicyPlacementValidator.
                services.AddScoped<INodeValidator, Security.PolicyPlacementValidator>();

                // A PartitionAccessPolicy is CREATE-ONLY: the one check every write that commits into
                // an owner meets, at the commit point (IEntityCommitGuard). Stateless. See PolicyCommitGuard.
                services.AddSingleton<MeshWeaver.Mesh.IEntityCommitGuard, Security.PolicyCommitGuard>();

                // A page's stored rendering never outlives the text it was made from, whichever route
                // changes the text. See StoredRenderingCompletion.
                services.AddSingleton<MeshWeaver.Mesh.IEntityCommitCompletion, StoredRenderingCompletion>();

                // An API token's principal is bound to the caller that writes it, at the commit point
                // every routed write meets. See ApiTokenPrincipalBinding.
                services.AddSingleton<MeshWeaver.Mesh.IEntityCommitGuard, Security.ApiTokenPrincipalCommitGuard>();
                // An update never repoints a satellite's main node, at the commit point every routed write
                // meets — the satellite rule's update half. See SatelliteMainNodeCommitGuard.
                services.AddSingleton<MeshWeaver.Mesh.IEntityCommitGuard, Security.SatelliteMainNodeCommitGuard>();
                // A scoped API token never rewrites a node into, out of, or as a token record — judged
                // against the merged entity, so a retype INTO ApiToken is seen. See ApiTokenRecordCommitGuard.
                services.AddSingleton<MeshWeaver.Mesh.IEntityCommitGuard, Security.ApiTokenRecordCommitGuard>();

                // The create BOUNDARY's half of CreatableTypes (#4077). Until this, a parent
                // NodeType's whitelist was honoured by the Create FORM alone and the write boundary
                // asked nothing about it — so a direct CreateNodeRequest, an agent tool call, or a
                // forged `/data/{form}/type` value wrote any type the parent did not list. It is a
                // NO-OP unless the parent's type declares CreatableTypes, and it exempts the
                // platform's own writers (system / hub identity: installer, GitSync, migrations),
                // which is both why no import that is legal today starts failing and why the bulk
                // fan-out pays no read. Scoped, like the other content-integrity validators.
                services.AddScoped<INodeValidator, CreatableTypesCreationValidator>();

                // Instance secrets are written only through the InstanceSecrets verbs (rights,
                // slot and encryption checked, then written as system); a direct write is refused.
                services.AddScoped<INodeValidator, InstanceSecretWriteGuard>();

                // A create may not bring a field its type declares STAMPED — only the node's own hub
                // writes it, once the node exists (the update half is the node hub's delivery guard,
                // StampedFields.AddStampedFieldGuard). Doc/Architecture/StampedFields.
                services.AddScoped<INodeValidator, Security.StampedFieldCreateValidator>();

                // A service principal never holds platform administration: no Admin-partition grant
                // may name one, and a service caller writes nothing in the Admin partition.
                services.AddScoped<INodeValidator, Security.ServicePrincipalAdminGuard>();

                // An account lock names a person at its own path, and a lock in force never names a
                // platform administrator nor its own writer — Doc/Architecture/AccountLockout.
                services.AddScoped<INodeValidator, Security.AccountLockWriteGuard>();
                // …and only System commits a CHANGE to one (the verbs Lock/Unlock, after their platform-
                // administrator check), at the commit point every routed write meets. See AccountLockCommitGuard.
                services.AddSingleton<MeshWeaver.Mesh.IEntityCommitGuard, Security.AccountLockCommitGuard>();
                // Only a platform administrator decides which instance signs in as a service identity.
                services.AddSingleton<MeshWeaver.Mesh.IEntityCommitGuard, Security.ServiceIdentityLinkCommitGuard>();

                // Delivery for the compile pipeline's parked-failure bell. The pipeline lives in
                // MeshWeaver.Compiler and cannot reference NotificationService (it reads the
                // Notification* node types), so it resolves this seam optionally — registered
                // HERE, with AddGraph, because the notification model is what AddGraph brings.
                services.AddSingleton<ICompileFailureNotifier, CompileFailureNotifier>();

                // 🚨 #4469 — the same shape, for the OTHER direction of the compile's ignorance.
                // A NodeType parked on CS0246 for a symbol whose source node an import could not
                // write had nothing anywhere connecting the error to the import that produced the
                // state (memex.systemorph.com, 2026-09-15: one NUL byte, five Hosting NodeTypes,
                // no instance action on the control instance for an evening). The importer records
                // the refusal per node; this seam is how the compile pipeline READS it without a
                // reference to MeshWeaver.Graph, which references IT.
                services.AddSingleton<IPartitionImportRefusals>(sp =>
                    new StaticRepoImportRefusals(
                        sp.GetRequiredService<IMessageHub>(),
                        sp.GetService<ILogger<StaticRepoImportRefusals>>()));

                // Register compilation cache options
                services.AddOptions<CompilationCacheOptions>();

                // Register compilation cache service
                services.AddSingleton<ICompilationCacheService, CompilationCacheService>();
                // Shared by every compiler hub; capture cascades enqueue at most once per mesh root.
                services.AddSingleton<EmitReferenceCaptureReservation>();

                // Mesh-scoped Open Graph link-preview reader for the OgCard layout area:
                // one promise-cached fetch per external URL, replayed to every card render.
                // The named client keeps auto-redirects OFF — an og fetch follows markdown-
                // authored URLs, and a public target 302-ing to a private/metadata address must
                // not be silently followed (the DNS-side gate in the service vets only the
                // original host). A redirecting page degrades to the URL-only fallback card.
                services.AddHttpClient(OpenGraphPreviewService.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() =>
                        new HttpClientHandler { AllowAutoRedirect = false });
                services.AddSingleton<OpenGraphPreviewService>();

                // NuGet package resolver for #r "nuget:..." directives
                services.AddNuGetResolver();

                // Make this assembly visible to kernel scripts so the
                // NodeCopy + Mirror templates can resolve types from
                // MeshWeaver.Graph (NodeCopyHelper, …) without depending
                // on AppDomain having eagerly loaded them.
                services.AddSingleton(new MeshWeaver.Kernel.Hub.KernelScriptAssembly(
                    typeof(GraphImportTemplates).Assembly));

                // The pack-scripting seam (issue #1649): per-session resolution of every
                // `cellSurface: true` NodeType's current baked assembly for kernel cells.
                services.AddSingleton<MeshWeaver.Kernel.Hub.ICellSurfaceAssemblyProvider,
                    CellSurfaceAssemblyProvider>();

                // Mesh-scoped report ledger for adopt-time identity refusals (#5066): every
                // guarded load path — the cell surface above, the schema probes, the data-model
                // area, the contract handler — logs through it, at a level decided by whether a
                // local compile heals the refusal, once per (site, type, record identity).
                // Registered at MESH level (not on the mesh hub) because the cell surface is
                // resolved from the kernel's hub. Instance map only — no static state.
                services.AddSingleton<NodeTypeAdoptionRefusalLog>();

                return services;
            });


            // Configure mesh hub with views and hub-level services
            // Note: MeshDataSource is added automatically via NodeTypeService.WrapWithMeshDataSource
            // Node types are compiled on-demand via IMeshNodeCompilationService.
            // MeshCatalog loads NodeTypeConfiguration from compiled assemblies when nodes are accessed.
            // Content collections should be configured by the caller (e.g., MemexConfiguration.ConfigureMemexMesh).
            // 🚨 The node-type icons are a BUILD ASSET, not mesh content (issue #587). They are SVGs
            // compiled into this assembly: identical in every deployment, carrying no user or
            // partition data, and needed before any identity exists — the login page, the nav and
            // every anonymous card render them. So they are published on the public /static route
            // as a StaticAssetMount, read straight out of the assembly manifest with no hub, no
            // content service and no permission check, which is what lets /static stay entirely
            // free of access control. Every /static/NodeTypeIcons/*.svg URL in the product (and in
            // the icons persisted on nodes) keeps resolving, unchanged.
            builder.ConfigureServices(services => services.AddSingleton(
                new StaticAssetMount("NodeTypeIcons",
                    typeof(GraphConfigurationExtensions).Assembly, "MeshWeaver.Graph.Icons")));

            builder.ConfigureHub(config => config
                .AddDefaultLayoutAreas()
                .AddContentCollections()
                // The same icons as an in-mesh collection: it backs listings (the icon picker) and
                // content reads. It is deliberately NOT declared IsStatic — the HTTP surface for
                // these files is the build-asset mount above, not the content route.
                .AddEmbeddedResourceContentCollection("NodeTypeIcons",
                    typeof(GraphConfigurationExtensions).Assembly, "Icons")
                // High-level subtree-copy operation. Relays NodeCopyDispatchRequest
                // through the Templates/Import/NodeCopy script template via
                // ScriptDispatch.RelayToScript so callers see request/response
                // semantics while the work runs as an Activity (live progress,
                // cancellation via RequestedStatus). Same shape as
                // ExportDocumentRequest. The legacy CopyNodeRequest stays for
                // single-node / move-internal paths.
                .AddNodeCopyDispatchHandler()
                .WithServices(services =>
                {
                    // Register MeshNodeCompilationService as both concrete and interface
                    // for callers that need the concrete CompileAndGetConfigurations entry point.
                    services.AddSingleton<MeshNodeCompilationService>();
                    services.AddSingleton<IMeshNodeCompilationService>(sp => sp.GetRequiredService<MeshNodeCompilationService>());
                    // MeshWeaver#9803 — the validators a compiled NodeType declares ([NodeTypeValidator]),
                    // written by the compiler when it loads a build, read by the create chain.
                    services.TryAddSingleton<NodeTypeValidatorRegistry>();
                    // 🅿️ Mesh-scoped park registry — one shared instance across every per-NodeType
                    // hub. Contains a broken NodeType: a terminal compile failure parks (bounded +
                    // terminal) so it can't drive an unbounded recompile storm, and emits one
                    // user-visible notification. Instance maps only — no static state. See
                    // NodeTypeCompileParkRegistry + InstallCompileWatcher's parked short-circuit.
                    services.AddSingleton<NodeTypeCompileParkRegistry>();
                    // Mesh-scoped adoption interlock (#1763): a prebuilt adoption ACTIVATES
                    // the NodeType hub it is about to stamp, and that activation is what arms
                    // the first-build kickoff — so without this the seeder's own probe started
                    // the Roslyn compile the adoption exists to avoid, and the fresh compile
                    // overwrote the adopted build milliseconds later. Instance maps only.
                    services.AddSingleton<NodeTypeAdoptionRegistry>();
                    // Mesh-scoped spacing for the compilation-overlay self-heal. A self-heal
                    // disposes the very hub that holds its watcher, so without memory that
                    // outlives the recycle a pair whose re-enrichment keeps faulting would
                    // re-arm at the first rung for ever. See OverlayHealBudget + issue #1814.
                    services.AddSingleton<OverlayHealBudget>();
                    // 🅿️ Deleting a NodeType clears its parked compile failure — the registry is
                    // keyed by PATH and outlives the node, so without this a delete+recreate at
                    // the same path started parked and never compiled (only a restart healed).
                    services.AddSingleton<INodePostDeletionHandler>(sp =>
                        new NodeTypeUnparkPostDeletionHandler(
                            sp.GetRequiredService<NodeTypeCompileParkRegistry>(),
                            sp.GetService<ILoggerFactory>()
                                ?.CreateLogger<NodeTypeUnparkPostDeletionHandler>()));
                    // Stage-1 LSP language services over a NodeType's live CSharpCompilation
                    // — hover, completion, diagnostics, speculative pre-flight checks. Consumed
                    // by the Lsp* MCP tools + the agents' Lsp plugin (the /code skill's pre-flight). SpeculativeCompilation
                    // needs the NuGet resolver to handle #r directives in proposed source.
                    services.AddSingleton<SpeculativeCompilation>();
                    services.AddSingleton<IMeshLanguageService, MeshNodeLanguageService>();
                    services.AddSingleton<INodeConfigurationResolver, NodeConfigurationResolver>();
                    services.AddSingleton<IMeshNodeHubFactory, MeshNodeHubFactory>();
                    // Synced-query / namespace-bounded creatable-types lookup.
                    services.AddSingleton<ICreatableTypesProvider, CreatableTypesProvider>();
                    // Replay-cached PartitionDefinition lookups, used by
                    // CodeNodeType.HandleExecuteScript to resolve
                    // PartitionDefinition.DefaultActivityParentPath without
                    // bridging an async catalog query into the sync handler.
                    services.AddSingleton<PartitionRegistry>();
                    // RecentlyDeletedRegistry is registered at the MESH ROOT (MeshBuilder.Register)
                    // — NOT here. A hub-level registration created a second instance, and the
                    // SubtreeDeletionGuardStorageAdapter (persistence container) then guarded a
                    // registry no delete handler ever opened a scope on (#839). Hub SPs fall back
                    // to the root, so consumers here resolve the shared root instance.
                    // Mesh-scoped deck sibling-slide cache: one shared, replayed sibling
                    // query per deck so slide navigation never re-runs the query per
                    // slide render (see DeckSlidesCache).
                    services.AddSingleton<IDeckSlidesCache, DeckSlidesCache>();
                    return services;
                })
                .WithHandler<GetDataRequest>(HandleNodeTypeRequest));

            return builder;
        }

    }

    /// <summary>
    /// Handles GetDataRequest for NodeTypeReference.
    /// Returns CodeConfiguration from the node's partition.
    /// Sync handler — composes via <c>IObservable</c>; no <c>await</c>.
    /// </summary>
    private static IMessageDelivery HandleNodeTypeRequest(
        IMessageHub hub,
        IMessageDelivery<GetDataRequest> request)
    {
        // Only handle NodeTypeReference, let other references pass through
        if (request.Message.Reference is not NodeTypeReference)
            return request;

        var meshQuery = hub.ServiceProvider.GetRequiredService<IMeshService>();
        var nodeTypePath = hub.Address.ToString();
        var codeParentPath = $"{nodeTypePath}/{CodeNodeType.SourceSubNamespace}";

        meshQuery
            .Query<MeshNode>(MeshQueryRequest.FromQuery(
                $"namespace:{codeParentPath} scope:subtree"))
            .Take(1).Timeout(TimeSpan.FromSeconds(30))
            .Select(change => change.Items
                .Select(n => n.Content)
                .OfType<CodeConfiguration>()
                .FirstOrDefault())
            .Subscribe(
                codeFile => hub.Post(
                    new GetDataResponse(codeFile, hub.Version),
                    o => o.ResponseFor(request)),
                ex => hub.Post(
                    new GetDataResponse(null, 0) { Error = ex.Message },
                    o => o.ResponseFor(request)));

        return request.Processed();
    }
}
