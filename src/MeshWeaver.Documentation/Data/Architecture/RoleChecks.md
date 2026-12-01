---
Name: Role Checks
Category: Documentation
Description: hub.HoldsRole — the live "does this viewer hold role R at path P?" answer, read from the same fold the permissions come from, and how a business process gates its moves on it.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="8" r="4"/><path d="M4 21v-1a6 6 0 0 1 12 0v1"/><path d="m16 11 2 2 4-4"/></svg>
---

# Role Checks

A permission says what a viewer may do to a node: read it, update it, delete it. A **role** says what the viewer
**is** on it: the Underwriter on this cedent, the Pricer on this desk. A business step that only an Underwriter
may take, such as binding a submission, asks the role question. Two underwriters and a broker may all hold
Update on the submission, but only the underwriters may bind it.

```csharp
// live: re-emits on every grant, deny, membership, policy or lock change
IObservable<bool> held = hub.HoldsRole(nodePath, "Underwriter");                 // the current viewer
IObservable<bool> held = hub.HoldsRole(nodePath, userId, "Underwriter");         // an explicit identity
IObservable<bool> any  = hub.HoldsAnyRole(nodePath, userId, ["Underwriter", "Pricer"]);   // any-of
```

## One fold, never two

`HoldsRole` reads the **same role fold** as `GetEffectivePermissions` (`PermissionEvaluator.ObserveRoleFold`). The
permission fold turns that role set into permissions; `HoldsRole` asks whether the role is in it. Both consume the
same observable, so a role check and a permission check cannot disagree about which grant applies:

| Input | What it does to a held role |
|---|---|
| A grant on the node's own scope | Held there and below. |
| A grant on an ancestor | Held below when the role is inheritable (`Role.IsInheritable`, default `true`). A role declared `isInheritable: false` is held only on the scope it was assigned on. |
| A grant on a sibling or another partition | Not held. Only the target path's own scope chain is consulted. |
| `Denied` at or below a grant | Not held from that scope down. Denied wins. |
| A `_Policy` that breaks inheritance | Clears what came from above it. |
| A `_Policy` permission cap | No effect. A cap limits permissions, not roles. |
| A group grant | Held by the group's members, transitively, wherever the group lives. |
| A grant to `Public` | Held by every signed-in viewer, as the permission fold ORs the Public leg in. |
| An account lock | Nothing is held. |
| A role id no `Role` node declares | Never held. An undeclared custom role confers nothing, in both folds. |
| A same-id `Role` node somewhere else | No effect. A role is resolved by the path that declares it (below), never by the first same-id node in the mesh. |

`System` holds every role, as it holds every permission. The cache hydrator and a hub credential hold none. On an
instance with `Access:DenyAnonymous`, a logged-out viewer holds none.

## Where the answer comes from

`AddRowLevelSecurity()` configures both delegates on a hub: the `EffectivePermissionsDelegate` and the
`HeldRoleDelegate`. A hub built without it, such as a session hub or an execution hub, falls back to the
**mesh hub's** role delegate. It never falls back to the ungated default. Only a mesh built with no RLS at all
answers `true` everywhere, matching its `Permission.All`.

## Declaring a role

A custom role is **content**, never derived (policy `declared-not-derived`): a `Role` node at `Role/{id}`. A package
that needs one ships it, and a grant names it in an `AccessAssignment`:

```json
{ "id": "Underwriter", "namespace": "Role", "nodeType": "Role",
  "content": { "$type": "Role", "id": "Underwriter", "displayName": "Underwriter", "permissions": "Read" } }
```

```json
{ "id": "anna_Access", "namespace": "CedentA/_Access", "nodeType": "AccessAssignment",
  "content": { "$type": "AccessAssignment", "accessObject": "anna",
               "roles": [ { "role": "Underwriter" } ] } }
```

### Which declaration a grant gets

A `Role` node can be created wherever its author may create nodes, a user's own home included, so a role is resolved
by the PATH of the node that declares it, never by the first node in the mesh whose id matches
(`RoleResolution`, MeshWeaver.Mesh.Contract). For the role reference a grant carries:

1. **A built-in id** (`Admin`, `Editor`, `Viewer`, `Commenter`, `PlatformAdmin`) is the built-in role. No node redefines it.
2. **A reference containing `/`** is the declaring node's path, for example `"role": "TimeTracking/TimeTrackingRecorder"`.
   It resolves to that node alone.
3. **A bare id** resolves to the first tier that declares it:
   - `Role/{id}`, the platform role namespace (read-only for every role);
   - a `Role` node declared at or above the grant's scope, the shallowest first.

   A declaration anywhere else never resolves, and a declaration below the grant's scope does not count either. A
   package that declares a role in its own partition and grants it in another one names it by path.

