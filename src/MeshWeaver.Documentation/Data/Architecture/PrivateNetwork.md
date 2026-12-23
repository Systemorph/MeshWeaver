---
Name: "The private network: Headscale, and how machines and portals join it"
Category: Documentation
Description: "How a MeshWeaver estate runs one private network between its machines: a Headscale control server behind the cluster ingress, the stock Tailscale client on every device, sign-in for people and one-time keys for servers, MagicDNS names, an ingress bridge that publishes a Mac's local portal at a public name, the sign-in gate that keeps an open local sign-in off every non-local host, and the telemetry Macs send to the control instance over the network."
---

# The private network

An estate's machines (build Macs, people's laptops and phones, and a proxy inside the cluster) join
**one private network**. They reach each other by name, wherever they are, without opening a port
anywhere. The network is the open-source **Headscale** control server plus the stock **Tailscale**
client; traffic is WireGuard, end to end encrypted, and never passes through the control server.

> **Status.** Built and running: the Headscale chart and image, its node pool, the governed `ApplyChart`
> with its DNS step, and the Mac status written from a verified heartbeat (not yet exercised on a
> joined Mac). **In progress:**
> one-time join keys minted by the chart, the tailnet bridge, the portal's sign-in gate for
> non-local hosts, sign-in with Apple as the default in the Apple apps, Apple Intelligence as a Mac's
> default model provider, the OpenTelemetry path and the job queue on a Mac. Each section says which.

## 1. The shape

```mermaid
flowchart TB
    subgraph Cluster["Cluster (AKS)"]
        Ingress["Shared HTTPS ingress<br/>cert-manager TLS"]
        subgraph Pool["Dedicated node pool: network"]
            HS["Headscale<br/>coordination server<br/>sqlite + Noise key on a kept volume"]
            Bridge["Tailnet bridge<br/>reverse proxy + userspace client<br/>(in progress)"]
        end
        Control["Control instance<br/>(Hosting: records, approvals,<br/>heartbeat inbox, fleet watch)"]
    end
    Internet((Internet))
    subgraph Devices["Network members"]
        Mac1["Mac host A<br/>local portal on loopback"]
        Mac2["Mac host B"]
        Laptop["Laptop"]
        Phone["Phone"]
    end
    DERP["DERP relays<br/>(public map today)"]

    Internet -->|"https://#lt;control-server-host#gt;"| Ingress --> HS
    Internet -->|"https://#lt;mac#gt;.#lt;public-domain#gt;"| Ingress --> Bridge
    HS -. "keys, policy, MagicDNS" .- Mac1 & Mac2 & Laptop & Phone & Bridge
    Mac1 <-->|"WireGuard, peer to peer"| Laptop
    Bridge <-->|WireGuard| Mac1
    Mac2 <-.->|"relayed when no direct path"| DERP <-.-> Phone
```

- **Control server.** Headscale runs as ONE replica (`Recreate`) in the control namespace. Its state
  is a sqlite file on a ReadWriteOnce volume that is **kept on uninstall**, because it holds the
  network's Noise private key: losing it un-registers every machine. It sits on its own one-node pool
  (label `workload=network`, taint `network=headscale:NoSchedule`) so a portal restart storm cannot
  starve it. It is plain HTTP inside the cluster with TLS at the ingress, and a `NetworkPolicy` lets
  in only the ingress namespace and lets out only DNS and HTTPS (issuer, DERP map). Chart:
  MeshWeaver.Deploy `deploy/headscale`.
- **Client.** The stock Tailscale app or daemon on every device, pointed at the estate's server
  (`--login-server`, or the `LoginURL` MDM policy). For Headscale 0.29.9 the minimum is v1.80.0.
  Two clients on v1.106 or newer use a hybrid post-quantum handshake (X25519 + ML-KEM-768) by themselves;
  with an older client on either side the pair falls back to the classical one, silently, and no setting
  refuses that. `tailscale status --verbose` (v1.106.4 or newer) marks a pair `hybrid-pq`. Upgrade the
  server before any client: under Headscale older than 0.29.8 a v1.106 client and an older one cannot
  connect at all.
- **Addresses and names.** Each machine gets an address in `100.64.0.0/10` and a MagicDNS name
  `<machine>.<base-domain>`. The base domain is private and is never a public zone. A public name such
  as `<mac>.<public-domain>` is a different thing: an ingress host served through the bridge (§4).
- **Relays (DERP).** Where two machines cannot reach each other directly, traffic relays through a
  DERP server and the relay sees only ciphertext. Today that is Tailscale's public DERP map. Headscale
  embeds its own relay, but STUN needs UDP 3478, which an HTTP ingress cannot carry, so running it is
  a separate change with a `LoadBalancer` Service of its own.
- **Who may reach what.** The HuJSON ACL policy in the chart overlay, reviewed like any other change.
  It starts as "every member's machines reach each other". Servers carry tags (`tag:mac-host`,
  `tag:bridge`) and the policy narrows by tag.

## 2. Joining

People sign in and servers present a key. Nobody types a credential on a server.

