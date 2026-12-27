---
Name: Instance Identity
Category: Architecture
Description: How one instance signs in to another as itself — its registration key buys a one-hour token of a service identity a platform admin linked to it. What it may do, where, how to set it up, how to cut it off, and why no person's token is involved.
Icon: <svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4" width="18" height="12" rx="2"/><path d="M8 20h8"/><path d="M12 16v4"/><circle cx="12" cy="9" r="2"/><path d="M9 13c1-1.5 5-1.5 6 0"/></svg>
---

# Instance Identity

An instance that writes to another instance needs a principal there. Until now it borrowed one: a person
created a token and pasted it into the machine. That was wrong in three ways.

- The machine could do what that **person** may do, no more and no less. A space the person cannot write
  stayed closed to the sync, and every other space the person can write was open to it.
- Every change it made was recorded as that person's.
- It stopped working when the person's token expired, was revoked, or the person left.

An instance now signs in **as itself**. Nobody logs in, and no token is created or pasted.

## The model

| Piece | What it is | Where it lives |
|---|---|---|
| **Registration** | The instance's record and its durable `mwi_` key, issued once when it registered. | `{owner}/MeshWeaverInstance/{id}` on the target; the key, encrypted, in the instance's own Admin partition. |
| **Service identity** | The principal it acts as: `svc-…`. Not a person, never a platform admin. | `Admin/_ServiceIdentity/{svc-id}` on the target. |
| **Link** | `instancePath` on the service identity: the ONE registration that may sign in as it. | The same record. Only a platform admin can write it. |
| **Declared spaces** | Ordinary grants to `svc-…`. Each names a space and a role. | `{space}/_Access/{svc-id}_Access`. |
| **Token** | An ordinary `mw_` service token that ends after one hour. | Only its hash is stored, below the service identity. |

The registration says **which** machine is asking. The service identity says **who** it is here. The grants say
**what** it may do. These three are separate on purpose: registering a machine gives it no rights at all.

🚨 **The link names the record's PATH, not the instance id.** Whoever registers a machine chooses its id, and two
owners can choose the same one. The path contains the owner and is unique.

## What it may do

Grant **Editor** on a space, and the instance can create, read, update and delete everything in it.
In a space nobody granted, it can do what any signed-in caller can: nothing beyond the public baseline.

| Space | With a grant | Without |
|---|---|---|
| An ordinary space | Everything the granted role allows | Nothing |
| A space imported one-way from GitHub | Still **read only** | Nothing |
| The Admin partition | Refused, whatever the grant says | Refused |

**Why GitHub-imported spaces stay read only.** The next import replaces their content with the repository's. A
change written there would be lost without a message. Change the repository instead.

🚨 **Declare spaces, never "everything".** A machine can be lost, sold or handed on. With declared spaces the
damage ends at their edge.

## Setting it up

On the **target** instance, as a platform admin:

1. Check that the machine is registered there. Its registration has a path such as
   `acme/MeshWeaverInstance/workshop-mac`.
2. Open **Admin → People & sign-in → Service identities** and create an identity, for example `Workshop Mac`.
3. On its page, under **Registered instance**, enter the registration's path and save.
4. Under **Access**, grant **Editor** on each space the machine syncs.

On the **machine**, as a platform admin, open the space's **Synchronizations** page. Enter the target's address and
space on the source, then choose **Sign in as this instance** and confirm the target shown. The source then says
**Signs in as: this instance**. To change where it syncs later, switch it back to a token, change it, and choose
**Sign in as this instance** again.

No restart and no login on the machine is needed. The next sync pass signs in by itself, also when nobody has
logged in at that machine since it started.

## What happens on the wire

```
machine                                         target
  │ POST /api/instances/service-token             │
  │ Authorization: Bearer mwi_…                   │
  ├──────────────────────────────────────────────►│ 1. which registration has this key?
  │                                               │ 2. which identity is linked to that path?
  │                                               │ 3. read the identity again, issue a token
  │ { accessToken: mw_…, expiresIn: 3600,         │
  │   identity: svc-workshop-mac }                │
  │◄──────────────────────────────────────────────┤
  │ sync, with Authorization: Bearer mw_…         │ every use re-reads token and identity
```

| Answer | Meaning | What to do |
|---|---|---|
| `200` | Signed in | Nothing |
| `401` | No registration has this key, or it is not a registration key | Register the machine again |
| `403` | The key is fine; no identity, or more than one, is linked to this registration | Link exactly one |
| `429` | This registration asks too often; `Retry-After` says how long to wait | Nothing: the machine waits. If it stays, look for what asks in a loop |
| `503` | The target could not find out | Nothing: the machine retries |

A `429` or a `503` is never a statement about the key. A slow store must not look like a missing registration.

The body may name `scopes` that narrow the token further. The relay link uses `relay`, so its token can open that
connection and read or change nothing.

### How often a machine may ask

Each registration has one allowance for `/api/instances/service-token` and `/api/instances/token` together: **600
requests at once, 120 more per minute**. Past it both routes answer `429` with `Retry-After`. Only a verified key is
counted, under the path of its registration. An unknown key gets `401` first, so it cannot use up a machine's allowance.