There is no "written by the platform" tier: an import writes every node under the system identity, including from a
repository the partition's owner controls, so `lastModifiedBy` does not say who authored a role.

Ties inside a tier go to the ordinal path order, so the result never depends on query order. When more than one node
declares an id, the evaluator logs a warning naming the chosen path and every other one. Pinned by
`test/MeshWeaver.Graph.Test/RoleResolvedByDeclaringPathTest.cs`.

A role named by path is held only for a check that names the same path: `hub.HoldsRole` compares the move's reference
with the grant's verbatim, so a move that asks for the bare id is not held under a by-path grant, and a bare-id grant
on a cedent does not resolve to a declaration in a package partition. Pinned by
`test/MeshWeaver.Graph.Test/ARoleGrantedByPathTest.cs`, which also shows that a by-path role declaring the Editor set
gives Update on the nodes under the cedent.

Giving a person a role is a grant like any other. It is made through a governed activity or by an admin on that
scope, never in bulk by a package. An instance whose access is decided on its record (a test instance) declares
the grants there instead: [Declared Access Grants](/Doc/Architecture/DeclaredAccessGrants).

## Who holds a role — the lookups

Three live lookups answer the questions a person asks about roles. All three come from the `AccessAssignment` nodes,
and each row's **Holds** column is the `HoldsRole` verdict, so a lookup and a role check always agree.

| Lookup | Where it shows | What it lists |
|---|---|---|
| `hub.GetRoleHolders(scope, roleId?)` | Every node's **Settings → Roles** tab | Every assignment on the scope and above it: **Direct** (assigned here), **Inherited** (assigned on an ancestor) or **Via group G** (a group's grant listed once for the group and once for each member). |
| `hub.GetHoldersOfRole(roleId)` | The **Role node's page** | Every scope the role is assigned on, mesh-wide. |
| `hub.GetRolesOf(userId)` | A **user's `Roles` area** (`/{user}/Roles`) | Every role the user is assigned, directly or through a group, and where. |

A denied assignment appears as a row with **Denied** set, and the subject's **Holds** is false from that scope down.

**Membership is not leaked.** A row is shown only to a viewer who may manage access on its scope. That is the
**Delete** permission, the same right the Access Control page requires before it grants anything. Anyone else gets
no rows and no count: `GetRoleHolders` reports `Visible: false`, and the other two lookups leave those scopes out. A
user always sees their own roles.

🚨 `GetHoldersOfRole` and `GetRolesOf` read every assignment in the mesh, explicitly across partitions. That read
was measured as a slow fan-out (`nodeType:AccessAssignment path:- scope:Subtree`). It is therefore not a fold read and
is not listed in `SecurityQueries.AllShapes`: only these two on-demand pages issue it, through one cached subscription
per process. The permission fold never issues it.

## The Role page: what the role is and what it may do

A `Role` node's page shows the role's name and description, its permissions and whether it is inheritable. It also
shows **what it may do**, beyond the permissions, from the sources the role declares in `Role.UsagesFrom`: node
paths whose `RoleUsages` area (reference id = the role id) lists the steps that require it, generated from their
own definitions. The Process package's `Process/Roles` is such a source and lists every process move that asks for
the role. Below that, the page shows **who holds it**.

## Gating a process move on a role

The Process package (`Process/Guide`) declares a move's roles with `.RequiresRole("Underwriter")`, any-of for
several. The move then:

- **Is not visible** without the role. The … menu and the process page leave it out; it is not shown disabled.
- **Opened directly** at `/{node}/Process/{move}`, its page says which role it needs and shows no button.
- **Is refused on the server.** Taking the move asks `HoldsRole` again for the viewer taking it, so a stale button or
  a posted click is refused by the move's `ROLE-{role}` rule.
- **Follows the grant live.** Granting the role makes the move appear without a reload; revoking it removes it.

## Proven by

`test/MeshWeaver.Graph.Test/HoldsRoleTest.cs` covers these cases: a grant on the node's scope, an inheritable grant
on an ancestor, a grant on another partition, a deny below a grant, a group grant, a non-inheritable role, an
undeclared role, the live flip on grant and revoke on one subscription, and the current-viewer overload under
`TestUsers.DevLogin` personas. The lookups are covered too: they list a granted persona, a group member through
the group, and a denial as a denial; they stop listing a revoked grant; a viewer who may not manage access (no role,
an Underwriter, an admin of another cedent) sees no membership; and a user sees their own roles.
