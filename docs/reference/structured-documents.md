# Governed structured documents

## Structured acquisition

For a structured Data Source, choose a Store with an adopted model, preview
the correspondence from the logical source schema and confirm the mapping. RSS
can use the pinned XML adaptation at this step. Saving the Data Source retains
the Store, model revision, entity set and mapping. Acquisitions publish
through ASC. Query and Tools use the retained publication. Content acquisition
accepts a content-capable Storage or an explicitly enabled direct acquisition.

[The original inventory](https://github.com/gbaudrit/agentstration/issues/1457#issuecomment-8024128563)
and [the consumer review in #1970](https://github.com/gbaudrit/agentstration/issues/1970)
track the move to Store ownership. See [updating existing configurations](storages.md#updating-existing-configurations)
before deploying over an earlier development installation.

## Structured ingestion decisions

The table records the historical baseline on
[main at 00066685](https://github.com/gbaudrit/agentstration/commit/000666858041bb8137464a9ef7ecc311424f508f)
and the decisions for [#1685](https://github.com/gbaudrit/agentstration/issues/1685).
The [consumer inventory](#consumer-inventory) below describes the Store and
Projection contracts on the [milestone 22 integration base](https://github.com/gbaudrit/agentstration/commit/8ca44b9be79555626579c1ae6d70e09d095a4282).
An accepted decision can still require implementation.

| Area | Verified on main at `00066685` | Decision and remaining work |
|---|---|---|
| Native input | The application adapts XML to logical JSON before structured ASC ingestion. | The standalone SDK supports optional inline, progressive and authorized retained input through a shared bounded adapter under [ADR-0347](../decisions/0347-asc-sdk-negotiates-native-structured-input.md) and [#1459](https://github.com/gbaudrit/agentstration/issues/1459). Hosts opt in per binding. Existing product calls continue to supply logical JSON. |
| Storage ownership | Independent DataSpaces share a Storage. The public Storage contract still declares collections. | [ADR-0348](../decisions/0348-dataspaces-and-storage-collections-during-transition.md) records the transition completed in [#1970](https://github.com/gbaudrit/agentstration/issues/1970). |
| Historical defaults | A compatible model could add a defaulted property. Adoption rejected changes to an existing default. | [#1463](https://github.com/gbaudrit/agentstration/issues/1463) implements [ADR-0349](../decisions/0349-adopted-read-models-own-default-values.md). An explicitly adopted read model can replace an existing scalar default. |
| Direct ingestion | An Agent or Flow can submit a governed immutable publication without a Data Source. [#1469](https://github.com/gbaudrit/agentstration/issues/1469) tracked a diagnostic logging issue. | [ADR-0350](../decisions/0350-structured-tools-declare-operations-and-selectors.md) keeps mutations outside the initial ingestion Tool. Application writes remain available separately. |
| Historical queries | A published Query can read an exact acquisition or publication. Knowledge uses its own cursor. [#1461](https://github.com/gbaudrit/agentstration/issues/1461) tracked a lookup limit on long Snapshot histories. | [#1991](https://github.com/gbaudrit/agentstration/issues/1991) implements the governed Snapshot selector and Query continuation described in [ADR-0350](../decisions/0350-structured-tools-declare-operations-and-selectors.md). |

[ADR-0286](../decisions/0286-csdl-conversion-declares-entity-shape-and-key-supply.md)
defines the initial CSDL 4.01 conversion subset. A JSON Schema `$ref` resolves a
schema. It does not infer a relationship. The
[related-set profile](https://github.com/gbaudrit/agentstration/issues/1465)
can use one declared, required outbound reference per EntitySet, with a
scalar foreign key to another set's simple key. It publishes the related
sets atomically and restricts navigation to authorized paths. Check the
provider's capabilities before adopting the model.

The [converter](https://github.com/gbaudrit/agentstration/issues/1455)
emits native numeric and Boolean defaults. ASC also accepts quoted numeric
and Boolean literals written by earlier converter versions. It decodes text,
UUID, date and date-time defaults once, preserving embedded quotes and explicit
time offsets. The executable profile checks defaults against declared string
length, decimal precision and scale, and date-time precision before adoption.
Defaults affect missing properties only. A permitted explicit null,
false, zero or empty string keeps its stored value.

### Reviewing a Store model revision

In the Store model view, select a published CSDL schema and enter a new
model version. **Check compatibility and impact** compares the candidate
with the latest adoption, checks each set with the provider and shows new
sets, added properties and changed defaults. Producer counts refer to the
Store's current bindings and their recorded mappings and publications.
They do not count every historical acquisition. The preview lists up to 64
changes and links the comparison to the full candidate schema. It displays
only visible producers bound to this Store and the mapping version pinned
by each binding. For Data Sources, **Show Queries and Tools** uses the
authorized inventories in the current scope. Each list shows up to 32 entries.
If one inventory is unavailable, the other remains visible.

The preview and adoption endpoints use the same request and Store
`If-Match` header. `POST /api/stores/{name}/adopt/preview` persists nothing.
**Adopt model** calls `POST /api/stores/{name}/adopt` and repeats the checks,
including the exact schema hash. The Store and existing entity sets keep
their identifiers. To acquire newly selected properties, explicitly review
and bind a mapping to the new revision. Published Queries and Tools retain
their version selection rules and approved outputs.

A model may replace an existing non-key scalar default while keeping the
property type, facets and nullability. A default cannot be removed, and an
existing property without a default keeps that strategy. A new property must
allow missing values or declare a supported default. For example, a read
started with a default of 7 keeps 7 across pages after a later adoption
sets it to 8. Only a read selecting the later revision uses 8. The original
publication, record identities and stored payloads remain unchanged.

## Consumer inventory

Under [ADR-0311](../decisions/0311-store-profiles-select-storage-and-store-type.md),
the Store is the independently governed logical space formerly called a
DataSpace. Each Store has its own identity and adopted model.
A published Store profile pins the Storage and StoreType. Collection declarations
belong to the Store. The public `StorageProperties` contract and the Storage
binding digest omit them. [#1970](https://github.com/gbaudrit/agentstration/issues/1970)
reconciles the [earlier consumer inventory](https://github.com/gbaudrit/agentstration/issues/1457#issuecomment-8024128563)
across the Store transition.

| Consumer | Status |
|---|---|
| Data Source configuration, execution, retained reads and Query selection | Structured acquisitions use Store receipts. The Data Source contract rejects collection fields. |
| Storage Console and API | Storage editing retains connection, configuration, limits and grants. Storage collection controls and routes are removed. Declare collections on the scoped Store. |
| Direct document gateway and PostgreSQL | Core verifies the Store UID, collection UID, exact Storage binding and approved operations. The provider receives the selected Store declaration or model through ASC. |
| Tools and retained readers | Query relays pin the published Query and use the selected acquisition or reviewed Snapshot offer. Immutable Store reads preserve the Store, model revision, EntitySet and publication. Document and batch Artifact identities include the owning Store UID. |
| [Nantes alerts profile](https://github.com/gbaudrit/agentstration/tree/8ca44b9be79555626579c1ae6d70e09d095a4282/deploy/bootstrap/profiles/nantes-alertes) | Both Data Sources in `nantes-alertes` use direct content storage. The separate JSONB Storage supplies infrastructure for an explicitly configured Store. |
| [Structured Nantes profile](https://github.com/gbaudrit/agentstration/tree/8ca44b9be79555626579c1ae6d70e09d095a4282/deploy/bootstrap/profiles/rss-2-0-complete) | In `rss-2-0-complete`, RSS maps `/items` to `RssItems` and Nantes OpenAPI maps `/results` to `NantesAlerts`. The two Stores share the PostgreSQL JSONB Storage `rss-2-0-postgresql`. The Knowledge binding exposes the published Query Tool for each source. |
| Structured Knowledge output and Snapshot queries | Preserve exact Store publications or use a declared Store ingestion design. Storage collection declarations no longer configure Knowledge. |

## Structured ingestion and document limits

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
| `MaximumRecordsPerWrite` / `MaximumRecordsPerMutableHead` | 100 / 100 | Store write batch and resulting mutable entity-set head. |
| `MaximumRecordsPerLegacyCollection` / `MaximumPublicationsPerEntitySet` | 10,000 / 256 | Mutable legacy collection records and retained PostgreSQL publications per partition. |
| `MaximumMutationReceiptsPerAuthority` / `MutationReceiptCleanupBatchSize` | 1024 / 256 | Persisted PostgreSQL mutation receipts and incremental cleanup batch. |
| `MaximumCursorCharacters` / `DocumentCursorLifetime` | 4096 / 5 minutes | ASC document cursor size and validity. |
| `DocumentRequestValidity` | 5 minutes | Maximum future deadline for an ASC document mutation and its idempotent retry. |
| `DocumentOperationTimeout` | 30 seconds | ASC document operation, binding HTTP call and MCP transport and handshake deadline. |
| `DocumentDiscoveryTimeout` | 15 seconds | Fallback HTTP deadline for discovery of the Storage extension contribution when `Agentstration:Aep:Discovery:Timeout` is unset. |
| `MaximumDocumentBindingReplyBytes` | 4096 | Maximum protected binding response size. |
| `DocumentBindingLifetime` / `MaximumDocumentBindings` | 30 seconds / 1024 | Protected lease validity and concurrent document bindings in the extension. |

Query responses use the Storage page budget. For a single-set ingestion, ASC
uses the smaller of the Web and provider receipt limits, and rejects an oversized
receipt before calling the provider to prepare the publication.

The `Agentstration:ArtifactStorageReferences` section controls the encoded size
of Artifact references in Web or AppHost. `MaximumStoreReferenceCharacters`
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
Store materialization can read a sealed publication in bounded pages when the
provider grants both document reads and OData queries. It verifies the whole
membership and per-record digests before reconstructing the original order.

For new structured destinations, follow
[Store model adoption](#store-model-adoption-and-postgresql-development-storage).
The independent ASC content profile still serves nonstructured content.

## Contract and responsibilities

| Boundary | Responsibility |
|---|---|
| ASC Abstractions / Server / Client | `asc.documents/1`, canonical MCP schemas, exact logical selection, conditional document operations, query profile pins, protected cursors and optional immutable publication |
| ASC OData | Optional `odata/4.01@1.0` grammar/model binding through Microsoft.OData.Core; no generic public parser AST |
| AEP | Authenticated contribution discovery, typed capabilities and the existing protected `/aep/storage/bindings` exchange |
| Connected Service | Typed host, port, database, username and secured password exports; existing Parameter and Secret resolution |
| Storage | Exact implementation, service and export pins and common operation envelope |
| Store | Exact Store profile publication, logical collection declarations and policies, adopted model and EntitySet identities |
| Infrastructure document gateway | Current scope, Use and permission checks; intersection and operation-specific narrowing; late AEP binding; audit and tracing |
| ToolDefinitions / relays | Explicit Tool publication with fixed destination, operation and contract |
| Projection and Knowledge access | Acquisition and Projection composition, immutable publication, canonical Artifact materializations, exact Snapshot selection and retention leases |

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
    Tool->>Product: Bound operation and exact Store target
    Product->>Product: Reauthorize current scope, Use, operation and limits
    Product->>Service: Resolve explicit exports and short-lived Secret capability
    Product->>Extension: Protected binding on existing AEP channel
    Product->>Extension: Canonical ASC MCP operation
    Extension->>Extension: Enforce fixed selection, policy and query limits
    Extension->>Database: Partitioned parameterized SQL
    Database-->>Caller: Bounded document/page through governed boundaries
```

## Logical collections

Document collections belong to a Store. Each declaration carries a name,
display name, enabled state, schema and policy. The server assigns the
collection UID. Recreating the same name receives a new UID. A collection
reference pins the scoped Store UID and collection UID alongside the exact
Storage revision. A different Store needs its own authorized collection,
even when both Stores use the same Storage connection.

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
`store_collection_schema_invalid` with bounded `validationIssues` paths/codes.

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
unavailable exact version. Avoid enabling verbose MCP payload tracing during
ingestion. [#1469](https://github.com/gbaudrit/agentstration/issues/1469)
tracks exposure of submitted content at Trace level.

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

Create a Store using `POST /api/stores`. Specify either an exact
`profileVersion` or a `newProfile` to publish. The profile fixes the
underlying Storage. Include any collection declarations on the Store.
If creation returns `202 Accepted`, check provisioning before adoption.

For the named [Store routes](https://github.com/gbaudrit/agentstration/blob/8ca44b9be79555626579c1ae6d70e09d095a4282/src/Agentstration.Stores.Api/StoresApi.cs#L124-L168),
supply `scopeRef` and optional `resourceNamespace` query parameters.
The historical `/api/storages/{name}/collections/{uid}` routes no longer
serve this workflow.

| Operation | Purpose |
| --- | --- |
| `PUT /api/stores/{name}/collections` | Replace collection declarations with the current ETag in `If-Match`. |
| `POST /api/stores/{name}/adopt` | Adopt a reviewed model using the current ETag in `If-Match`. Supply `expectedSchemaHash` for subsequent revisions. |
| `POST /api/stores/{name}/ingestion-tools` | Publish an immutable ingestion Tool whose destination matches the route. |
| `POST /api/stores/{name}/related-ingestions` | Publish related EntitySets atomically with a supporting provider. |
| `POST /api/stores/{name}/writes` | Supply `storeUid` in the query and `modelRevisionUid` in the body for an authorized application write. |

Tool publication and execution have separate permission checks. Consumers
must have access to the published operation. Caller arguments cannot replace
a target fixed by the relay. Existing published Flows keep their approved Tool
contracts. The `store.publications.ingest` operation publishes immutable
results. It does not expose mutable application writes.

## Structured acquisitions and document granularity

Structured acquisition binds the exact Store, adopted model, EntitySet and
mapping. The old `documentCollectionUid` field is no longer a valid Data Source
selection. Each acquisition retains its own immutable publication and Artifact
evidence. Subsequent acquisitions preserve the identities of retained results.

For an OpenAPI acquisition returning `{ "total_count": 88, "results": [...] }`,
choose the structural mapping according to the required record shape.

- Select the enclosing object to keep `results` nested. A predicate such as
  `results/any(a:a/status eq 'EN COURS')` selects whole response documents.
- Select the `results` collection as the materialization root for one queryable
  record per item. Review the item schema and the proposed mapping before
  publication. The standard path requires no `json.explode` step.

Explicit [transformation functions](transformation-functions.md) remain
available for business transformations. Use `artifact.explode` only when
separate Artifacts are required. The builtin HTTP acquisition has its own
envelope (`mediaType` and textual `content`). Technical adaptation produces the
logical input to the mapping.

## Structured Knowledge

A Projection can retain the sealed Store references of its input Artifacts.
The Snapshot records the contribution, Store, model revision, entity set,
publication digest, mapping digest, member identities and record contract.
Different contributions can reference different entity sets. A query selects
one exact publication. If a contribution contains several publications, select
the desired `publicationId` along with its `snapshotId`.

Snapshot history scans all Workspace pages before ordering the visible
Snapshots by publication time. A newer published Snapshot can appear before
the active one. Use the exact Snapshot name when comparing or resuming a
historical read. Access checks still apply on each page.

A published Query with a Snapshot policy can read an authorized contribution
from a retained Knowledge Snapshot. A Snapshot Tool requires a reviewed
offer and an exact Query version. The offer controls whether it can
discover metadata, use the current Snapshot or select an exact Snapshot.
Continue with `request.cursor` alone. Execution keeps the original Snapshot
and publication and rechecks authorization on each page. See
[#1991](https://github.com/gbaudrit/agentstration/issues/1991).
The Projection content API retains its
[Knowledge Query cursor](../decisions/0319-core-shortens-knowledge-query-continuations.md).

For a Query pinned to a sealed Store publication, the generic Query Tool and
a dedicated published Tool use the same Query contract. Omit the acquisition
selector. The Store has no Data Source ToolSet. Use the returned Query cursor
to continue reading that publication after an adoption or another ingestion.

A protected MCP connection records the SDK category, severity and event
number. It discards the raw SDK messages, scopes and exceptions because
they can include the ingested or retrieved document.

Configure `definition.structuredOutput` to publish new structured projection
output. Choose a Store, an adopted model revision, an entity-set identity and
a published materialization or an explicit source schema and mapping. The
Console reuses the Store destination and mapping editor. Projection admission
pins that design. The projection prepares each output with a deterministic
publication identity, seals every prepared output and registers the Artifacts
before an immutable Snapshot becomes active. A failed stage leaves the previous
active Snapshot in place. Structured JSON outputs are admitted in arrival order
up to the configured publication limit. The Snapshot records a warning when data
is omitted. A file output remains available for projected file content.

Use `POST /api/projections/{name}/content/query-documents` to query a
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
and, when `AGENTSTRATION_TEST_ASC_POSTGRES` is set, a dedicated local PostgreSQL
database. Set this variable for the API checks below. They exercise Store
ownership, schema binding, Agent and Flow ingestion, restart recovery and
historical Snapshot queries without a live LLM or internet access at execution time.

```bash
dotnet test --solution tests/Agentstration.Extensions.PostgreSql.slnx -c Release
dotnet test --project tests/Agentstration.Api.DataSources.Tests -c Release \
  --filter 'FullyQualifiedName~StorageCollectionsNoLongerExposeMutableRoutes|FullyQualifiedName~CollectionAdoptsExactParentSubschema|FullyQualifiedName~CollectionManagementAcceptsLocalSchemaDefinitions|FullyQualifiedName~StructuredStoreRetainsItsModelAndPublicationsAcrossCoreRestart|FullyQualifiedName~WorkspaceAgentAndFlowPublishIndependentSealedReceiptsWithoutADataSource|FullyQualifiedName~AcquiredJsonProjectsToImmutableStructuredKnowledge' \
  --minimum-expected-tests 6
```

The PostgreSQL CI workflow supplies a disposable loopback database and runs the
real provider rows. Without the variable, optional PostgreSQL rows are explicitly
inconclusive; the deterministic memory path still executes. The separate reusable
UX journey [#1158](https://github.com/gbaudrit/agentstration/issues/1158) remains
blocked until maintainer UX approval and merge, as required by `AGENTS.md`.

See ADRs [0220](../decisions/0220-asp-document-capabilities-and-open-query-profiles.md),
[0221](../decisions/0221-bounded-standard-odata-query-profile.md),
[0223](../decisions/0223-postgresql-jsonb-is-an-autonomous-asp-provider.md),
[0224](../decisions/0224-structured-snapshots-pin-immutable-document-publications.md)
and [0225](../decisions/0225-structured-storage-does-not-define-memory-policy.md).
The Storage-owned design described in the proposal
[ADR-0222](../decisions/0222-logical-document-collections-remain-storage-configuration.md)
is historical. For current Store Profile selection, see
[ADR-0311](../decisions/0311-store-profiles-select-storage-and-store-type.md).

### Knowledge Tool proposals and contribution selection

`GET /api/projections/{name}/tool-proposal` calculates proposed access Tools
from the saved source and metadata. Detailed describe exposes the record schema and exact per-publication profile, options, capabilities and limits independently of Tool argument and response schemas. It returns a `digest`, source identity and
generation, readiness/issues, and per-Tool route, description, contracts,
contribution/profile selection and comparison state. It does not publish or read
content. Existing namespace/scope/context conventions apply.

For localized diagnostics, use the proposal's `issueDetails` array and each
affected Tool's `issueDetail`. Each entry carries a stable `code`. For a
resolved Data Source, an acquisition problem includes the exact `dataSource`
reference (scope, namespace and name) and `dataSourceUid`. For example,
`knowledge_projection_acquisition_missing` means that no successful acquisition
with artifacts is available. A stale dependency does not identify a replacement
resource. The existing `issues` and `issue` fields retain their original
diagnostics. The additional fields do not participate in digest calculation.

Send that digest as `proposalDigest` with the version and approval setting to
`POST /api/projections/{name}/tool-exposure`. A changed reviewed proposal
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
is `POST /api/projections/{name}/content/describe`. Discovery returns recorded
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

## Store model adoption and PostgreSQL development storage

A Store is a scoped resource with its own UID and provider-authorized
model revisions. [Create it from a profile](#api-tools-and-console), then
adopt a reviewed CSDL JSON 4.01 Schema through the Store Console or the
`/api/stores/{name}/adopt` operation. Adoption checks the observed
resource ETag and provider support before saving the model and derived
entity-set UIDs.

The PostgreSQL reference layout includes an independent Store identity
in the physical publication and record partitions. An existing disposable
development database with the previous document layout requires an explicit
reseed into a new empty database and a matching Storage configuration.
Operator-controlled provisioning creates the expected layout in that
database. Ordinary startup preserves existing tables and stored data.

PostgreSQL seals a staged publication only when its partition, publication
ID, digest and model digest all match in the same update. If a later
compatible model attempts to seal the earlier publication, the provider
returns `version_unavailable` and the staged records stay hidden. An
authorized retry with the original model and publication evidence can
still seal the records and recover the same receipt.

## Diagnosing publication failures

The publication step shows diagnostics explicitly published by the extension in
the Flow Run and acquisition details. AEP and ASC carry the provider's code,
bounded display message, and failure category. The category determines retry
eligibility. Agentstration displays the message in the language supplied by the
extension.

For PostgreSQL, a missing or incompatible JSONB layout reports
`store_provider_backend_schema_unavailable` when a schema object is absent,
or `store_provider_backend_schema_column_missing` (SQLSTATE `42703`) when a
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