```mermaid
sequenceDiagram
    autonumber
    participant D as Device (Tailscale client)
    participant H as Headscale
    participant I as Identity provider (OIDC)
    participant P as Person (browser)
    rect rgba(127,127,127,0.08)
    note over D,P: A person's laptop or phone: OIDC
    D->>H: register (machine key, no auth)
    H-->>D: authURL /register/#lt;request#gt;
    D->>P: open authURL
    P->>H: GET /register/#lt;request#gt;
    H-->>P: redirect to the provider (PKCE)
    P->>I: sign in (the provider's MFA, SSO, passkey)
    I-->>H: /oidc/callback with code
    H->>H: allowed domain/group? then register the machine to that user
    H-->>D: machine authorized, address + MagicDNS name
    end
    rect rgba(127,127,127,0.08)
    note over D,H: A server (Mac host, bridge): one-time pre-auth key (in progress)
    H->>H: chart-declared key, minted into its own Secret (tagged, short expiry)
    D->>H: register with --auth-key
    H-->>D: machine authorized, tagged
    end
```

- **OIDC** registers an admitted account's machine with no admin step (`oidc.allowedDomains`,
  `allowedGroups`). The authorize link a client prints expires after about 15 minutes, and the client
  then asks for a new one.
- **Pre-auth keys (in progress).** The chart declares the keys a release needs. A sidecar mints each
  one into its own Kubernetes Secret, so there is no `kubectl exec` and no new action kind: it rides on
  the governed `ApplyChart`. A Mac host reads its key without printing it. A key in an MDM profile
  (`AuthKey`) is only for unattended servers, never for a profile that reaches a person's device.
- **Managed devices (MDM).** On Apple platforms a managed `com.apple.vpn.managed` payload pre-installs
  the VPN configuration, using the macOS or iOS identifiers of the Tailscale app. Separately, the
  `LoginURL` system policy points the app at the estate's server: a preference-domain profile on
  macOS, AppConfig on iOS and iPadOS, the ADMX on Windows. `AlwaysOn.Enabled` keeps a laptop on the
  network.

## 3. Installing and changing the server

Nobody runs `helm install` by hand. An estate vendors the chart byte-identical into its deployments
repository, writes its overlay (host, ingress class and issuer, OIDC issuer, client and allow-list, Key
Vault names, node pool) and applies it with the governed **`ApplyChart`** instance action from a
`Hosting/ChartRelease` record. The record's optional `host` and `dnsZone` make the approved plan also
write the public DNS record at the shared ingress address, so the name exists before the certificate
is requested. See [/Hosting/PrivateNetwork](/Hosting/PrivateNetwork) for the Hosting half.

The OIDC client secret is a Key Vault object mounted as a **file** through the CSI driver and never
synced into a Kubernetes Secret. A change to the config, or to WHERE the secret comes from (the
`SecretProviderClass` and the secret reference), rolls the pod through checksum annotations. **A new
VALUE in the same Key Vault object does not**: the checksum covers the source, not the value, and
Headscale reads the credential at startup. After rotating the value, roll the pod deliberately through
the governed `ApplyChart`, with a changed `podAnnotations` entry (for example a rotation date) in the
overlay, so the restart is recorded and approved like any other change.

## 4. A Mac's local portal at a public name (in progress)

A Mac's local portal listens on the Mac's loopback only. To answer at `https://<mac>.<public-domain>`
it is reached **through the network**, and the Mac opens no port:

```mermaid
sequenceDiagram
    autonumber
    participant B as Browser or app
    participant G as Cluster ingress (TLS)
    participant R as Tailnet bridge pod
    participant M as Mac host (network member)
    participant L as Mac's local front door (127.0.0.1)
    participant Pt as Local portal
    B->>G: https://#lt;mac#gt;.#lt;public-domain#gt;/...
    G->>R: HTTP, Host = public name
    R->>R: block /dev/* (open sign-in) as defense in depth
    R->>M: over WireGuard to #lt;mac#gt;.#lt;base-domain#gt;
    M->>L: tailnet entry point (ACL: only tag:bridge), marks the request forwarded
    L->>Pt: Host = public name, provenance = tailnet
    Pt->>Pt: sign-in gate (section 5)
    Pt-->>B: page, or sign-in with a configured provider
```

The bridge is a small reverse proxy plus a userspace Tailscale client. It runs on the network node
pool with Headscale and joins with its own pre-auth key. Its public host is a `ChartRelease` with
`host` and `dnsZone`, so the same approved `ApplyChart` writes its DNS record.

## 5. The sign-in gate

The default configuration accepts **any account, but only on localhost**. Any other host must have a
real sign-in provider configured, or the open sign-in is refused (in progress in the portal; the
bridge blocks it as well).