A running installation is far below that. Each process keeps its tokens, so it asks for a sync token every 14 minutes and
for a service token every 55. The numbers come from a start: the container registry checks every pull at
`/api/instances/token`, once per repository, and each package bundle is its own repository. That is about 120 requests for
a process that installs everything, and 600 for five of them in the same minute. The 120 per minute carry 60 sync sources
whose sign-in keeps being refused, at two attempts a minute each.

The allowance is counted **per replica of the target**, not across them: a target with three replicas admits up to
three times as much. An operator can change it with `Instances:TokenLimit:Burst` and `Instances:TokenLimit:PerMinute`.

`InstanceSignIn` waits out `Retry-After` and asks again. It sends one request per registration at a time, also after a
wait: callers that need the same token share its answer, the others take their turn. One call waits 60 seconds at most. After that it fails as a
connection problem, not as a refused key, and until the pause is over nothing more is sent for that registration.

## Cutting a machine off

| Do this | Effect | How fast |
|---|---|---|
| **Revoke** the service identity | Every token it holds stops, and no new one is issued. Cannot be undone. | The next request |
| Clear **Registered instance** | No new sign-in. A token already issued runs out. | Up to one hour |
| Disable the registration or its key | As above | Up to one hour |
| Remove a grant | The machine keeps its identity and loses that space | The next request |

When a machine is given to someone else, **revoke**.

## The rules in the code

1. **The key goes only to the host that issued it.** `InstanceSignIn` compares scheme, host and port with the
   address recorded beside the key before it sends anything. A sync source is content that a space editor can
   write, so its address is not trusted. Comparing the stored credential's node path would not be enough: the path
   folds dots and dashes together, so two hosts can share one.
2. **The key travels encrypted.** `https` is required; `http` is accepted for the local machine only. Redirects are
   not followed, because a redirect could carry the key to another host.
3. **Only the key buys a token.** A token presented to the route gets `401`. A leaked token ends with its hour.
4. **The link is checked when the token is written,** not only when the route looked it up. An identity unlinked or
   revoked in between issues nothing.
5. **Only a platform admin can lend the instance's identity to a sync source.** The same goes for changing the
   address, remote space or direction of a source that has it. Otherwise an editor of one space could aim a source at
   another and overwrite it with the machine's rights. `InstanceSyncSignInGuard` judges creating, copying and moving a
   source. `InstanceSyncSignInCommitGuard` judges live edits, which the first one does not see: there only the
   platform itself commits the change. The way in is `InstanceSyncService.UseInstanceIdentity`. It checks the caller,
   and it writes only if the target is still the one the admin confirmed. Pausing the source and switching it back to
   a token stay open to the space's editors.
6. **Only a platform admin can link an instance to an identity.** Editing the Admin partition is not enough:
   `ServiceIdentityLinkCommitGuard` refuses the change, and `ServiceIdentities.LinkInstance` checks the caller and
   writes as the platform. Removing a link is open to every writer of the record, because it only takes access away.
7. **No fallback.** A source set to `Instance` never uses a stored token when the sign-in fails. It stops, says why,
   and tries again.

## Where the code is

| Part | Type |
|---|---|
| The link | `ServiceIdentity.InstancePath`, `ServiceIdentity.AdmitsInstance` |
| The route | `InstanceServiceTokenEndpoints` (`Memex.Portal.Shared`) |
| Issuing | `ApiTokenService.CreateInstanceToken` |
| The limit | `InstanceTokenLimit`, `InstanceTokenAllowance` (`Memex.Portal.Shared`) |
| The calling side | `IInstanceSignIn`, implemented by `InstanceSignIn` (`MeshWeaver.PluginCatalog`) |
| The sync | `InstanceSyncConfig.SignIn`, `InstanceSyncService.RemoteCredential` and `UseInstanceIdentity`, `InstanceSyncSignInGuard`, `InstanceSyncSignInCommitGuard` |
| Who may link | `ServiceIdentityLinkCommitGuard`, `ServicePrincipalAdminGuard` (`MeshWeaver.Graph`) |

`IInstanceSignIn.Token(url)` keeps a token until five minutes before it ends. Callers ask for it on **every** pass and
never store it.

## Tests

| Test | What it proves |
|---|---|
| `InstanceServiceTokenTest` | Create, update and delete in the granted space; refused in another; an unlinked registration, an unknown key and a token are refused; unlinking and revoking |
| `InstanceSignInTest` | The key is sent to no other host; a token is reused and renewed; a refusal is explained without the key |
| `InstanceTokenLimitTest` | Normal use passes; a loop gets `429` with `Retry-After` on both routes; instances do not affect each other; unknown keys count for nobody |
| `InstanceSignInWaitsTest` | A `429` is waited out and asked again; a long pause fails as a connection problem and sends nothing more |
| `InstanceSyncSignInTest` | A sync runs with no stored token and follows a renewed one |
| `InstanceSyncSignInGuardTest` | With real permissions: a space editor can neither lend the instance's identity nor re-aim a source that has it; an admin can lend it, for the target confirmed |

## What it does not do

- **It does not register a machine.** See [Instance Identity and Setup](../InstanceIdentityAndSetup).
- **It does not replace the package registry's sign-in.** That uses the same key for its own short-lived `mwa_` token.
- **It gives no access to the machine.** It is about what the machine may do elsewhere.

## Related

[Service Identities](../ServiceIdentities) · [Remote-Instance Sync](../InstanceSync) · [Instance Key Resolution](../InstanceKeyResolution) · [Access Control](../AccessControl)
