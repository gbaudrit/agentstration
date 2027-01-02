# Configuration

Agentstration uses standard ASP.NET Core configuration. JSON settings can be overridden by environment variables using double underscores, for example `AI__Provider=Deterministic`.

For opt-in HTTP request/response logging and Aspire payload traces, see [HTTP diagnostics](../reference/http-diagnostics.md). Configure `Observability:Http` on each participating host, or on the AppHost to forward the options to its Web, Workplace and Worker resources.

The main verified settings are:

| Setting | Current default | Purpose |
| --- | --- | --- |
| `AI:Provider` | `Managed` | Selects model resolution/execution mode. Use `Deterministic` explicitly for offline or test execution. |
| `LlamaCpp:Endpoint` | `http://localhost:8080` | Native llama.cpp server used by the autonomous llama.cpp extension and Aspire. |
| `LocalAI:Endpoint` | `http://localhost:8081` | Native LocalAI server used by the autonomous LocalAI extension and Aspire. Port 8081 avoids the llama.cpp default on 8080. |
| `LocalAI:ApiKey` | unset | Optional LocalAI Bearer key. Supply it through environment or secret-backed host configuration; never commit it. |
| `Foundry:Enabled` | `false` | AppHost-only opt-in to start the Foundry AEP extension; each Model Provider supplies endpoints and authentication through AEP Value Bindings. |
| `Crawl4AI:Enabled` | `false` | AppHost-only opt-in to start the Crawl4AI web-acquisition AEP extension and, by default, its managed container. At least one explicitly allowed domain is required. |
| `Crawl4AI:Provisioning` | `Managed` | `Managed` starts the pinned Crawl4AI container through Aspire; `External` connects the extension to `Crawl4AI:Endpoint`. |
| `Crawl4AI:Image` | `unclecode/crawl4ai` | Managed-provisioning container image. |
| `Crawl4AI:ImageTag` | `0.9.4` | Explicit managed-provisioning image tag; `latest` is not used. |
| `Crawl4AI:Endpoint` | `http://localhost:11235` | Crawl4AI service URL used only with external provisioning. |
| `Crawl4AI:ApiTokenFile` | unset | Optional protected API-token file used only with external provisioning; managed provisioning creates and shares its own file. |
| `OLLAMA_IMAGE` | `ollama/ollama:0.33.2` | Compose-only Ollama image override. |
| `LLAMA_CPP_IMAGE` | `ghcr.io/ggml-org/llama.cpp:server-b10830` | Compose-only llama.cpp image override. |
| `LLAMA_CPP_MODELS_PATH` | `./.models/llama-cpp` | Compose-only host directory containing GGUF models. |
| `LLAMA_CPP_MODEL` | `model.gguf` | Compose-only GGUF filename passed to llama-server. |
| `LLAMA_CPP_MODEL_ALIAS` | `local-gguf` | Compose-only stable model alias exposed by llama-server. |
| `LOCALAI_IMAGE` | `localai/localai:v4.9.0` | Compose-only LocalAI image override. |
| `LOCALAI_API_KEY` | unset | Compose-only optional LocalAI Bearer key. |
| `AI_PROVIDER` | `Managed` | Compose-only execution-mode override; use `Deterministic` for the offline fallback. |
| `AGENTSTRATION_HTTP_PORT` | `5100` | Compose-only host port published for the authoritative server. |
| `Data:Directory` | `.agentstration` | Base directory for module-owned SQLite databases, key material, Pack archives and Work artifacts. |
| `Agentstration:Storage:Provider` | `Sqlite` | Relational storage profile: `Sqlite` or `PostgreSql` (case-insensitive). |
| `Agentstration:RuntimeWorker:Lease:HeartbeatInterval` | `00:00:10` | Renewal cadence and expired-assignment reconciliation interval. Must be at least one second. |
| `Agentstration:RuntimeWorker:Lease:LeaseDuration` | `00:00:45` | Server-time ownership lease. Must be at least three heartbeat intervals and no more than fifteen minutes. |
| `Agentstration:RuntimeWorker:Lease:MinimumSideEffectLeaseRemaining` | `00:00:05` | Minimum remaining lease required before Agentstration starts a governed model, Tool, child-Flow or Artifact side effect. |
| `Agentstration:RuntimeWorkers:Count` | `1` | AppHost-only number of independent Microsoft Agent Framework Worker processes; accepts 1 through 16. |
| `Agentstration:RuntimeWorker:AuthorityUrl` | `http://localhost:5100` | Worker-only authoritative Agentstration API origin. HTTPS is required unless `AllowInsecureHttp=true` for explicit local development. |
| `Agentstration:RuntimeWorker:MaximumConcurrentAssignments` | `1` | Worker-only bounded capacity declaration and local concurrency limit; accepts 1 through 64. |
| `Agentstration:RuntimeWorker:ClaimWaitSeconds` | `20` | Worker-only pull wait requested from Agentstration; accepts 1 through 30 seconds. |
| `Agentstration:RuntimeWorker:LeaseSafetyMarginSeconds` | `8` | Worker-only margin before lease expiry inside which no new mutation or governed side effect begins. |
| `Agentstration:InstanceId` | persisted `.agentstration/instance-id` value | Optional explicit AppHost worktree identity used to isolate PostgreSQL volumes and persisted passwords. |
| `ConnectionStrings:Agentstration` | unset | Required main PostgreSQL connection when the storage provider is `PostgreSql`. |
| `Data:ControlPlanePath` | `<Data:Directory>/control-plane.db` | Optional explicit Management Plane SQLite database path. |
| `Data:WorkPlanePath` | `<Data:Directory>/work-plane.db` | Optional explicit Work Plane SQLite database path. |
| `Data:FlowPath` | `<Data:Directory>/flow-plane.db` | Optional explicit Flow SQLite database path. |
| `Data:RuntimePath` | `<Data:Directory>/runtime-plane.db` | Optional explicit Runtime SQLite database path. |
| `Agentstration:Runtime:DeferredTools:ApprovalTimeout` | `7.00:00:00` | Tool approval lifetime as a positive `TimeSpan` (for example `1.00:00:00` for one day). For Runs covered by ADR-0307, time blocked on the approval is excluded from the execution budget. |
| `ConnectionStrings:Identity` | `.agentstration/identity.db` | ASP.NET Core Identity account database, managed through EF Core migrations. |
| `Agentstration:Authentication:DataProtectionKeysPath` | `.agentstration/data-protection-keys` | Persistent ASP.NET Core Data Protection key ring for cookies and Identity tokens. |
| `Agentstration:WorkApi:BaseAddress` | `http://localhost:5100/` | Console-to-Work-API connection on the authoritative server. |
| `Agentstration:ApiBaseUrl` | `http://localhost:5100/` | Workplace-to-server API connection. |
| `Agentstration:WorkplaceHubUrl` | `http://localhost:5100/hubs/workplace` | Workplace real-time endpoint. |
| `Agentstration:Aep:Transport:AllowedHttpHosts` | loopback hosts | Exact local hosts permitted to use clear-text HTTP for AEP development. |
| `Agentstration:Aep:Transport:AllowedPrivateNetworkHosts` | loopback hosts | Exact hosts whose DNS results may use private address ranges. |
| `Agentstration:Aep:Transport:BlockPrivateNetworks` | `true` | Blocks private DNS/IP targets unless their host is explicitly allowed. |