```mermaid
flowchart TD
    Req["Sign-in request"] --> Fwd{"Arrived through the tailnet entry point?"}
    Fwd -- yes --> Cfg
    Fwd -- no --> Local{"Host is localhost or *.localhost,<br/>and, where reached directly, the peer is loopback?"}
    Local -- yes --> Open["Open local sign-in allowed<br/>(development login)"]
    Local -- no --> Cfg{"At least one provider configured<br/>for this host?"}
    Cfg -- no --> Refuse["Refused: configure a provider"]
    Cfg -- yes --> Pick["Person chooses among the configured providers<br/>Microsoft · Google · Apple · LinkedIn"]
    Pick --> First{"A human administrator exists?"}
    First -- no --> Admin["This person becomes global admin<br/>(bootstrap)"]
    First -- yes --> Own{"Own directory gates sign-in?<br/>(Microsoft only, one tenant,<br/>assignment required per Graph)"}
    Own -- "yes: assigned users admitted" --> In
    Own -- no --> Inv{"Invitation-only?"}
    Inv -- yes --> Invited{"Invited?"}
    Invited -- yes --> In["Signed in"]
    Invited -- no --> Closed["Closed: invitation required"]
    Inv -- no --> In
    Admin --> In
```

- **Local is decided by provenance first, then the host.** On a Mac the portal runs inside a local
  VM behind an ingress controller, so every request reaches it from the ingress pod, never from
  loopback, and a userspace network client also delivers network traffic on loopback. So the design
  (in progress) gives network traffic its OWN entry point: the ACL lets only `tag:bridge` reach it,
  it marks every request as forwarded (overwriting whatever the sender claimed), and the open sign-in
  is refused on that provenance **whatever the `Host` header says**. The loopback-only front door
  (bound to `127.0.0.1`) serves the person at the Mac, where browsers resolve `*.localhost` only to
  loopback (RFC 6761). Until that entry point exists, the ACL must not let any member other than the
  bridge reach the Mac's front-door ports: a member that can reach them can send `Host: localhost`.
- **Choosing a provider.** When several are configured, the person picks one. On Apple devices
  **Sign in with Apple** is pre-selected and uses the Apple ID the person is signed in with on the
  device; the choice is remembered per device (in progress in the apps). On a device enrolled in
  Intune with Company Portal, choosing Microsoft signs in silently with the device account through
  Microsoft's Enterprise SSO plug-in.
- **First sign-in becomes global admin, so who can arrive first matters.** The bootstrap promotion
  is the platform's existing rule (`AdministratorProbeService`, `OnboardingGate.Decide`): a seeded
  grant for an identity nobody has signed in as does not count as an administrator. Invitation-only
  does **not** protect that first promotion. It is safe only when the sign-in admits nobody but the
  intended organisation: a single-tenant Microsoft app. A portal whose public host offers Google,
  LinkedIn, Apple or a multi-tenant Microsoft app hands itself to whoever arrives first, so it must
  not be published without a setup link or a record-declared first administrator
  ([First run on a provisioned instance](../FirstRunSetupOnAProvisionedInstance)).
- **After the first administrator.** Admission follows `Features:Onboarding:InvitationOnly`, with
  one exemption: where Microsoft is the only route, the tenant is named and Graph confirms the app
  requires user assignment, every assigned user is admitted without an invitation
  ([Invitation-only onboarding](../InvitationOnlyOnboarding), *Exempt where the instance's own
  directory gates sign-in*). For "first person in, everyone else locked out": a single-tenant
  Microsoft app WITHOUT assignment required, plus `InvitationOnly=true`.
- **General Macs stay open.** The platform ships no organisation-specific default. A Mac's owner
  configures any provider from the catalog, and an estate's own fleet declares its choice in that
  fleet's records and overlays.

## 6. Telemetry over the network

```mermaid
flowchart LR
    subgraph Mac["Mac host"]
        HB["Heartbeat sender<br/>every 30 s, HMAC with the Mac's own secret"]
        Col["OpenTelemetry Collector<br/>hostmetrics + kubeletstats<br/>(in progress)"]
    end
    subgraph Ctl["Control instance"]
        Inbox["Heartbeat inbox<br/>verify, then publish"]
        Status["Ops/Status/#lt;mac#gt;<br/>DeploymentStatus + Host section<br/>staleAfter = 3 × interval"]
        FW["Fleet watch<br/>does not sample mac-host records,<br/>reads the pushed status"]
        OC["Collector → metrics store<br/>(in progress)"]
    end
    HB -->|"over the private network"| Inbox --> Status --> FW
    Col -->|"OTLP/HTTP over the private network,<br/>per-record credential"| OC
```

Built: a verified heartbeat from a `mac-host` record, signed with that record's own secret, writes the
Mac's status with a host section (CPU, memory, disk, thermal state, VM usage, scheduled runs), and fleet
watch reads that status instead of sampling the cluster. A Mac silent past `staleAfter` reads
**Unobserved**, never green. In progress: the OpenTelemetry collector for metric history, its
per-record credential (the receiving collector overwrites the claimed identity with the record the
credential belongs to), and the job queue and leasing monitor on a Mac.

## Related

- [/Hosting/PrivateNetwork](/Hosting/PrivateNetwork): the Hosting module's half (governed actions,
  records, status).
- [/Hosting/MacStudioFleet](/Hosting/MacStudioFleet): the Mac fleet design.
- [/Hosting/GuiDevicePairing](/Hosting/GuiDevicePairing): pairing a machine from the GUI.
- MeshWeaver.Deploy `deploy/headscale/README.md`: the chart, its image and its tests.
