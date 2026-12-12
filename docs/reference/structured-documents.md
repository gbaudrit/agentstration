# Governed structured documents

## Structured acquisition on the integration branch

For a structured Data Source, choose a DataSpace with an adopted model, preview
the correspondence from the logical source schema and confirm the mapping. RSS
can use the pinned XML adaptation at this step. Saving the Data Source retains
the DataSpace, model revision, entity set and mapping. Acquisitions publish
through ASC. Query and Tools use the retained publication. Content acquisition
accepts a content-capable Storage or an explicitly enabled direct acquisition.

The cutover in [#1457](https://github.com/gbaudrit/agentstration/issues/1457)
has the following consumer inventory.

| Consumer | Status |
|---|---|
| Data Source configuration, execution, retained reads and Query selection | Structured acquisitions use DataSpace receipts. The Data Source contract rejects collection fields. |
| Storage Console, direct document endpoints and collection Tool relays | Removed. Governed DataSpace writes and direct ingestion Tools are tracked in [#1468](https://github.com/gbaudrit/agentstration/issues/1468) and [#1469](https://github.com/gbaudrit/agentstration/issues/1469). |
| PostgreSQL preview and Nantes fixtures | The Nantes Data Sources materialize into separate entity sets in two DataSpaces, sharing one PostgreSQL JSONB Storage binding. |
| Structured Knowledge output and Snapshot queries | Preserve exact DataSpace publications or use a declared DataSpace ingestion design. Storage collection declarations no longer configure Knowledge. |

## Structured ingestion and document limits

Console sessions and API clients use the same permissions in the selected logical Instance, Tenant or Workspace. Direct record mutations require the owning DataSpace scope. `data-spaces/ingest` covers append and create, `data-spaces/update-records` covers updates, and upsert requires both. `data-spaces/delete-records` and `data-spaces/replace-head` control the destructive operations individually. Related ingestion checks both exact entity sets. Publishing an ingestion Tool requires `data-spaces/publish-ingestion-tool` in a Workspace, and invoking the resulting Tool still requires the ingestion permission.

Publishing a materialization version and binding it to a DataSpace are separate permissions. Confirming a mapping verifies all requested write permissions before publication. Creating the destination requires DataSpace creation and model adoption, and sharing a schema adds schema creation and version publication. Previewing actual captured records uses `source-samples/read-payload` on the source sample.

Query version publication, execution, Tool publication, and changing exposure use distinct permissions. Updating an exposed Tool as part of version publication requires the exposure and Tool publication permissions. Publishing a version alone leaves the Tool catalog unchanged. Knowledge permissions distinguish content operations, projection launch and active Snapshot selection. A read that starts preparation also requires permission to start a projection. Acquisitions and projections retain the originating PAT identifier through recovery and their Flow Runs. They revalidate the PAT on the exact logical scope before resuming execution.

Set these limits under `Agentstration:StructuredIngestion` in the Web and PostgreSQL extension settings.
When running through AppHost, set the section in AppHost to forward overrides to both processes.
For a process environment override, use keys such as `Agentstration__StructuredIngestion__MaximumInputBytes`.

| Setting | Default | Scope |
|---|---:|---|
| `MaximumInputBytes` | 10 MiB | Original content before adaptation, including retained objects. |
| `MaximumLogicalBytes` | 10 MiB | Logical JSON sent to ASC, including properties later excluded by the mapping. |
| `MaximumJsonDepth` / `MaximumJsonArrayItems` | 16 / 1024 | JSON nesting and non-record arrays in single-set ingestion. The mapped record collection has its own limit. |
| `MaximumRecordsPerPublication` | 10,000 | New records per entity set or per Knowledge JSONB snapshot publication. |
| `MaximumDefinitionBytes` | 64 KiB | An effective model, logical source schema, mapping or adaptation definition. |
| `MaximumRequestBytes` | 100,000 bytes | Protected binding requests and ordinary document operations. |
| `MaximumIngestionRequestBytes` | 11 MiB | Full MCP request budget for ingestion and document publication, including protocol overhead. |
| `MaximumIngestionReceiptBytes` | 4 MiB | Structured ASC reply for the member evidence of a single-entity-set ingestion. |
| `MaximumDocumentBytes` / `MaximumResultBytes` | 64 KiB / 192 KiB | An ASC document and a serialized document-operation result, including a query page. |
| `DefaultPageSize` / `MaximumPageSize` | 50 / 100 | Default Storage document policy and maximum admitted page size. |
| `MaximumSelectedDocumentIds` | 100 | Exact document subset per protected binding. |
| `MaximumRecordsPerWrite` / `MaximumRecordsPerMutableHead` | 100 / 100 | DataSpace write batch and resulting mutable entity-set head. |
| `MaximumRecordsPerLegacyCollection` / `MaximumPublicationsPerEntitySet` | 10,000 / 256 | Mutable legacy collection records and retained PostgreSQL publications per partition. |
| `MaximumMutationReceiptsPerAuthority` / `MutationReceiptCleanupBatchSize` | 1024 / 256 | Persisted PostgreSQL mutation receipts and incremental cleanup batch. |
| `MaximumCursorCharacters` / `DocumentCursorLifetime` | 4096 / 5 minutes | ASC document cursor size and validity. |
| `DocumentRequestValidity` | 5 minutes | Maximum future deadline for an ASC document mutation and its idempotent retry. |
| `DocumentOperationTimeout` | 30 seconds | ASC document operation, binding HTTP call and MCP transport and handshake deadline. |
| `DocumentDiscoveryTimeout` | 15 seconds | HTTP deadline for discovery of the Storage extension contribution. |
| `MaximumDocumentBindingReplyBytes` | 4096 | Maximum protected binding response size. |
| `DocumentBindingLifetime` / `MaximumDocumentBindings` | 30 seconds / 1024 | Protected lease validity and concurrent document bindings in the extension. |

Query responses use the Storage page budget. For a single-set ingestion, ASC
uses the smaller of the Web and provider receipt limits, and rejects an oversized
receipt before calling the provider to prepare the publication.

The `Agentstration:ArtifactStorageReferences` section controls the encoded size
of Artifact references in Web or AppHost. `MaximumDataSpaceReferenceCharacters`
defaults to 2,500,000 and `MaximumReferenceCharacters` defaults to 131,072. The
same settings apply to registration and reads. Before
sealing any new Knowledge publication, Web checks each reference and reserves
space for the maximum encoded content length. Keep enough room for retained
references when reducing this setting.

HTTP acquisition and XML adaptation also enforce their own configured
`DataSourceContent`, `FunctionContent` and `XmlContent` budgets. Retained
content uses the configured `StorageContent` budgets. The Storage envelope can
set a tighter document, result or page limit than the host configuration. The
effective policy uses the smallest authorized values across Web, the extension
and the envelope. New `postgresql.jsonb` bindings should use Storage type
`1.1.0`, which accepts positive numeric envelope limits and inherits the host
settings when they are omitted. An existing `1.0.0` pin keeps its original
envelope schema. Existing explicit envelope values also continue to constrain
the effective policy until edited.
Align the Web and provider settings when increasing the logical payload budget,
and leave room for JSON encoding and the MCP envelope in the wire budget.
Aspire passes `Agentstration:StructuredIngestion` to Web and the PostgreSQL
extension. When running the processes separately, configure the section on both.
Knowledge JSONB publication retains the first documents produced by the
projection up to the configured count limit. A completed publication carries
an explicit warning with the received, published and omitted counts when the
limit is exceeded. The retained documents still form one immutable Snapshot.
Structured acquisition enforces its own count limit before publication.
Pagination, JSON nesting, arrays within a document, wire size, logical bytes
and execution deadlines use independent budgets. Stored Data Source Queries use
`Agentstration:DataSourceContent:DocumentQueryMaximumBytes`,
`DocumentQueryMaximumCursorCharacters`, `DocumentQueryCursorLifetime`,
`DocumentQueryDefaultPageSize` and `DocumentQueryMaximumInventory` before applying the Storage policy. Current
runtime limits can be advertised to new Tool publications. Tools with immutable
older schemas retain their published argument bounds.
DataSpace materialization can read a sealed publication in bounded pages when the
provider grants both document reads and OData queries. It verifies the whole
membership and per-record digests before reconstructing the original order.

## Previous collection design

The sections below describe the previous collection contract and the remaining
Knowledge implementation. The original delivery had a separate ASC content
profile and an autonomous PostgreSQL JSONB provider.

## Contract and responsibilities

| Boundary | Responsibility |
|---|---|
| ASC Abstractions / Server / Client | `asc.documents/1`, canonical MCP schemas, exact logical selection, conditional document operations, query profile pins, protected cursors and optional immutable publication |
| ASC OData | Optional `odata/4.01@1.0` grammar/model binding through Microsoft.OData.Core; no generic public parser AST |
| AEP | Authenticated contribution discovery, typed capabilities and the existing protected `/aep/storage/bindings` exchange |
| Connected Service | Typed host, port, database, username and secured password exports; existing Parameter and Secret resolution |
| Storage | Exact implementation/service/export pins, common operation envelope and logical collection declarations |
| Infrastructure document gateway | Current scope, Use and permission checks; intersection and operation-specific narrowing; late AEP binding; audit and tracing |
| ToolDefinitions / relays | Explicit immutable Tool publication; fixed Storage revision, collection, policy and profile |
| Knowledge | Acquisition/projection composition, immutable publication, canonical Artifact materializations, exact Snapshot selection and retention leases |

No agent argument chooses a physical SQL schema, table, connection string or
credentials. A Storage Type binds compatible service exports explicitly; it does
not require that the Connected Service Type came from the same extension.

```mermaid
sequenceDiagram
    participant Caller as Agent or Flow
    participant Tool as Governed relay
    participant Product as Document gateway
    participant Service as Connected Service / Secrets
    participant Extension as AEP / ASC provider
    participant Database as Optional PostgreSQL
    Caller->>Tool: Public operation arguments
    Tool->>Product: Fixed exact Storage, collection, profile
    Product->>Product: Reauthorize current scope, Use, operation and limits
    Product->>Service: Resolve explicit exports and short-lived Secret capability
    Product->>Extension: Protected binding on existing AEP channel
    Product->>Extension: Canonical ASC MCP operation
    Extension->>Extension: Enforce fixed selection, policy and query limits
    Extension->>Database: Partitioned parameterized SQL
    Database-->>Caller: Bounded document/page through governed boundaries
```

## Logical collections

Collections are bounded Storage configuration, rather than another resource or a
Data Source mode. A Data Source still owns governed acquisition. Each collection
declares `uid`, `name`, `displayName`, `enabled`, `schema` and `policy`.
The server assigns its UID. Removing and recreating the same name creates a new
identity and never reattaches old documents. Collection changes participate in the
Storage binding digest and require explicit reconciliation. Existing dependencies
continue to protect exact historical references.

The policy separates `get`, `put`, `delete`, `query`, `publish`, allowed profile
IDs and page/document/result limits. It can only narrow the Storage envelope.
Execution reuses `runs/execute` and the existing `resources/read`,
`resources/write` or `resources/delete` permission, plus scoped Resource Use.
No second permission registry is introduced.

## Query profiles

A request pins `{id, version, encoding, modelDigest}` from discovery. IDs and
encodings are open strings. An unknown version, encoding or model fails rather
than falling back. Other profiles can carry text encoded as JSON or structured
objects; the generic client, server and Tool query payload are not OData AST types.

The initial profile uses standard OData expressions in a JSON options object:

```json
{
  "$filter": "status eq 'degraded' and metrics/errorRate gt 0.1",
  "$orderby": "timestamp desc",
  "$select": "status,metrics/errorRate,timestamp"
}
```

The outer ASC request supplies `pageSize` and an optional opaque `cursor`. The
profile does not expose `$top`, `$skip`, SQL, joins, `$expand`, arbitrary functions
nested lambda captures or nested transformation pipelines. Supported features include comparisons,
`and`/`or`/`not`, bounded `in`, `contains`/`startswith`/`endswith`, `any`/`all`,
explicit selection, sort, and one simple aggregation:

```json
{
  "$apply": "groupby((service),aggregate($count as Count,metrics/errorRate with sum as Total))"
}
```

This is a bounded OData query profile over MCP, not a complete OData HTTP server.
Discovery states the subset. Sorting and grouping require declared scalar fields;
sum requires a declared number. An optional document JSON Schema builds the model.
The bounded supported schema keywords are `type`, `properties`, `required`,
boolean `additionalProperties`, `items`, `minimum`, `maximum`, `minLength`,
`maxLength`, `minItems`, `maxItems`, `enum`, local `$defs`/`$ref`, nullable `anyOf`,
asserted `date-time`/`uri` formats and annotations. One type plus optional `null`
is supported, including `anyOf` with one typed branch and one unconstrained null
branch. Reference siblings are limited to annotations. References must be local
JSON Pointers; remote references, cycles and unsupported unions fail explicitly.
Schema size uses `MaximumDefinitionBytes`. Local reference expansion accepts up to eight levels and 2,048 expanded nodes.
Validation uses JsonSchema.Net without remote resolution. The original schema
remains stored and hashed; expansion is only an internal validation/query model.
This ASC profile does not change the separate Schema-family contracts attached
to acquired Artifacts. Shared Schema discovery/adoption across OpenAPI, Artifacts
and collections is tracked separately in [#1172](https://github.com/gbaudrit/agentstration/issues/1172).
Invalid collection definitions return
`storage_collection_schema_invalid` with bounded `validationIssues` paths/codes.

Missing values compare as null. `eq null` matches missing and explicit null;
`ge`/`le` are true for two nulls, and other ordered null comparisons are false.
Non-null comparisons use JSON types without string-to-number coercion.
Numbers must be exactly representable as .NET decimal; strings use Unicode
code-point order. Sort adds document ID as a final ascending tie breaker, with
null first ascending and last descending. Mutable keyset pages may observe
concurrent writes; immutable Snapshot pages retain their sealed selection.

The `MaximumOData*` settings in `StructuredIngestion` control query and
per-option length, expression nodes and depth, sort and group keys, selected
paths, aggregates and in-list values. The respective complexity defaults are
64 expression nodes, depth 12, four sort keys, four grouping keys, 16 selected
paths, eight aggregates and 32 in-list values. Aggregate results fit one bounded page or fail explicitly. Request
payloads, parsing, SQL execution and cancellation remain bounded. Cursor integrity
binds caller/grant, StoreRef, collection/publication, exact profile/model, query
and page size. ASC and Knowledge configure their cursor lifetimes separately
(5 and 4 minutes by default). Knowledge also requires an existing retention lease.

Get accepts an optional exact current revision. Put without `expectedRevision`
creates only; replacement and deletion require the current revision. Retrying an
uncertain mutation must preserve request ID, deadline and arguments. There is no
automatic mutation retry. Structured errors include conflict, unsupported profile,
invalid query/reference, schema validation, limit, timeout/cancellation and
unavailable exact version. Errors and traces do not log document bodies or Secrets.

## Optional PostgreSQL extension

Publish or run `src/extensions/Agentstration.Extensions.PostgreSql` independently, enroll it
through the existing AEP workflow and explicitly create its Connected Service and
Storage. The contributed `postgresql.jsonb@1.0.0` requirements are typed `host`,
`port`, `database`, `username` and secured `password`. No automatic connection or
Storage is created. Configuration is `{}`; the envelope contains document policy
fields. Enable desired write/delete/publication rights explicitly.

`PostgreSqlDocuments:AllowedClients` or explicitly allowed paired enrollment
governs transport callers. `AllowPairedClient` requires `Aep:EnrollmentMode` to be
`PairingCode`. Existing shared-key enrollment is also supported. Scope assignment verifies the
manifest using the existing registration Secret and passes that authenticated
manifest to the shared contribution provisioners. TLS defaults to
VerifyFull; `AllowLoopbackWithoutTls` applies only to an explicitly configured
loopback host. `ProvisionSchema=true` is an operator-owned setup option. Production
roles can instead receive the provisioned tables and DML rights separately from
the provisioning role.

The extension owns the `asc_jsonb` layout. Compound keys independently constrain
Store, binding, collection, publication and document. A path-ops GIN index supports
the extra containment predicate used for declared scalar equality. Typed range
and sort expressions can use bounded scans; SQL timeouts and collection limits
remain enforced. Operator tuning must be benchmarked against the actual workload.
Capacity uses the configured legacy collection, publication and mutation-receipt
limits. Retire old publications using the governed producer lifecycle.
`PostgreSqlDocuments` configures `ConnectionTimeoutSeconds` (10),
`CommandTimeoutSeconds` (10), `ProvisioningCommandTimeoutSeconds` (30),
`MaximumPoolSize` per exact connection configuration (4), and
`SecretRequestTimeout` (10 seconds). AppHost forwards these overrides to the extension.

Aspire startup is opt-in with `PostgreSqlDocuments:Enabled=true`. It starts the
extension and reuses development AEP enrollment; it does not provision a database
or invent service bindings. The default product still runs without PostgreSQL.
The independently versioned OCI distribution uses catalogue ID `postgresql` and the
shared `Dockerfile.extension`; see [image packaging](../contributing/image-packaging.md#postgresql-document-storage-extension).
The existing `deploy/postgresql-documents/Dockerfile` remains a development build recipe.

Relational access to existing databases, governed SQL, JSONPath, full-text search,
pgvector, embeddings and hybrid Search are future profiles/capabilities. None is
required or exposed by this delivery.

## API, Tools and Console

Under `/api/storages/{name}/collections/{uid}`, with explicit `scopeRef` and
optional `namespace`, use `GET capabilities`, `GET documents/{id}`,
`POST documents`, `POST delete`, `POST query` and `POST tools/publish`.
Tool publication chooses explicit operations, a version and, for query, an exact
discovered profile. Metadata discovery intersects the authenticated contribution
and current policies without resolving Secrets or probing the physical database. Published Tools are assigned explicitly to agents or Flows;
they are not automatically granted. Draft and published document relays appear
as Storage dependencies and prevent destructive deactivation or rebinding. Query/write/delete rights are independently
restricted. Relay-fixed arguments cannot be replaced by caller JSON or the LLM.
Document Tools and the structured Knowledge query Tool explicitly declare an
object output contract. Published Flows pin that contract through the existing
Tool contract resolver; query-language and document-model pins remain independent.
Republish structured relays from earlier integration builds before using them
directly from a Flow, then republish consuming Flows to pin the new contract.

The Storage editor declares collections and their rights/schema. Storage details
inspect effective capabilities, verify operations and explicitly publish a Tool.
All UI labels are available in en-US and fr-FR. An expired or uncertain mutation
retains its original identity for an explicit retry; changing the draft creates
a new request. Documents entered in the verification screen are persisted.

Document-only Storages require an explicit collection in both source editors.
The forms explain missing read/query/publication rights or an empty collection
catalog and link to the Storage definition before allowing submission.

## Structured acquisitions and document granularity

A Data Source dataset can explicitly pin `documentCollectionUid` alongside its
exact Storage revision. An acquired JSON object is canonicalized, stored in its
own immutable publication and registered as an Artifact with the existing
acquisition contract/provenance. Publication identity includes the source and
acquisition UIDs. Exact reads and retention retirement reuse that publication;
later acquisitions cannot replace historical results. This path requires an
enabled collection permitting read/query/publication, with current grants and
the existing dataset read/write intent. Content-backed acquisitions retain their
existing behavior. Non-object results need explicit normalization and are refused.

For an OpenAPI acquisition returning `{ "total_count": 88, "results": [...] }`,
the complete response is one document. Its collection schema can describe nested
objects, arrays and local definitions. `results/any(a:a/status eq 'EN COURS')`
selects complete response documents containing a matching alert; it does not
flatten, trim or count individual array entries. JSON strings retain the profile's
string comparison semantics even when their date-time format is validated.

Publishing one queryable record per array element uses `json.explode` with
`path: /results` and the exact item schema. Configure it in Data Source or
Knowledge binding transformations before materialization. One logical Artifact
retains the collection identity, while Storage materializes independent records;
`artifact.explode` separately creates multiple Artifacts. Schema selection alone
does not extract data. The collection query model must describe the stored record,
for example the sub-schema `/properties/results/items`, rather than the acquisition
envelope. See [transformation functions](transformation-functions.md).
The builtin HTTP acquisition has a different output envelope (`mediaType` and
textual `content`); consumers must use the actual operation's output shape.

## Structured Knowledge

A projection can retain the sealed DataSpace references of its input Artifacts.
The Snapshot records the contribution, DataSpace, model revision, entity set,
publication digest, mapping digest, member identities and record contract.
Different contributions can reference different entity sets. A query selects
one exact publication. If a contribution contains several publications, select
the desired `publicationId` along with its `snapshotId`.

Configure `definition.structuredOutput` to publish new structured projection
output. Choose a DataSpace, an adopted model revision, an entity-set identity and
a published materialization or an explicit source schema and mapping. The
Console reuses the DataSpace destination and mapping editor. Projection admission
pins that design. The projection prepares each output with a deterministic
publication identity, seals every prepared output and registers the Artifacts
before an immutable Snapshot becomes active. A failed stage leaves the previous
active Snapshot in place. Structured JSON outputs are admitted in arrival order
up to the configured publication limit. The Snapshot records a warning when data
is omitted. A file output remains available for projected file content.

Use `POST /api/knowledgesources/{name}/content/query-documents` to query a
contribution. The service validates OData syntax and model binding before
starting automatic preparation. A historical Snapshot uses its own adopted model
and reauthorizes access. The API accepts an optional exact profile constraint.
A query returns one of these states.

- `preparing` supplies `preparationId` and `retryAfterMilliseconds`. Add the
  identifier to the original arguments and retry after the interval. Keep the
  same contribution, query, page size and optional profile.
- `ready` returns the exact `snapshotId`, page and optional `nextCursor`. Continue
  with that cursor and the same contribution. Published Tools bind the contribution.
- `empty` identifies the Snapshot whose query returned no matches.
- `failed` reports a terminal preparation failure. A rejected request returns a
  problem response with a stable diagnostic. An Agent receives a bounded
  `{state:"failed", error:{code,message}}` result for correctable Tool errors.

A Query Tool invoked by a platform Agent or through MCP waits on the existing
preparation for up to `Agentstration:KnowledgeAccess:ToolPreparationWait`
(60 seconds), then queries the exact Snapshot if it is ready. REST and Console
use `ClientPreparationWait` (150 ms). After that wait, the response exposes a
continuation with `PreparationRetryAfterMilliseconds` (500 ms). The relay's
default invocation timeout is 90 seconds, and a caller can cancel earlier.
The `KnowledgeAccess` section also sets the description, document, read chunk,
text, cursor, regex, session and concurrent preparation limits.

Omit unused options. Use field predicates such as `status eq 'active'` and select
or sort by fields on the exact entity set. Use `publishedAt desc` for Nantes news
and `debut desc` for its alerts. `eq(true)` and Boolean `$filter` options are invalid.

## Deterministic validation

The provider test project runs the same MCP cases with a bounded memory fixture
and, when `AGENTSTRATION_TEST_ASC_POSTGRES` is set, a dedicated local PostgreSQL.
Product tests exercise real AEP contributions, late-bound Secrets, MCP, separate
agent relays, acquired JSON normalization and historical Snapshot queries. They
require neither an LLM nor internet access at execution time.

```bash
dotnet test --project tests/Agentstration.Extensions.PostgreSql.Tests -c Release
dotnet test --project tests/Agentstration.Api.Resources.Tests -c Release \
  --filter 'FullyQualifiedName~TwoAgentRelaysUseLateBoundExports|FullyQualifiedName~AcquiredJsonProjectsToImmutableStructuredKnowledge'
```

The PostgreSQL CI workflow supplies a disposable loopback database and runs the
real provider rows. Without the variable, optional PostgreSQL rows are explicitly
inconclusive; the deterministic memory path still executes. The separate reusable
UX journey [#1158](https://github.com/gbaudrit/agentstration/issues/1158) remains
blocked until maintainer UX approval and merge, as required by `AGENTS.md`.

See ADRs [0220](../decisions/0220-asp-document-capabilities-and-open-query-profiles.md),
[0221](../decisions/0221-bounded-standard-odata-query-profile.md),
[0222](../decisions/0222-logical-document-collections-remain-storage-configuration.md),
[0223](../decisions/0223-postgresql-jsonb-is-an-autonomous-asp-provider.md),
[0224](../decisions/0224-structured-snapshots-pin-immutable-document-publications.md)
and [0225](../decisions/0225-structured-storage-does-not-define-memory-policy.md).

### Knowledge Tool proposals and contribution selection

`GET /api/knowledgesources/{name}/tool-proposal` calculates proposed access Tools
from the saved source and metadata. Detailed describe exposes the record schema and exact per-publication profile, options, capabilities and limits independently of Tool argument and response schemas. It returns a `digest`, source identity and
generation, readiness/issues, and per-Tool route, description, contracts,
contribution/profile selection and comparison state. It does not publish or read
content. Existing namespace/scope/context conventions apply.

Send that digest as `proposalDigest` with the version and approval setting to
`POST /api/knowledgesources/{name}/tool-exposure`. A changed reviewed proposal
returns `409` with `knowledge_tool_proposal_stale`; refresh and review before
retrying. Legacy explicit publication calls without a digest still calculate
current eligibility, but do not assert a previous review.

Every new exposure includes a source-owned describe relay. Its immutable
`exposure` and `exposureScope` are fixed internally. Call the source overview
with `{}` for a compact input catalogue (`detailLevel: "overview"`), then call
the selected contribution's `describeTool` with its `describeArguments` (normally
`{}`) for its contracts (`detailLevel: "input"`). Both calls can omit
`snapshotId` to use the active Snapshot when available.
The input-level Tool pins the exact published input internally; callers cannot
supply or override the fixed `input`. New publications accept `snapshotId` directly
at Tool level. Other declared access parameters (`pageSize`, `cursor`, `pattern`,
`documentId`, etc.) also sit directly at Tool level; `query` remains a structured
object. The schema leaves these parameters optional. Initial query calls require
`query` (use `{}` for no filter); continuations require `cursor` alone. The existing
operation validators enforce these conditional rules and defaults.
Each contribution exposes `name` (the binding name), `input` (its published route
identifier), `describeTool`, `inputFixed` and the complete `describeArguments`.
For an older exposure with no input-level describe member, discovery points to
the assigned source-wide describe Tool and includes the selector in its exact
argument layout. Existing versions retain their `request` envelope; discovery and
model instructions follow each assigned immutable contract. To adopt the flat
layout, refresh the proposal, publish a new version and update the consumer pin.
The source-wide describe still accepts exact exposed route identifiers or
unambiguous binding names; unknown, ambiguous and unassigned inputs are refused. Discovery also returns
`invocationInstructions` for the current detail level. The detailed response
exposes the contribution's data Tools and guides the caller to use them. It
omits describe routes. Detailed input metadata separates whole-Artifact
`schemas` from object-level `recordSchemas`.
One Artifact may contain several records; contribution queries select its exact
member IDs, and `documentArtifacts`/`records` retain the logical Artifact and
member ordinal across pages. Access relays
use flat arguments for new publications, for example
`{ "snapshotId": "<returned id>", "pageSize": 50, "query": {} }`.
The relay explicitly publishes `inputEnvelope: request` and reconstructs the native
request on the server before injecting its protected source/profile/contribution
bindings. It validates the flat public input and the reconstructed native input;
callers cannot supply a `request` wrapper or override fixed fields. No runtime
argument repair or model-only schema flattening is involved.
For `odata/4.01`, `query` uses dollar-prefixed option names and OData
expressions, such as `"$filter": "status eq 'open'"`, using fields from discovery.
`filter` and SQL-style `==` are not supported. Query guidance uses shape-only
examples and requires actual field paths from the contribution's `recordSchemas` and values
from the request or observed data. Fields declared under an array's `items` are
not root-level columns. For an envelope model, `any`/`all` select whole matching
documents without trimming or sorting their nested arrays; use record extraction
before publication when filtering, sorting and paging individual items is needed.
The overview returns
`toolSummaries` and input descriptions while omitting full `tools` contracts,
contribution schemas and document-ID lists. Detailed selection refuses unknown
or unassigned inputs with `knowledge_describe_input_not_exposed`. The native REST operation
is `POST /api/knowledgesources/{name}/content/describe`. Discovery returns recorded
metadata and exact published access references, including their callable names.
Agent calls are filtered by the trusted assigned Tool inventory, not an inventory
supplied in business arguments. An unavailable or retired Snapshot is reported
as metadata, without granting content access or initiating preparation.

Business descriptions are live metadata: a nonempty input override wins over
the bound Data Source description. Updating these descriptions/display names
preserves executable generations and existing publications; ETags still change.
Presentation is refreshed for runtime Tool descriptions and for describe calls.
The runtime system prompt lists assigned source overview Tools separately from
assigned contribution describe Tools. The Agent can call a contribution's
describe directly when no overview is assigned for its source. After reading
the desired contracts, the Agent consults each exposed input with focused data
operations and reports unavailable or unconsulted inputs. Discovery alone is not data consultation.
The Agent is instructed to invoke needed Tools rather than end with a plan or a
promise of future calls, and to finish with the requested result or a specific
blocker. Runtime continuation still depends on actual structured Tool calls;
a text-only response with finish reason `stop` is a completed model response,
not proof that an output-token ceiling was reached.
The authoritative AWP model gateway adds its current UTC reference time to model
instructions, using the server TimeProvider. Relative dates can use this reference
and an explicitly supplied user/source time zone. This per-call context does not
rewrite the authored Agent revision or immutable execution material.
Invocation guidance from the assigned immutable Tool remains available when live
Source metadata cannot be resolved; it grants no extra data or metadata access.
Server logs and material-resolution trace tags report presentation coverage and
unavailable metadata counts without logging prompts or content.
Executable selections/contracts remain pinned to their published versions.

Contribution access relays also fix `request.contribution` and, for structured
queries, `request.profile`. Read/search/query APIs retain their source-wide mode
when contribution is absent. A selected contribution is identified by its binding
name and exact Data Source UID within the source. The returned `snapshotId`
allows callers to reuse one publication across operations. Cursors additionally
bind the contribution and cannot be transferred to another contribution Tool.
Structured pages include `documentArtifacts` to map returned record IDs to their
logical Snapshot Artifacts.

`StorageDocumentCapabilities.DocumentSelection` advertises implemented trusted
read-only document subsets. The gateway requires this capability and an exact
publication for a non-null `StorageDocumentTarget.DocumentIds`. ASC's corresponding
policy set is bounded by `MaximumSelectedDocumentIds` (100 unique logical IDs by default); null means unrestricted within
the already authorized collection/publication, while an empty set selects no
records. Intersection never widens a set. Subset policies cannot authorize
mutation/publication and fail for providers without explicit subset support.
PostgreSQL applies the parameterized restriction before aggregates and paging.
No IDs or physical selectors become caller-editable relay arguments.

## DataSpace model adoption and PostgreSQL development storage

A DataSpace is a scoped resource with its own UID and provider-authorized
model revisions. Create it with an exact Storage reference, then adopt a
reviewed CSDL JSON 4.01 Schema through the DataSpace Console or the
`/api/data-spaces/{name}/adopt` operation. Adoption checks the observed
resource ETag and provider support before saving the model and derived
entity-set UIDs.

The PostgreSQL reference layout includes an independent DataSpace identity
in the physical publication and record partitions. An existing disposable
development database with the previous document layout requires an explicit
reseed into a new empty database and a matching Storage configuration.
Operator-controlled provisioning creates the expected layout in that
database. Ordinary startup preserves existing tables and stored data.

## Diagnosing publication failures

The publication step shows diagnostics explicitly published by the extension in
the Flow Run and acquisition details. AEP and ASC carry the provider's code,
bounded display message, and failure category. The category determines retry
eligibility. Agentstration displays the message in the language supplied by the
extension.

For PostgreSQL, a missing or incompatible JSONB layout reports
`data_space_provider_backend_schema_unavailable` when a schema object is absent,
or `data_space_provider_backend_schema_column_missing` (SQLSTATE `42703`) when a
layout is missing a required column, such as `asc_jsonb.publications.space_id`.
Provisioning creates missing objects and leaves existing table layouts as they
are. Use an empty, explicitly provisioned database for a development reseed.
Authentication, PostgreSQL permissions, TLS,
and protected Secret access each have their own diagnostics. The extension trace
records the PostgreSQL SQLSTATE when available.

Temporary Storage failures can retry within `PublicationWriteTimeout`, which
defaults to four minutes from the first write and respects the ASC validity window.
`Agentstration:DataSourceContent:MaximumPublicationAttempts` includes the first
attempt. `PublicationRetryInitialDelay` and `PublicationRetryMaximumDelay` in the
same configuration section bound the exponential delay. The defaults are six
attempts, a two-second initial delay, and a twenty-second delay cap. Configuration
and authorization failures end the step with their cause. The acquisition retry
reuses the accepted publication within its original write window. For an expired
write window, start a new acquisition explicitly once the original outcome has
been checked.
