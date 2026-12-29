# Configuration reference

The verified startup settings and local defaults are documented in [Getting started: configuration](../getting-started/configuration.md).

Configuration follows ASP.NET Core providers, so environment variables use `__` for nesting. Persisted Model Provider, Model Profile, and Runtime Profile resources are Management data rather than host configuration. Prefer those resources for governed execution settings.

Do not commit API keys. HTTP payload capture is disabled by default, and sensitive prompts, documents, credentials, and agent output must not be logged by default.

See [HTTP diagnostics](http-diagnostics.md) for `Observability:Http`, including independent request/response capture, filtering, limits and Aspire trace inspection.

## Declarative bootstrap

`Agentstration:Bootstrap:Path` optionally points to a directory of initial-state YAML declarations. The setting has no default and an absent directory is a no-op. Tenant, Workspace, Platform administrator, and default context are explicit resources rather than hidden initial-topology settings. Referenced secrets use ordinary configuration keys, so `Agentstration:Bootstrap:Secrets:AdminPassword` can be supplied as `Agentstration__Bootstrap__Secrets__AdminPassword` without placing it in YAML. See [Declarative bootstrap](declarative-bootstrap.md).

## Extension discovery

`Agentstration:Extensions:DiscoverOnStartup` defaults to `false`. PairingCode and SharedKeyFile extensions initiate enrollment and provide their running endpoint, so Agentstration does not need a compiled-in extension catalog. Set it to `true` only for the internal compatibility path that synchronizes explicitly configured endpoints after persistence initialization and declarative bootstrap. This synchronization has no Console action or public HTTP command.

## Official Source registry transport

The official Source registry registration is persisted Management state; its enabled flag and index URL are administered through `/api/sourceregistries`. Host configuration controls only bounded transport behavior:

```json
{
  "Agentstration": {
    "Sources": {
      "Registries": {
        "Transport": {
          "TimeoutSeconds": 15,
          "MaximumRedirects": 3,
          "ConnectTimeoutSeconds": 5,
          "PooledConnectionLifetimeSeconds": 120
        }
      }
    }
  }
}
```

Only public HTTPS JSON/YAML endpoints are accepted. Redirects must remain on the configured origin, automatic redirects are disabled, DNS results are filtered again when connecting, credentials/query/fragment/percent-encoded paths are rejected, and index/shard byte limits remain fixed by the Registry v1 contract. Startup never contacts the registry; refresh is currently manual. Scheduling, retry/backoff, arbitrary private registrations, credentials, discovery merging, trust, import, and cache retention are separate increments.

## Authentication

`Agentstration:Authentication:Mode` is `Local`, `Oidc`, `Hybrid`, `Development`, or `Disabled`. `Local` is the offline default. `Development` and `Disabled` are rejected outside Development and Testing.

Local mode uses ASP.NET Core Identity and `ConnectionStrings:Identity`, defaulting to `.agentstration/identity.db`. A fresh instance redirects the Console to the server-rendered `/bootstrap` page; the equivalent programmatic API remains available at `GET/POST /api/auth/bootstrap`. The submitted account has no default credential and becomes the first global Platform administrator. The submitted Tenant and Workspace form its default navigation context, without creating memberships or a Workspace role. Bootstrap becomes inaccessible after initialization. `/login`, `/logout`, and `/access-denied` form the public Web authentication boundary. State-changing Web forms use antiforgery tokens and accept only local return URLs. Hybrid adds explicit OIDC login while retaining local accounts.

The Identity schema is managed by versioned EF Core migrations. Existing databases created by the earlier `EnsureCreated` implementation are baselined only after every expected legacy table is verified; a partial schema stops startup. ASP.NET Core Data Protection keys persist under `Agentstration:Authentication:DataProtectionKeysPath`, or in `data-protection-keys` beside the local data file by default. The directory must be writable and must be protected and backed up as sensitive instance state. Restoring the Identity database without its corresponding key ring invalidates existing cookies and lifecycle tokens. See [ADR-0044](../decisions/0044-durable-identity-schema-and-data-protection.md).

