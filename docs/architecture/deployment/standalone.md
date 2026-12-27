# Standalone mode

The [standalone deployment](../c4/containers.md) runs the authoritative server and at least one independent Runtime Worker with the .NET SDK, local files, SQLite and deterministic AI. Start the server from the repository root.

```powershell
$env:AI__Provider = "Deterministic"
dotnet run --project src/Agentstration.Web
```

In a second terminal at the repository root, start the Worker.

```powershell
./scripts/runtime/start-maf-worker.ps1 -AuthorityUrl http://localhost:5100
```

The server initializes module-owned stores and reconciles durable Runtime assignments. On first manual launch the Worker pairs with the server and saves its own protected workload credential. It claims assignments over AWP 1.1. The server checks execution material compatibility separately from the protocol version.

When required context or a Tool call suspends an assignment, the server retains the checkpoint and the admitted Knowledge and Store targets. A compatible Worker can reclaim that assignment after the wait. The server checks current access before releasing protected results. Workers need no shared database, Store mount or provider credentials. See [ADR-0168](../../decisions/0168-runtime-execution-is-placed-on-independent-awp-workers.md) and [ADR-0314](../../decisions/0314-core-preserves-instance-identity-and-delegation.md).

Initial Bootstrap is optional. The standard Development launch profiles enable the ordered Bootstrap profile for a fresh local instance. Only the Development profile creates a disposable administrator account.

Initial Bootstrap exposes topology, Worker communications, built-in resources,
extension contributions, profile resources and finalization as ordered stages.
Authenticated Workers can connect after structure creation, before full readiness.
Only server-admitted Bootstrap assignments are claimable until finalization.
Ordinary work, recovery and scheduling remain suspended. Discovery-bearing
profiles use their normal durable Flow/AWP path and wait for a compatible Worker
at the instruction that needs it. Purely declarative profiles need no Worker.
See [ADR-0253](../../decisions/0253-initial-bootstrap-admits-its-own-worker-assignments.md).

Under the instance initialization lease, startup checks the profile files and
resolved target of each configured composition against its recorded success.
Previously successful compositions skip the Bootstrap phases. The host still
initializes its stores, reconciles platform resources, and activates enrollment
before declaring readiness.
[ADR-0310](../../decisions/0310-startup-bootstrap-remembers-completed-compositions.md)

The direct host embeds the Console. Aspire and Compose start separate Workers
after the authority process starts, without waiting for Bootstrap readiness.
There is no in-process execution fallback. Independently hosted Console and
Workplace shells consume the authoritative APIs and own no business state.

The local Store adapter works offline. Optional AEP extensions can provide
PostgreSQL document operations or Hindsight banks. These extensions connect
to their respective backends independently of the server’s choice of SQLite
or PostgreSQL for [module persistence](../data/persistence.md).

The [local database preview](../../contributing/preview-environments.md) consumes
independently versioned server and Worker OCI deliveries by digest. Its two-container
SQLite composition optionally adds a digest-pinned PostgreSQL container, following
[ADR-0078](../../decisions/0078-postgresql-is-an-optional-server-storage-profile.md).
It uses the existing Runtime and Bootstrap boundaries, keeps initial
Bootstrap disabled unless explicitly configured, and requires no local inference
or cloud account. This external packaging increment does not add a Runtime deployment
orchestrator; see [ADR-0255](../../decisions/0255-sqlite-previews-consume-private-oci-deliveries.md).

The optional [Azure preview adapter](../../contributing/preview-azure.md) wraps this
same Compose lifecycle with external Bicep, OIDC and private OCI archive transfer.
It creates no Azure dependency in the standalone product or its image packages.
Its closed-ingress VM has no managed identity by default. Optional
[Bootstrap password delivery](../../contributing/preview-credentials.md) adds a
host-only system identity scoped to one installation secret in a shared Azure
Key Vault; a persistent container IMDS guard is installed before role assignment.
This opt-in exception is recorded in [ADR-0277](../../decisions/0277-preview-bootstrap-passwords-use-host-scoped-key-vault-delivery.md)
and adds no product Vault provider or Runtime dependency. Optional public preview access uses
an owned outbound Cloudflare tunnel and an isolated credential-stripping local
proxy, external to the Runtime. See [ADR-0257](../../decisions/0257-azure-previews-use-oidc-and-credential-free-oci-transfer.md)
for transport/ownership and [ADR-0259](../../decisions/0259-preview-routes-use-owned-tunnels-and-an-isolated-access-proxy.md)
for the protected route and remaining live qualification.

An optional authenticated SMTP notification in that external adapter can deliver
the verified preview and Key Vault retrieval links to protected, fixed recipients.
It never retrieves or emails the password; newly produced public results omit the
Key Vault reference in email mode. Mail failure is reported independently from
application availability. This adds no product notification service; see
[ADR-0278](../../decisions/0278-preview-access-references-can-use-private-smtp-notifications.md).
