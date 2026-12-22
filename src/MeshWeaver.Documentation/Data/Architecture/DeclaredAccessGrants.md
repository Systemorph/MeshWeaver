---
Name: Declared Access Grants
Category: Documentation
Description: A deployment record's accessGrants — which subject holds which role on which scope of that one instance — computed into AccessAssignments the permission fold already reads; never stored, never pruned, never touching a governed grant.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/><path d="M9 12h6"/><path d="M12 9v6"/></svg>
---

# Declared Access Grants

Some instances have their access decided **on their deployment record**. A test instance where every member is a
tester is the typical case. On such an instance, who holds which role is part of the instance's declaration, made
by pull request like everything else on the record. A customer instance decides access through governed
activities instead, and its record states no grants.

```json
"accessGrants": [
  { "scope": "/",   "role": "Underwriter", "to": { "allMembers": true } },
  { "scope": "/",   "role": "Underwriter", "to": { "user": "rbuergi" } },
  { "scope": "Widgets", "role": "AvpPricing",      "to": { "group": "WidgetTeam/WidgetTeam" } }
]
```

| Field | Meaning |
|---|---|
| `scope` | `/` (the default) is the instance root; otherwise a node path such as a partition. A path segment may not start with `_`. |
| `role` | A built-in role or one a `Role` node declares. |
| `to` | **Exactly one** of `user` (a user id), `group` (a group path) or `allMembers: true`. |

**Every member** (`allMembers`) means every signed-in, non-virtual user of this instance, and never an anonymous
visitor. It is the platform's `Public` subject, which the permission fold ORs into the roles of every signed-in viewer.

## How it works

1. The record renders `Access__DeclaredGrants__N__Scope|Role|User|Group|AllMembers`
   (`DeploymentPortalConfig.PortalConfig`, on both the Helm and the Aspire route).
2. The portal reads `Access:DeclaredGrants` (`DeclaredAccessGrants.Read`). It turns each valid entry into a
   **computed** `AccessAssignment` at `{scope}/_Access` (`_Access` for the root), served as a static node
   (`IStaticNodeProvider`). Its `governedBy` is `record:Access:DeclaredGrants:{N}`, the provenance
   (`DeclaredAccessGrants.IsRecordOwned`).
3. The permission fold already unions static assignments into every evaluation. A declared grant is therefore a grant
   like any other: it is inherited down the scope, expanded through groups, and subtracted by a `Denied` assignment.
   `hub.HoldsRole`, the permission checks and the role lookups (`Doc/Architecture/RoleChecks`) all answer for it.
   There is one fold and no second evaluator.

## Declared, not derived

The record is the source of truth (policy `declared-not-derived`), and **nothing is written**:

- **Dropped from the record means gone.** An entry the record no longer states is not produced at the next boot.
  There is no stored row to prune, so nothing can outlive the record.
- **Hand-made and governed grants are never touched.** The portal writes no assignment. The broad-grant guard's
  rule that a platform sweep never *writes* a grant therefore holds trivially.
- **An absent role node is not a removal.** A grant to a role id no `Role` node declares confers nothing, because
  the fold ignores an undeclared role. It is reported by name and kept, since a role package installed later declares
  the role. `DeclaredAccessGrants.ObserveProblems(hub)` is live and re-evaluates as the role catalog changes.
- **A malformed entry is refused by name** and grants nothing. An entry is malformed when it has no role, names zero
  or several subjects, has an invalid scope, or grants to `Anonymous`. The refusal is logged as
  `[DeclaredAccessGrants] REFUSED Access:DeclaredGrants:{N}: …`.

**When a change applies.** The grants are read when the portal boots. A record change reaches the pods by a roll,
which boots them from the new render, and a running process keeps the set it booted with. The process-wide security
queries carry the static nodes they were first built with.

**One instance only.** Each portal reads its own record. A grant on one record reaches no other instance, and a record
that states none renders no `Access__DeclaredGrants` key at all.

## The read paths

The C# permission fold (`HoldsRole`, `CheckPermission`, the layout areas and menus) includes declared grants. The
Postgres search projection reads stored rows only, so a declared role's **permissions** do not widen what a SQL search
returns. That direction is fail-closed. Gating process moves by role is unaffected, because the role question is
answered by the fold.

## Proven by

- `test/MeshWeaver.Graph.Test/DeclaredAccessGrantsTest.cs` checks that a declared grant is held by the named user and by
  every member, on every scope below the root, and never by an anonymous visitor. It also checks that an undeclared
  role is refused by name, that malformed entries are refused by name, and that the computed nodes carry their
  provenance.
- `DeclaredAccessGrantsDroppedTest` boots from the next render with the root grants dropped. Those grants are gone,
  the moved grant applies where it moved, and the governed grant is untouched and not record-owned.
- `test/MeshWeaver.Deployment.Contract.Test/AccessGrantsRecordTest.cs` checks that the record's JSON round-trips, that
  both routes render the keys the portal reads, and that another instance's record renders none.

See also: [Role Checks](/Doc/Architecture/RoleChecks) · [Configuring an Instance from Aspire](/Doc/Architecture/ConfiguringAnInstanceFromAspire) (the
record's parity table) · [Declared Not Derived](/Doc/Architecture/DeclaredNotDerived).