Provider-specific options and persisted model resources are described in [Model providers](../concepts/model-providers.md) and [Model profiles](../concepts/model-profiles.md). Do not store secrets in committed settings files.

## Local Ollama tool diagnostics

In `src/extensions/Agentstration.Extensions.Ollama/appsettings.json`, set the
following section under the existing `Ollama` key, then restart the extension.
The same settings work in the published extension's own configuration.

```json
"ToolDiagnostics": {
  "Enabled": true,
  "FilePath": "logs/ollama-tools.log",
  "IncludeSystemPrompt": false,
  "IncludeToolSchemas": false,
  "IncludeMessages": false,
  "IncludeToolArguments": false
}
```

The feature is off by default. Relative paths start at the extension content
root. The startup log reports the resolved path. Use a private, writable
directory and a separate `.log` file per process. In a container, mount that
directory if the file must survive a restart. The extension keeps one
`.previous.log` file when the current file would exceed 10 MiB. File errors
produce a warning and inference continues.

At the end of each inference, including streamed calls, the extension queues
one JSON line. A background writer serializes and appends entries in order.
If 16 entries are already waiting, the new entry is dropped so inference can
continue. The writer reports a count in a warning when it resumes. A graceful
shutdown drains the queue within the host's shutdown budget. A missing line
does not establish that the model skipped an inference.