The optional PostgreSQL profile, its seven schemas, Aspire and Compose setup, worktree-isolated volume lifecycle, first-start diagnostics, and backup/restore requirements are documented in [Configuration](../getting-started/configuration.md#postgresql-storage-profile) and [ADR-0078](../decisions/0078-postgresql-is-an-optional-server-storage-profile.md).

After bootstrap, Platform administrators manage local accounts through `/api/identity/accounts` or Console **Organization > Members**. Workspace memberships are exposed under `/api/identity/workspaces/{workspaceId}/memberships`. Built-in roles are `Owner`, `Admin`, `Member`, and `Viewer`; the last Owner cannot be removed or demoted.

Instance administrators are listed with `GET /api/identity/platform-administrators`; `PUT` and `DELETE /api/identity/platform-administrators/{principalId}` grant and revoke the instance role. Console **Organization > Members > Member details** exposes the same operations. To replace the bootstrap administrator, grant an active successor, authenticate as that successor, then disable and optionally revoke the predecessor. Self-revocation, self-disable, granting a disabled Principal, and removal of the last active administrator are rejected. Disabling retains the grant until it is explicitly revoked. See [ADR-0046](../decisions/0046-platform-administration-is-explicitly-transferable.md).

Authenticated local users manage their credential from `/account/security`. Changing the password requires the current password and refreshes the current application cookie. The **Sign out other sessions** action rotates the ASP.NET Core Identity security stamp, invalidating other application cookies while retaining the current session. There is intentionally no anonymous password-recovery flow in this iteration.

Security-sensitive identity and authorization operations are appended to `SecurityAuditEvents` in the Management Control Plane database. Platform administrators can inspect the latest 200 records through `/api/identity/audit-events` or Console **Organization > Security audit**. Events contain identifiers, bounded outcome codes, scope, timestamps, and trace correlation only; they never contain credentials, submitted usernames, email addresses, claims, or tokens. Retention, export, and cryptographic sealing are not yet implemented. See [ADR-0045](../decisions/0045-security-events-are-an-append-only-management-log.md).

OIDC mode requires `Authority`, `Audience`, and `ClientId`; `ClientSecret` is required for confidential clients. `RequireHttpsMetadata` defaults to `true`. OIDC uses authorization code with PKCE and APIs validate JWT bearer access tokens. Agentstration never uses email as a subject, never maps an IdP tenant to a Workspace automatically, and never issues OAuth access tokens. See [ADR-0042](../decisions/0042-authentication-and-authorization-boundaries.md).

### Deferred Tool reconciliation

The authoritative server uses `Agentstration:RuntimeWorker:DeferredTools:PollInterval` as the maximum time to wait for a change signal before checking for due deferred Tool calls again. The default is `00:00:01`. Use a .NET `TimeSpan` value of at least one millisecond and within the .NET timer range. A change signal can wake the worker before the interval elapses. Restart `Agentstration.Web` to apply the setting.

### AWP Worker identity

Independent Runtime Workers use the dedicated AWP workload scheme; Console BFF, AEP, human-session, PAT, and internal-delegation credentials are not accepted on `/api/awp/v1`. Enable it with `Agentstration:AwpWorkerTrust:Enabled=true` and set a stable, deployment-specific `Agentstration:AwpWorkerTrust:InstanceId`. Signed requests carry a stable Worker ID, a new Worker Session ID for each process start, a credential ID, the target instance, timestamp, nonce, content hash, and HMAC signature. Each process registers its session through `/api/awp/v1/session`; that session supersedes the previous session for the Worker. The default replay window is five minutes; retries must generate a new nonce. `MaximumBodyBytes` defaults to 2 MiB so the bounded 1 MiB Artifact operation remains representable after JSON/base64 framing.

After authenticating the process session, the Worker registers its capacity and compatible Runtime/execution-material versions through `/api/awp/v1/workers/register`, then pulls work through `/api/awp/v1/assignments/claim`. `Agentstration:RuntimeWorker:Dispatch:MaximumLongPollSeconds` bounds a claim wait to 30 seconds by default and accepts values from 1 through 120 seconds. `MaximumWorkerCapacity` bounds one registration to 64 concurrent assignments by default and accepts values from 1 through 1024. Capacity is also enforced by the atomic durable claim; it is not trusted solely from the Worker's `AvailableCapacity` value. Long-poll wake-ups are process-local optimizations only: every request first and finally rechecks durable assignments, and a Worker registers again after an API restart.

Heartbeat uses `/api/awp/v1/assignments/heartbeat`. The default `Agentstration:RuntimeWorker:Lease:HeartbeatInterval` is 10 seconds and `LeaseDuration` is 45 seconds; the lease must be at least three heartbeat intervals and may not exceed 15 minutes. `MinimumSideEffectLeaseRemaining` defaults to 5 seconds: the authority rejects a new model, Tool, child-Flow or Artifact side effect inside that margin and cancels an accepted call before lease expiry. A short HTTP interruption therefore does not release ownership, but the Worker receives no client-side grace after server-observed expiry. Registering a new session for the same Worker interrupts any assignment still owned by an older session as `worker_lost`; ownership is never transferred.

A Worker can announce itself at `/api/awp/enrollment/announce`. A Platform administrator reviews the pending identity and issues a five-minute, single-use pairing code through `/api/identity/awp-workers/{workerId}/pairing-code`; the outbound-only Worker exchanges it at `/api/awp/enrollment/claim`. The returned credential is shown once and must be written to a protected Worker-owned file. Agentstration keeps its copy encrypted in the local Secret vault. Rotation creates an overlapping credential so a Worker can switch safely before an administrator explicitly revokes the old credential. Enrollment, authentication failures, rotation, and revocation are security-audited without recording codes or secrets.

Aspire and Compose may instead provision credentials as configuration entries under `Agentstration:AwpWorkerTrust:Credentials`. Each entry contains `WorkerId`, `CredentialId`, and `SharedKeyFile`, with optional `NotBefore`, `ExpiresAt`, and `Revoked`. The key file contains the opaque secret as a single line, must be at least 32 bytes, and must be mounted read-only with access limited to the server identity. A configured credential and a paired credential have identical AWP authority; neither grants Management CRUD, Workspace membership, generic Run enumeration, or Secret retrieval.

#### Runtime reference registration transport

The Runtime reference registration endpoint uses the same signed AWP Worker
session and requires an active assignment attempt for the exact Run and scope.
It accepts up to 64 values in a JSON body of up to 64 KiB. Replaying a logical
registration reuses its handles and preserves occurrence order.

Set `Agentstration:RuntimeReferences:Transport:InternalPort` to a dedicated Kestrel
listener port to enable the reference routes. Bind that listener to a private
interface and publish only the public listener through ingress. The server
accepts reference calls only when the connection reached the configured local
port. Without it the routes return 404. The routes are omitted from public
OpenAPI and their bodies are excluded from HTTP diagnostic capture.

Configure the typed Runtime client with
`Agentstration:RuntimeReferences:Transport:Origin` set to the absolute HTTPS
origin of the private listener. The client and server use
`Agentstration:RuntimeReferences:Transport:TimeoutSeconds`, which defaults to 10
and accepts values from 1 through 30. A deployment that explicitly allows an
internal HTTP origin can set `AllowInsecureHttp` in the same section.

Platform administrators link an existing Principal to an external identity through `/api/identity/principals/{principalId}/external-identities` or Console **Organization > Members > Member details**. Enter the exact case-sensitive `iss` and `sub` values emitted by the configured provider. The pair is instance-unique; the same subject from another issuer remains distinct. Agentstration rejects removal of the final authentication method and does not auto-link by email or auto-provision unknown logins. See [ADR-0047](../decisions/0047-external-identities-are-explicitly-linked-to-principals.md).

Each Console API endpoint supports `ForwardSessionCookie`. It is `false` unless explicitly configured; the shipped standalone profile enables it because Management, Runtime, Work, and Flow APIs are routes of the same process. The handler forwards only the Agentstration application cookie to the exact configured origin, disables redirects, and transmits the resolved Workspace selection without bypassing membership or policy checks. Leave this option disabled for a remote API unless it is deliberately part of the same Web session boundary. Independently deployed APIs should use audience-bound Bearer access tokens instead. See [ADR-0043](../decisions/0043-console-api-session-propagation.md).
