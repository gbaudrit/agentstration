# Storage vertical

[Storage](../../reference/storages.md) configures a backend. A
[Store](../data/resource-model.md#information-resources) owns a scoped logical
space on that backend. Both families persist their resources through the existing
ResourceManagement document stores.

| Project | Owns | Allowed boundaries |
|---|---|---|
| `Agentstration.Storage.Contracts` | StorageType/Storage resources, exact revision evidence, manual bindings, protected resolution and availability/usage ports | Resources, generic ResourceManagement, ConnectedServices.Contracts, Schemas.Contracts |
| `Agentstration.Storage` | Immutable versions, lifecycle, validation, use/access authorization, reconciliation, resolution | Contracts, Identity.Contracts, ResourceManagement.Contracts, ResourceGraph.Contracts, bounded Schemas validation |
| `Agentstration.Storage.Api` | HTTP mapping, ETags, pagination, Problem Details | Storage services and family-neutral API contracts |
| `Agentstration.Stores` | Profile publication, Store resolution, model adoption, collections, materializations, producers and retirement | Resources, ResourceManagement, Storage.Contracts, Identity.Contracts, Schemas.Contracts and Functions.Contracts |
| `Agentstration.Stores.Api` | Store, profile and materialization HTTP operations | Stores, Storage and family-neutral API contracts |
| `Agentstration.Infrastructure` | Composition, local and extension execution adapters, builtin type provisioning and Bootstrap handlers | Family ports, document store and protocol SDKs |

The two families keep provider SDKs, ASC and AEP implementations outside their
application services. Authority follows the selected resource.

1. Connected Service owns connection options, Parameter/Secret references and typed
   exports. Its metadata inspector validates exports without resolving Secret values.
2. Storage owns implementation selection, explicit requirement/export mappings,
   bounded configuration and a fixed envelope.
3. A Store profile selects an exact Storage revision and compatible StoreType.
   The StoreType defines provider options and maps ASC and native operations.
   The immutable profile version pins the selected operations, options, expected
   model if any, and deletion guarantee. Each Store adopts an exact publication.
4. Data Sources and Projections own acquisition and output rules. They can select
   content Storage directly or bind structured ingestion to a Store. A consumer
   cannot replace the underlying connection or envelope.

## Store lifecycle and business operations

[ADR-0311](../../decisions/0311-store-profiles-select-storage-and-store-type.md)
updates the terminology, operation placement and backend selection in
[ADR-0317](../../decisions/0317-asc-store-governs-automatic-store-instance-provisioning.md).
The lifecycle guarantees still apply. Borrowing checks the exact Store address,
UID, partition and permission. It preserves ownership and skips provisioning.

For automatic provisioning, Core reserves the Store UID and intent before
dispatching the `asc.store/1` operation `store.ensure`. Core can retry an
uncertain initial outcome against the same reservation. For an allocation that
has already been ready, Core uses `store.inspect` when available. A missing or
conflicting allocation blocks use. An uncertain inspection can only be retried
as an inspection.

Only Core can invoke lifecycle operations. A business Tool uses its own
[admitted exposure](../../decisions/0312-agents-bind-tool-exposures-at-admission.md).
Core checks current authority, injects the original target under a use lease and
dispatches to a Core reader or through a protected AEP binding to the extension's
MCP Tool. Retrying an uncertain business write requires independent
[replay evidence](../../decisions/0304-deferred-tool-replay-requires-an-explicit-guarantee.md).

| Implementation | Lifecycle and operation limits |
| --- | --- |
| Core `local-content` | Versions `1.0.0` and `1.1.0` offer ensure and inspect. Only `1.1.0` can include `store.delete` with the `ActiveData` guarantee. Deletion leaves a retirement marker and excludes backups. |
| PostgreSQL `postgresql-jsonb-store` | Offers ASC documents on a configured Store. It has no automatic allocation or Store deletion operation. |
| Hindsight banks | Offer ensure, inspect and native recall. Separate optional StoreTypes add reflect or retain. Managed development guards bank creation. Core rejects policies requiring managed deletion because the provider cannot fence delayed operations. |

Core checks the requested removal guarantee before allocation. Producers,
retained references, model revisions, active use leases (including suspended
assignments) and retention deadlines can block retirement. Core disables new
use and persists the retirement intent before `store.delete`. Only confirmation
completes retirement. An uncertain result leaves deletion pending.

## Storage resolution

Resolution repeats current authorization and contract checks. For Storage and
StorageType resources, the generic Use decision governs usage. Core checks
Tenant propagation, exact identities, revocations and scope boundaries on each
call. Embedded UsePolicy metadata adds no separate gate. Connected Service
inspection retains its own checks. Protected configuration stays outside the
logical revision. Sharing physical placement or an extension never grants
shared logical authority.

Reconciliation observes drift without rebinding. Accepting a new complete
definition requires an explicit request and ETag. Dependencies prevent destructive
rebinding or deactivation. Missing providers leave stored resources and evidence
unchanged. Read-time observations do not create writes or change ETags.

The Core `local@1.0.0` StorageType supports bounded content without a Connected
Service. See [execution and deployment](../../reference/storage-execution.md)
and [Console administration](../../reference/storage-console.md) for default
provisioning, UID-bound directories and historical Artifact handling.
[ADR-0199](../../decisions/0199-storages-own-explicit-service-export-bindings.md)
and [ADR-0200](../../decisions/0200-storage-execution-pins-protected-bindings-and-local-workspace-defaults.md)
remain **Proposed**.

Fast tests exercise domain and authority invariants with deterministic ports.
Integration tests cover real HTTP/Problem Details, Bootstrap, Secret non-resolution,
SQLite restart and concurrency. Architecture tests enforce project direction and
keep provider/transport implementations outside the family.

## Validation evidence — 2026-11-08

Verified with .NET SDK 10.0.300 against implementation commit `1610290` on
`feature/fr-1045-storage-api`, based on `integration/fr-1032` at `09de3fc`.

| Check | Result |
|---|---|
| Solution restore | Passed; all projects restored |
| Release build without restore | Passed; 0 warnings, 0 errors |
| Required Fast lane | 969 passed, 0 failed, 0 skipped |
| Required Integration lane | 1069 discovered: 1057 passed, 0 failed, 12 optional tests skipped |
| LikeC4 and ADR validation | Passed; 3 model files and 197 unique ADRs |
| Production Docusaurus build | Passed |
| Isolated Development bootstrap/server smoke | Health 200, local fixture login 204, type catalog 200, Storage creation 201 and exact detail 200/ready |

Required commands were run from the repository root:

```text
dotnet restore Agentstration.slnx
dotnet build Agentstration.slnx --configuration Release --no-restore
dotnet test --solution Agentstration.Tests.Fast.slnx --configuration Release --no-build --minimum-expected-tests 777 --max-parallel-test-modules 4
dotnet test --solution Agentstration.Tests.Integration.slnx --configuration Release --no-build --minimum-expected-tests 954 --max-parallel-test-modules 2
```

The 12 skips are existing opt-in integrations: 2 PostgreSQL, 8 live Foundry,
1 llama.cpp and 1 LocalAI. No Storage test was skipped. The final Integration
pass completed after an environment restart interrupted an earlier attempt.
There is no Storage Console change or new browser journey in #1045.

The Console client and components reference only `Storage.Contracts`. The two
existing composition roots register `IStoragesClient` over the product HTTP API.
The UI preserves exact pins in drafts and separates metadata PUT, observation-only
reconciliation and confirmed complete replacement. It never invokes ASC/AEP or
Secret-resolution ports. Architecture checks explicitly permit this family contract
while continuing to reject Storage services, API modules and concrete persistence
from Console assemblies. This follows ADR-0199 and the existing Connected Service
Console architecture; it introduces no new architectural decision or ADR.

## StorageType administration (#1064)

The existing family now exposes explicit immutable-version publication and a
bounded discoverable-reference projection. Dependency checks cover type deletion
and disablement even when the consumer cannot be disclosed. Console adds an
independent catalogue, exact details, metadata editor and version-publication
form through `IStorageTypesClient`, implemented by the existing HTTP client and
registered in both Console composition roots. There is no new module or schema.

The shared Access panel reuses the canonical evaluator for saved generic
Discover/Use decisions. Ordinary Storage overlays bind to exact resource UID,
scope, namespace and kind rather than automatically pinning mutable generation.
Explicit revision pins remain supported and fail closed in both store discovery
and effective evaluation. Existing-overlay writes require the policy's own ETag;
conflicts retain the Console draft and require explicit review of the current
revision before retry. SQLite and PostgreSQL implement the same identity and
concurrency rules. Managed-resource synchronization never writes these overlays.

These changes implement ADR-0172/ADR-0181 and the Storage family contract corrected
by ADR-0200. Generic ResourceAccessPolicy.Use is the current Storage/StorageType
usage authority; embedded UsePolicy adds no second gate while #1078 is deferred.
Existing caller-authorization checks remain in place; new user-permission work is
tracked by #1077. Accepted ADRs remain unchanged. #1040 owns ASC/AEP/Artifact/local
execution and provisioning; #1041/#1042 retain consumer rules. #1065 remains
blocked on explicit implemented-UX approval and implementation merge, independently
of the required implementation smoke/regression checks.

## Execution boundary

`Storage.Contracts` owns content DTOs, restrictions and `IStorageContentGateway`.
`Storage` still references no ASC/AEP implementation. Infrastructure composes the
SDK adapters and the native local backend; the optional independent `Asc.Aep`
library configures extension bindings without product-resource references.

Every content call reauthorizes exact resource/type/service/export pins plus the
current execution permission. Pure local envelope validation participates in
management through a narrow port, without Secret resolution or physical I/O.
Remote configuration layers travel through authenticated bounded AEP exchange;
content Tool arguments carry only logical target selection and business inputs.

Initialization target 3 reconciles existing Workspaces through the existing fenced
startup mechanism. Provisioning writes no access grants or UsePolicy and preserves
configuration, disablement and existing access decisions. Absent generic Use grants may block Workspace/Tenant defaults; a bounded result/operator warning
reports that limitation while other provisioning continues. The Instance default
is usable in its logical administrative context. #1077/#1078 retain new permission
and policy work.

Authorized selected-Storage Artifact receipts pin their Storage UID/revision.
The independent Artifact backend remains the builtin choice when no default can
be selected in the Flow's Workspace context. A selected reference never falls back
after disablement or revocation. Existing locations, receipts, leases and histories
retain their original adapter. Receipt dependencies
match exact UIDs; another resource at the same name does not inherit them.

## FR #1040 scope correction and validation — 2026-11-08

The maintainer confirmed that policy work remains out of #1040. Automatic grant
initialization was removed, including type UsePolicy mutation, operational Storage
UsePolicy grants, generic grant initialization and first-grant markers. Existing
generic policy evaluation remains the authority. The maintainer then clarified
that generic Use must authorize the complete Storage-family path, without a second
unadministrable embedded UsePolicy lock. That extra Storage/StorageType gate was
removed at the application boundary; no grants are synthesized. Workspace/Tenant
defaults without generic authorization are reported as unavailable; existing Artifact functionality stays usable
through its independent backend. No permission exception or scope approval is
pending. #1077/#1078 retain their deferred requirements.

Validation was completed against application correction `c90f80f`, based on
`integration/fr-1032` at `a27d3d7`, with .NET SDK 10.0.300. Earlier candidate counts
are superseded by these results.

| Check | Result |
|---|---|
| Root restore and Release build | Passed; 0 warnings, 0 errors; audit/analyzers enabled |
| Required Fast lane | 999 passed, 0 failed, 0 skipped; minimum 777, maximum 4 parallel modules |
| Required Integration lane | 1,090 discovered: 1,078 passed, 0 failed, 12 existing optional skips; minimum 954, maximum 2 parallel modules |
| Focused Storage module | 31 passed |
| Focused HTTP/provisioning cases | 6 passed |
| Real SQLite sharing/revocation/restart scenario | Passed; native content and exact identities retained, foreign Tenant refused, synchronization/restarts preserve grants and revocation |
| ADR/LikeC4/full Docusaurus build | Passed; 198 unique ADRs |
| Actual standalone executable | Health 200, Development fixture login 204, Storage catalogue/list 200; builtin versions and Instance default verified |
| Real Docker remove/recreate | Passed; two retained volumes preserve exact Storage/Workspace identities, protected content reference, Artifact receipt and historical content without grant initialization |

No Storage test was skipped. The 12 skips are the existing optional PostgreSQL and
live-model integrations. An initial lane attempt exposed an existing Git test's
exact cancellation-type assertion; isolated test correction `4840c11` accepts valid
derived .NET cancellation exceptions, and the complete required lane was rerun.
The Git provider implementation is unchanged.

The AEP SDK and ASC/AEP package source are unchanged by the authorization correction;
independent checks passed earlier (59 AEP tests and package README/license/notices).
Docker uses the published production-composition probe in a locally assembled
.NET 10.0.8 runtime image with networking disabled. The official
`mcr.microsoft.com/dotnet/aspnet:10.0` image pull was refused by the registry in this
environment; its checked-in Dockerfile remains unverified here.

Cross-branch review of #1079 confirmed that its selector combines generic Use,
enablement and version availability. Its former builtin test expecting a
UsePolicy-related 403 must expect successful authorized creation, and must select
an exact/preferred version rather than assuming the builtin has one version. Its
Storage-specific help text also needs alignment with the current contract. An
isolated test patch was prepared for that branch; no Console source was changed
in #1080. Combined-branch/browser validation is not claimed by these backend checks.
No new reusable UX scenario was added; #1033/#1065 retain their existing gates.

The #1064 integration applies those cross-branch adaptations and the subsequent
maintainer decision to retain one functional pre-release `local@1.0.0`. The
Storage-specific help, builtin version selection, authorized creation/revocation
assertions and request-observation/selector regressions now follow ADR-0200.
Combined validation and the isolated service-fixture correction are recorded in
[the Console reference](../../reference/storage-console.md#validation-evidence--combined-10641040-2026-11-08)
and PR #1079. These checks do not approve the UX or authorize a merge.

## OpenDAL extension — FR #1039

The autonomous Agentstration.Extensions.OpenDal host consumes Apache.OpenDAL 0.3.1
through ASC.Server/ASC.Aep. It contributes executable opendal.fs, opendal.s3 and
opendal.azblob version 1.0.0. One provider translates ASC operations to the same
native Operator/Stream methods for every backend. Backend capabilities and typed
connection requirements stay inside the extension; product modules remain
provider-neutral. See [the OpenDAL reference](../../reference/opendal-extension.md)
and [ADR-0206](../../decisions/0206-opendal-runs-in-an-autonomous-asp-extension.md).

FR #1085 supplies text/blob sessions and bounded replay receipts in the independent
ASC SDK (ADR-0205). OpenDAL stores each logical key directly: there is no aggregate
objects.json, custom content engine, persistent protocol receipt ledger, 128-object
quota or 8 MiB store quota. Optional native conditions/metadata are gated, and native
stream completion never acquires exact commit metadata by a later stat.

The required Integration lane and coverage shard B include the native extension
suite. Offline tests execute real MCP and native filesystem calls, a 9 MiB stream,
concurrent conditional creates, isolation and restart. S3/Azure tests use real native
operators against synthetic local HTTP protocol peers and protected Secret grants;
they do not claim a live cloud/emulator certification. Product integration tests
exercise contributed types, manual exports, protected configuration, revocation
and disablement. Native Linux/Windows distribution and restart checks run in the
dedicated packaging workflow. These backend checks do not approve the deferred
Console/Workplace UX gates owned by #1033/#1065.

## Structured document extension

The scoped Store owns logical collections, their UIDs, schemas and policies
([#1970](https://github.com/gbaudrit/agentstration/issues/1970)).
[ADR-0348](../../decisions/0348-dataspaces-and-storage-collections-during-transition.md)
records the transition from
[Storage configuration](../../decisions/0222-logical-document-collections-remain-storage-configuration.md).
A published [Store profile](../../decisions/0311-store-profiles-select-storage-and-store-type.md)
selects a Storage revision and compatible StoreType. Collection declarations
stay outside the Storage binding digest. Store edits validate the collection
against the provider's document capabilities and schema validator. The document
gateway checks the exact Store and collection UIDs, Storage revision, adopted
profile operations and current permissions. Infrastructure composes ASC and AEP
with the optional autonomous PostgreSQL extension.

Structured Data Source acquisitions and new structured Projection outputs use
an ingestion design that pins the Store, adopted model revision, EntitySet and
mapping. Each producer reserves its write scope. A whole-Store reservation
overlaps every EntitySet. A sealed publication supplies immutable receipt and
member evidence for retained reads. A Projection can also retain an authorized
input publication under its original producer's ownership. A direct Projection
result stays on the Run and creates no Snapshot.

A published Query with a Snapshot policy can select an authorized Snapshot
member. A reviewed Tool can expose that selection. Query continuations preserve
the selected member across pages. Direct reads through the Projection content
API use their own selection and continuation. The
[decision summary](../../reference/structured-documents.md#structured-ingestion-decisions)
tracks current behavior and pending changes.

See [Structured documents](../../reference/structured-documents.md),
[producer freshness](../../decisions/0313-store-producers-govern-context-freshness.md)
and [Projection ownership](../../decisions/0321-projections-own-publication-and-govern-run-payloads.md).