Use `started` (UTC), `traceId`, `inferenceId` and the model to find a turn.
Each extension instance can serve multiple agents and workspaces.

1. Compare `aepRequest.tools` with `nativeRequest.tools`. The latter comes from
   the actual HTTP body sent to Ollama. Inspect `roles`, `messageLengths`,
   `stream`, `think`, `temperature`, `num_ctx` and `num_predict`. A null option
   means the logger observed no explicit supported value.
2. Compare `nativeResponse.toolCalls`, `ollamaSharp.toolCalls` and
   `aepResponse.toolCalls`. A native `doneReason` of `stop` can accompany
   a structured call. Response names that do not exactly match one of the
   first 128 offered tools are recorded as `<unknown>`. This does not change
   the response returned to the worker. `textToolTag` indicates a literal `<tool_call>` in text.
   `nonObjectArguments` counts calls with missing or non-object arguments.
3. Match `aepResponse.callIds` with `aepRequest.priorCallIds` and
   `aepRequest.toolResultIds` on later turns. These lists also include history.
   Within a native request, `toolCalls` and `toolResults` also show the message
   index and native `callId`. Equal `argumentSet` values identify calls to the
   same tool with equal JSON arguments, regardless of key order. Equal
   `resultSet` values identify identical result text. These aliases are local
   to one inference. Check the run history for actual tool execution and
   success, since a returned result can contain an error.
4. Check `status` and `incomplete` before interpreting a zero count. The
   observer skips request bodies over 2 MiB and response lines over 512 KiB.
   Lists show at most 128 entries. A missing native terminal frame also marks
   the observation incomplete.

`IncludeSystemPrompt` adds the final system instructions. `IncludeToolSchemas`
adds tool descriptions and parameter schemas. `IncludeMessages` records the
ordered role and text of every observed native request message, including Tool
results and previous assistant messages. It also records the native `format`
and `options` fields. `IncludeToolArguments` adds the JSON argument value to
`nativeRequest.toolCalls` and records argument values as received from the
native response in `nativeResponse.toolCallDetails`. For streaming, the latter
entries follow the order of the native frames. Match request entries to
`nativeRequest.messages` by the zero-based `messageIndex`.

Each detail switch is off by default. For local debugging, set
`Ollama__ToolDiagnostics__IncludeMessages=true` and
`Ollama__ToolDiagnostics__IncludeToolArguments=true`, keep `Enabled` on, and
restart the extension. The local file excludes request headers and reasoning
text. Response argument details share a 2 MiB limit within each inference.
Check `incomplete` when a capture reaches its limits.

## Inference HTTP timeouts

Two independent, finite budgets apply when using the Ollama AEP extension:

| Configuration key | Environment variable | Default | Process |
| --- | --- | --- | --- |
| `Agentstration:Aep:Inference:Timeout` | `Agentstration__Aep__Inference__Timeout` | `00:01:30` | Authoritative Agentstration server (AEP client) |
| `Ollama:Inference:Timeout` | `Ollama__Inference__Timeout` | `00:01:30` | Autonomous Ollama extension (native Ollama client) |

Values use .NET `TimeSpan` format (`[d.]hh:mm:ss[.fffffff]`), from `00:00:00.001`
through `1.00:00:00` inclusive (1 millisecond to 24 hours). Missing keys retain the
90-second defaults. Malformed, zero, negative, infinite or out-of-range values fail
at process startup with the offending configuration key. Restart the affected
process after changing configuration.

For direct startup, configure each process separately, using its own
`appsettings.json`, user secrets, environment variables, or command-line settings.
For example, in two terminals:

```powershell
# Authoritative server: leave room for the extension's downstream budget.
$env:Agentstration__Aep__Inference__Timeout = "00:11:00"
dotnet run --project src/Agentstration.Web
```

```powershell
# Autonomous extension; retain the usual AEP enrollment settings as well.
$env:Ollama__Inference__Timeout = "00:10:00"
dotnet run --project src/extensions/Agentstration.Extensions.Ollama
```

For Aspire, set both keys on **Agentstration.AppHost**, either in its configuration
or with the same environment variables before `dotnet run --project
src/Agentstration.AppHost`. AppHost explicitly forwards the AEP budget to the
authoritative `agentstration-console` server and the Ollama budget to
`ollama-extension`. An AppHost `appsettings.json` does not automatically become
child-process configuration. The external Runtime Worker delegates model calls to
the authoritative server over AWP, so configure the AEP budget on the server.
For separately deployed processes or Compose, supply the appropriate variable to
each service explicitly; there is no cross-process configuration synchronization.

The AEP budget applies to each chat or streaming inference, including its AEP
manifest discovery and bound-value preparation. The Ollama budget applies to each
native chat or streaming inference. Both also set the corresponding named
inference `HttpClient.Timeout` and remain active until the full response/stream is
consumed, including a stream that sends headers and then stalls. Discovery,
health, model listing, option migration and other management operations keep their
existing 90-second HTTP limit on separate clients. Other native provider adapters
are unchanged; all AEP model-provider contributions share the AEP inference budget.
There are no automatic inference retries.

The earliest applicable budget wins. Set **both** hops above the expected inference
duration; allow extra time on the AEP hop for transport and preparation. Increasing
a token budget does not increase either HTTP budget. Explicit caller cancellation,
execution deadlines enforced by the Run/Flow path, and worker lease cancellation
still take precedence. Raising an HTTP budget does not extend or implement an
execution deadline; direct Run deadline enforcement is tracked separately in
[#1011](https://github.com/gbaudrit/agentstration/issues/1011).

AEP-hop expiry reports `extension_timeout` with the elapsed budget and AEP
configuration key. Native Ollama expiry reports `provider_timeout` with the Ollama
key; a non-streaming AEP call returns HTTP 504. Once an SSE response has started,
HTTP status cannot change: a native timeout terminates the stream and its provider
exception is available in the extension's server diagnostics. Caller cancellation
continues as cancellation and is never relabeled as a transport timeout. These
diagnostics do not contain prompts, generated content or credentials.
## SQLite data directory

When an individual database path is omitted, it is derived from `Data:Directory`. The container image sets `Data__Directory=/data`, so the Management, Work, Flow and Runtime databases use the persistent `/data` volume. Explicit `Data:*Path` settings still take precedence; relative overrides remain relative to the process working directory.

Before upgrading an existing container that stored `control-plane.db`, `work-plane.db` or `flow-plane.db` under `/app/.agentstration`, stop the application and back up those databases before replacing the container. Restore consistent SQLite backups into `/data`, or keep explicit paths pointing at another persistent mount. Preserve any SQLite WAL sidecars when copying stopped databases. Changing the directory does not migrate existing files or recover a discarded container layer. The ordinary local default remains `.agentstration`.

## External Runtime Worker

`Agentstration.Runtime.Worker.MicrosoftAgentFramework` is always a separate operating-system
process. It connects only to the AWP HTTP surface and has no database, store, or backend filesystem
configuration. Each process has a stable `WorkerId`, a fresh session ID per start, and its own
credential. Heartbeat continues independently while an assignment executes. Transient HTTP retries
are bounded and retain stable command/event identities; the Worker stops new mutations before its
lease safety margin and has no grace after expiry. For an already-running governed model, Tool,
child-Flow, or Artifact operation, every durably accepted heartbeat moves the server-side cancellation
deadline to the renewed lease safety boundary. Cancellation, terminal completion, lease expiry, or
session fencing cancels that in-flight operation immediately.

Aspire starts `Agentstration:RuntimeWorkers:Count` independently identified Workers and provisions
their protected development key files. Compose starts the same executable as `runtime-worker-1` with
an isolated read-only key volume. For manual startup, run:

```powershell
./scripts/runtime/start-maf-worker.ps1 -AuthorityUrl http://localhost:5100
```

The first run announces the Worker and waits for a pairing code on standard input, or the Worker may
be configured with `PairingCodeFile`. Its one-time credential is persisted to the configured
`CredentialStateFile`; pairing codes and credential values must never be passed in URLs, ordinary
command-line arguments, or logs. A static deployment instead sets `WorkerId`, `CredentialId`,
`InstanceId`, and `SharedKeyFile`, mounting that file read-only.

When `OTEL_EXPORTER_OTLP_ENDPOINT` is supplied (Aspire injects it), the Worker exports logs, HTTP
client/server telemetry, MAF telemetry, and a `runtime.worker.assignment.execute` span under its own
resource. Assignment spans carry Worker, session, assignment, attempt, fencing and Run correlation
attributes without recording prompts, credentials, ownership tokens, Tool arguments or model output.

## AEP outbound transport

Agentstration disables redirects for authenticated AEP requests and requires remote extensions to use HTTPS. The default local profile permits HTTP and private addresses only for `localhost`, `127.0.0.1`, and `::1`. Aspire resolves its local project endpoints through those loopback origins.

An Extension Registration may set `authenticationMode` to `staticBearer` and reference a visible `Secret` through `credential`. The Secret is resolved in the registration's namespace and scope immediately before every AEP request, so replacing or deleting its value takes effect without changing Model Providers or profiles. `authenticationMode: none` must not include a credential, and `staticBearer` requires one. Tokens are request-scoped and are never installed as default HTTP headers or forwarded to MCP/native provider transports.

```yaml
authenticationMode: staticBearer
credential:
  name: aep-extension-token
  namespace: default
  scopeRef: /tenants/00000000-0000-0000-0000-000000000001
```

For orchestrated development, `enrollmentMode: sharedKeyFile` reads the credential through a read-only Secret provider instead of copying it into Management storage:

```yaml
authenticationMode: staticBearer
enrollmentMode: sharedKeyFile
sharedKeyFile:
  path: /run/aep-keys/ollama/token
```

The extension initiates SharedKeyFile enrollment just like PairingCode. Configure the extension with the authority and target scope in addition to its local key file:

```text
Aep__EnrollmentMode=SharedKeyFile
Aep__SharedKeyFile__Path=/run/aep-keys/ollama/token
Aep__SharedKeyFile__AuthorityUrl=https://agentstration.example/
Aep__SharedKeyFile__PublicEndpoint=https://extension.example/
Aep__SharedKeyFile__StateFile=/var/lib/extension/aep-shared-key.instance
```

The matching Agentstration configuration declares the same extension ID, `enrollmentMode: sharedKeyFile`, and key-file path, but no endpoint or target scope. The extension retries until the authority is available and signs its timestamped identity and endpoint with HMAC-SHA256. The shared key itself is never sent. Agentstration records one unassigned instance-level candidate; a platform administrator assigns it to an Instance, Tenant, or Workspace scope. A valid proof creates the scoped registration without an administrator-entered code once that assignment is confirmed.

The file must be a single UTF-8 token line containing at least 32 bytes and no more than 4096 bytes; only a final LF or CRLF is tolerated. Missing, unreadable, short, multiline, malformed, or oversized files fail closed. Aspire provisions distinct files automatically beneath the ignored slot data directory. Docker Compose provisions distinct persistent volumes and mounts each extension's key read-only; `docker compose down -v` removes those development credentials.

For a manually hosted extension, PairingCode enrollment creates the first credential through an administrator-approved, workspace-bound flow:

```text
Aep__EnrollmentMode=PairingCode
Aep__PairingCode__AuthorityUrl=https://agentstration.example/
Aep__PairingCode__PublicEndpoint=https://extension.example/
Aep__PairingCode__PairingUri=https://extension.example/aep/enrollment/pair
Aep__PairingCode__StateFile=/var/lib/extension/aep-pairing.json
```

The public endpoint and pairing URI must have the exact same origin. In **Extensions → Enrollment inbox**, a platform administrator first assigns the candidate to an Instance, Tenant, or Workspace scope, then selects **Copy code and open extension**. This creates a fresh 60-second code bound to the server-side assignment and invalidates any previously copied value. The code is entered in the extension form and never appears in a path, query, or fragment. `Aep__PairingCode__AllowInsecureHttp=true` is an explicit local-development escape hatch for the authority URL.

After pairing, the same inbox can rotate or revoke the workload credential. Rotation overlaps the old and replacement digests until the replacement Secret and identity-pinned manifest are verified. Revocation closes the extension on its next request, deletes the vault value, disables the registration, and does not reopen enrollment. Back up the control-plane database, Local Vault master key/data, and extension `StateFile` together. To recover from an intentional full reset, stop the extension and invoke `AepPairingLifecycle.ResetToUnpaired(stateFile)` locally before restarting and approving a new request; authentication failures never trigger this operation automatically.

For planned maintenance, use **Unenroll extension** from the extension detail screen instead of revocation. PairingCode unenrollment invalidates the active credential on both sides, preserves the stable installation identity and disables its existing registration. The same extension can then receive a new code and re-enable that registration without creating another inventory row. SharedKeyFile unenrollment disables the scoped registration but does not modify the orchestrator-owned key file; selecting **Enroll extension** provisions the same announced instance again. Revocation remains the terminal response when trust must stay closed.

For an intentional Compose service name or private HTTPS extension, add the exact DNS host to the narrowest applicable list. An HTTP service must be present in both lists when it resolves to a private address:

```json
{
  "Agentstration": {
    "Aep": {
      "Transport": {
        "AllowedHttpHosts": [ "localhost", "ollama-extension" ],
        "AllowedPrivateNetworkHosts": [ "localhost", "ollama-extension" ]
      }
    }
  }
}
```

Environment-variable configuration uses numeric array indexes, for example `Agentstration__Aep__Transport__AllowedHttpHosts__0=ollama-extension`. Do not add a broad wildcard or cloud metadata/link-local address. DNS is re-evaluated when bounded pooled connections are renewed; TLS validation retains the platform certificate and hostname checks.

## PostgreSQL storage profile

PostgreSQL uses the `management`, `work`, `flow`, `runtime`, `identity`, and `scheduler` schemas in one database. It does not move file-backed secrets, Data Protection keys, Pack archives, or Work artifacts. Switching from SQLite does not migrate existing data; retain the SQLite files and use a future supported export/import path. PostgreSQL is currently single-instance only because queues and Quartz are not clustered.

Compose definitions live under `deploy/compose`. Copy `deploy/compose/.env.postgresql.example` to the ignored `deploy/compose/.env.postgresql`, replace its disposable password, then combine `deploy/compose/postgresql.yml` with `base.yml`, `ollama.yml`, `llama-cpp.yml`, or `localai.yml` from the same directory. For example: `docker compose --env-file deploy/compose/.env.postgresql -f deploy/compose/ollama.yml -f deploy/compose/postgresql.yml up --build`. Without the PostgreSQL overlay, `base.yml` retains the canonical SQLite and deterministic extension topology, while each provider-specific file adds the selected inference service. Compose provisions an isolated SharedKeyFile volume for every included AEP extension. For Aspire, set `Agentstration:Storage:Provider=PostgreSql`; PostgreSQL data is stored in a worktree-isolated Docker volume named `agentstration-<slot>-<instance-id>-postgresql` and SQLite remains the default.

### Aspire persistence and development slots

Aspire mounts the worktree-isolated Docker volume at `/var/lib/postgresql/data`. PostgreSQL requires Unix ownership and permission changes during `initdb`, so its data directory cannot be a bind mount into the Windows worktree when Docker runs in Linux or WSL. The volume is stored by the Docker daemon, normally below `/var/lib/docker/volumes/agentstration-<slot>-<instance-id>-postgresql/_data`, rather than inside `.agentstration/slots/<slot>`.

On first use, the AppHost atomically creates a random 12-character identifier in the ignored `.agentstration/instance-id` file. This identifier is independent of the slot, so separate worktrees remain isolated even when direct launches make each one use `main`. It remains stable across restarts and branch changes and follows the worktree when its complete directory is moved. Deleting `.agentstration`, or recreating the worktree without it, creates a new identity. Set `Agentstration:InstanceId` to the previous value when an existing volume must be recovered explicitly.

The AppHost generates the `postgres-password-<instance-id>` parameter on first use, marks it secret, and persists it in the AppHost user-secrets store. The persisted identity, password, and volumes form one credential set: do not remove or change one while retaining the others. Never commit the generated password or copy it into `appsettings.json`.

To inspect a development volume without changing it:

```powershell
$instanceId = (Get-Content .agentstration/instance-id -Raw).Trim()
docker volume inspect "agentstration-<slot>-$instanceId-postgresql"
```

To reset disposable PostgreSQL data, first stop the corresponding AppHost and verify the exact slot name. The following operation permanently removes that slot's PostgreSQL database:

```powershell
$instanceId = (Get-Content .agentstration/instance-id -Raw).Trim()
docker volume rm "agentstration-<slot>-$instanceId-postgresql"
dotnet user-secrets remove "Parameters:postgres-password-$instanceId" --project src/Agentstration.AppHost
```

Remove the matching volume and secret only for a full reset. Keep `.agentstration/instance-id` to reuse the same worktree identity with a newly initialized volume, or remove it only after every associated slot volume and secret has been handled. Removing only the user-secret produces repeated `password authentication failed` errors against retained volumes. Back up non-disposable data before removing a volume.

### Startup and readiness

The Web host validates the selected provider and PostgreSQL connection string, obtains a bounded advisory lock, creates the seven schemas, applies the six EF Core migration sets in deterministic order, and initializes the Quartz schema. Bootstrap and background workers start only after storage initialization. `/health` reports process liveness; `/health/ready` returns success only after storage is ready.

On the first start, PostgreSQL may log that the `agentstration` database or a schema-specific `__EFMigrationsHistory` relation does not exist while Aspire and EF Core probe and create them. These messages are expected only during initialization and are harmless when `/health/ready` subsequently becomes ready. Treat repeated authentication failures, migration exceptions, Quartz SQL errors, or a readiness endpoint that remains unavailable as startup failures.

The Workplace depends on the Console API. If the Console is running but the Workplace displays its unavailable page, inspect the Console response for `/api/workspaces/{workspace}/dashboard` and the Console logs. A `500` response is an application/storage failure rather than a Workplace network failure.

## Storage concurrency benchmark

The opt-in benchmark uses the same workload for both providers: each operation creates and updates a Work Item, appends one Flow event, appends one Runtime event, and stores a Runtime checkpoint. It reports workload and environment metadata, throughput, median and p95 latency, errors, concurrency conflicts, and retries. It has no pass/fail timing threshold and is absent from the functional test lanes.

```powershell
$env:AGENTSTRATION_STORAGE_BENCHMARK_PROVIDER = "Sqlite"
$env:AGENTSTRATION_STORAGE_BENCHMARK_OPERATIONS = "100"
$env:AGENTSTRATION_STORAGE_BENCHMARK_CONCURRENCY = "8"
$env:AGENTSTRATION_STORAGE_BENCHMARK_REPORT = "$env:TEMP\agentstration-storage-benchmark.json"
dotnet test --project tests/Agentstration.Performance.Tests/Agentstration.Performance.Tests.csproj --configuration Release --filter "Name=ReportsConcurrentRelationalWriteMetrics" --minimum-expected-tests 1 --max-parallel-test-modules 1 --logger "console;verbosity=detailed"

$env:AGENTSTRATION_STORAGE_BENCHMARK_PROVIDER = "PostgreSql"
$env:AGENTSTRATION_TEST_POSTGRES = "Host=localhost;Database=agentstration;Username=agentstration;Password=<development-only-password>"
dotnet test --project tests/Agentstration.Performance.Tests/Agentstration.Performance.Tests.csproj --configuration Release --filter "Name=ReportsConcurrentRelationalWriteMetrics" --minimum-expected-tests 1 --max-parallel-test-modules 1 --logger "console;verbosity=detailed"
```

## Backup and restore

Back up the PostgreSQL database and the file-backed Data Protection keys, local secrets, Pack archives, and Work artifacts as one consistent set. Restoring only the database is insufficient and can invalidate cookies, lifecycle tokens, secret references, Pack content, or Work artifacts.

Use `pg_dump`/`pg_restore` or the equivalent managed PostgreSQL tooling for all seven schemas. Stop writes or take a transactionally consistent database snapshot, copy the file-backed state from `Data:Directory`, and record the application version. Restore those components together before starting Agentstration. Do not restore a PostgreSQL volume by copying files between major PostgreSQL versions; use logical dump/restore or a supported PostgreSQL upgrade procedure.

PostgreSQL remains single-instance in this release, and switching providers does not migrate data; a supported export/import path is future work.

## Additional settings and independent Bootstrap

See [Additional settings and GUID deployment profiles](../reference/additional-settings.md) for ordered JSON overlays, protected Core sections, independent profile references, activation and precedence.
