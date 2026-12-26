# Data Sources and Knowledge Sources

Data Sources and Knowledge Sources solve different problems:

- a **Data Source** governs how Agentstration acquires content from an origin;
- a **Knowledge Source** defines the view that Agents and users consult after one or more acquisitions have been projected into an immutable Snapshot;
- the existing **Source** resource family distributes versioned configuration and Pack content. It does not acquire business content and is not an alias for Data Source.

```text
origin
  -> Data Source Profile
  -> Data Source acquisition
  -> durable governed Artifacts
  -> optional per-binding transformation
  -> Knowledge projection
  -> immutable Snapshot
  -> read, search_regex, or get_status
```

## Acquire once, project many times

A historical Data Source owns the origin identity, configuration, enabled state, and profile reference. Its Data Source Profile owns the reusable configuration schema, acquisition Flow, governed Tool bindings, limits, and policies. Profiles have editable drafts, immutable published revisions, and one active revision. Native datasets instead pin an Operation, saved parameters and Storage; they do not require a historical Profile.

Data Sources and profiles may be owned at instance, tenant, or Workspace scope. References follow ancestor-only visibility and explicit descendant-use grants: a Workspace may consume an authorized Workspace, tenant, or instance resource, while a tenant resource cannot depend on a Workspace resource. Profile publication resolves dependencies from the profile owner scope and pins the exact Flow version and integrity hash plus Tool and provider identities and generations. The acquisition Flow currently has to share the profile's exact scope because #751 has not yet exposed Flow identities to the shared access-policy overlay; ancestor Flows fail closed instead of inheriting visibility as authorization. The consuming Workspace validates those immutable pins without rebinding names, then records the exact source, active profile revision, limits, policies, and returned Artifact manifest in its isolated acquisition state.

The acquisition Flow declares:

```yaml
definition:
  metadata:
    flow.contract: datasource.acquisition/v1
```

The Flow returns a bounded Artifact manifest. Acquisition Tools remain generic: an HTTP or crawler Tool does not need to know that its output may later feed Knowledge.

Data Source discovery and acquisition Flow inputs use camelCase for typed contract properties, including nested profiles and promoted targets (`profile.name`, `target.selector`). Normal dispatch and recovery reconstruct the same contract from the persisted snapshots. Extension-owned JSON values, including configuration, parameters, schemas, and selectors, retain their original property names and values at every depth.

In the Console, **Discovery** opens on **Results**, which contains discovered choices and promoted acquisition targets. **History** shows discovery runs, their states, and scoped Flow Run links. Switching between these views keeps automatic updates active while a discovery is running.

The choice button shows **Promote** for a new target, **Already promoted** (disabled) for a current target, and **Reconcile** for an obsolete matching target after a new successful discovery. Reconciliation adopts the eligible choice while retaining the target identity. A name used by another choice remains unavailable. Updates use the target's observed ETag: after a concurrent change, refresh and review the target before retrying. Existing acquisition snapshots retain their original discovery evidence.

## Project one or more Data Sources

An Instance-, Tenant-, or Workspace-owned Knowledge Source binds between one and thirty-two visible Data Sources. The definition pins the exact Data Source and its native dataset definition or historical active profile identity plus the exact projection and optional custom retrieval and transformation Flow versions and integrity hashes from its owner scope. Protected ancestor dependencies require explicit descendant-use authorization; ambiguous or stale references fail closed. Each named binding can use its latest successful Workspace acquisition or an explicitly selected successful acquisition. Omitting the transformation Flow is an identity transformation: the acquired content passes through unchanged.

The Knowledge Source invokes one `knowledge.projection/v1` Flow with all prepared inputs. The projection decides which durable, publishable Artifacts become the new Snapshot. Inputs remain provenance unless the projection emits them.

An authorized descendant Workspace can use an inherited Knowledge Source, but its acquisitions, projections, Artifacts, Snapshots, active state, retrieval runs, indexes, and sessions stay in that Workspace. Another Workspace using the same definition has a separate operational history.

The built-in `knowledge-projection-builtin` Flow performs identity aggregation. It deliberately preserves heterogeneous media such as JSON, HTML, text, or spreadsheets. If a Snapshot must be homogeneous, select a transformation on a binding or a specialized projection Flow that normalizes the prepared artifacts. There is no built-in transformation Flow.

Every successful projection creates and activates a distinct immutable Snapshot. A failed projection leaves the previous active Snapshot unchanged. Provenance pins the exact Data Source acquisitions, optional transformation Runs, projection Flow and Run, Artifact receipts, storage lineage, and integrity evidence.

## Native datasets and independent Snapshot output

Native acquisition history lists read the authorized persisted acquisition state.
Listing a source's acquisitions, or the Workspace acquisition collection, does
not synchronize its Flow, publish records, seal Storage content or repair missing
Artifact catalog metadata. Publication continues through the existing durable
recovery worker, independently of a Console refresh or its cancellation. The
displayed state changes after that work is persisted; the recovery scan currently
runs every 30 seconds. Exact acquisition detail and explicit content/execution
operations retain their existing synchronization and authorization behavior.

JSON storage accepts a collection of object records under one logical Artifact.
By default the acquired root object is one record, with its root contract. Use
`json.explode` and an exact item Schema to select `/results` into multiple records
at Data Source transformations, on a Knowledge binding, or before publication.
A structured Store writes one independently queryable row per record. Built-in
local Storage writes one physical JSON file per record. The whole Artifact remains a
single array with a derived collection contract. Its detail page shows membership
and the row contract without reading the files, and explicitly reads a selected
record on demand. `artifact.explode` instead creates independent Artifacts.

A native dataset binding uses its saved acquisition parameters and exact Storage
revision. Select an **output Storage** on the Knowledge Source to enable native
projection. Input and output Storages are independent. The output prefix narrows
the selected Storage envelope; Knowledge does not configure the connection or
manual export mapping. A disabled native preparation can still be saved before
an output Storage is selected.

A Projection binding that omits acquisition parameters uses the empty object.
Selection, explicit acquisition references, and refresh check the same effective
parameters. For native datasets the saved acquisition parameters remain authoritative.

Structured Snapshot publication, selection, and retention share the same state
for the caller, execution scope, and Store destination. On-demand producer
refresh requires an exact published mapping. A freshness policy edit preserves
the last publication receipt while the producer, destination partition, and
mapping stay the same.

The initial retained-publication implementation supports builtin local Storages.
It stores sealed content separately from mutable ASC objects and never overwrites
a sealed publication. A provider supporting ordinary object reads and writes is
not automatically compatible. The bounded initial inline Flow profile supports
64 KiB per content object, subject to lower Storage limits.

Each binding also selects **Refresh acquisitions if necessary**:

| Refresh | Maximum age | Projection input selection |
| --- | --- | --- |
| Off | Empty or zero | Latest compatible success, without an age limit. |
| Off | Positive | Latest compatible success within that age; otherwise fail. |
| On | Empty or zero | Acquire for each new projection attempt. |
| On | Positive | Reuse a recent compatible success, otherwise acquire. |

Successful completion determines age; the exact age boundary is accepted.
Explicit acquisition selection must match the saved configuration and freshness
policy. Required failures stop publication; optional failures appear in provenance.
A failed refresh never falls back to an expired success.

Output content retains its exact Storage revision, rule, key, version and digest.
Changing or revoking a Storage cannot redirect an old Snapshot. Stale revisions
are explicitly unavailable; retained bytes are preserved. Keep both control-plane
data and the configured local content root on persistent storage. Existing
Artifact-only Snapshots retain their original receipts and read path.

Editing a definition preserves unchanged dependency pins. To adopt revised Data
Sources or active Flow versions, use **Update dependencies**, review the confirmation, then save. Existing Snapshots retain their original evidence.

Projection requests accept an `idempotencyKey`. Retrying the same configuration
returns or resumes the same attempt. Cancellation stops the caller's wait; accepted
work remains resumable. After a restart, recovery uses recorded dependencies and
authorization, without selecting a newer configuration. Sealing, Snapshot creation,
activation and completion are distinct steps, with no distributed transaction.

## Native Snapshot access for Agents

Publish the source-specific `read`, `search_regex` and `get_status` relay Tools.
The source identity is fixed in each immutable ToolDefinition. The ordinary Tool
pipeline retains assignment, approval, hook, authorization and audit ownership.
Publication creates a `<source>.access` ToolSet in the selected logical Instance,
Tenant or Workspace scope; content and read sessions stay in the corresponding
operational Workspace.

Newly published `read`, `search_regex`, and `query_documents` Tools require
durable dispatch on a compatible Runtime. `describe` and `get_status` execute
immediately. To adopt the policy for an existing exposure, publish a new ToolSet
version and select it for the Agent.

Both reading and regex search may come first. Without `snapshotId` or `cursor`,
they select the active usable Snapshot or prepare one through the existing
projection and acquisition pipeline. Refresh restrictions in the table above
still apply: a binding with refresh disabled cannot silently reacquire. Save
**Automatic projection parameters** on the Source for implicit preparation.
A pending result has `state: preparing`, `preparationId` and
`retryAfterMilliseconds`; retry with that ID and the original request to continue
the same attempt. Failure preserves the previous active Snapshot.

| Tool | Request | Result |
| --- | --- | --- |
| `read` | Optional `snapshotId`, `documentId`, `range`, `maxCharacters`; or `cursor` only with an optional page size | Bounded chunks, exact Snapshot/document identities and `nextCursor` |
| `search_regex` | `pattern`, optional `ignoreCase`, `snapshotId`, `limit`, `contextCharacters`; or `cursor` with optional limit | Matches with `matchRange`, `readRange`, excerpts and `nextCursor` |
| `get_status` | Optional `snapshotId` to compare | Active versus latest published Snapshot, comparison flags, recorded input freshness, processing/failure evidence and document formats/sizes |

Optional Snapshot, document and continuation selectors accept `null` as absent.
For current status, call the relay with `{"request":{}}` or
`{"request":{"snapshotId":null}}`. A supplied Snapshot ID must be non-empty;
`""` is not a current-Snapshot shortcut. Invalid Tool arguments return a governed
HTTP 422 with their schema path. The AWP `errorCode` alias remains readable in
HTTP diagnostics while generic authentication `code` fields stay redacted.

Initialization version 12 reconciles the native nullable selector contracts.
Previously published relay versions keep their accepted schemas and pins.
Republish the Knowledge Tool exposure under a new version, such as `1.0.1`, and
select that ToolSet version for the Agent to use the updated contract.
In the Console, open the Knowledge Source's **Tools** section. The header shows
the current version and links to the ToolSet. **Publish a new Tool version**
opens the publication dialog with the next patch version prefilled. You can edit
that version and choose whether each Tool requires approval. Successful
publication opens **Published Tools** and displays a notification. A failed
publication keeps the current exposure and the version entered in the dialog.
Inherited Sources show their published Tools and related links, with publication
reserved for the owning context.

To read a search hit, pass its result `snapshotId`, match `documentId` and
`readRange` as the `range` of `read`. Offsets count Unicode scalar characters,
start inclusive and end exclusive. This is independent of UTF-8 byte offsets and
UTF-16 string positions. A read or regex cursor pins its original Snapshot, even
if a new Snapshot becomes active. Continue using only the cursor and page size;
combining it with a new selection is rejected. An expired or unavailable historical
selection fails explicitly without switching to another Snapshot.

Cursors are opaque, authenticated, caller/source/scope-bound and valid for one
hour. Every call rechecks authorization. Durable leases protect in-progress
Snapshot selections, with 256 conditional slots per Workspace. Reusing a lease
does not extend expiry. Text reads are limited to 32,768 Unicode characters per
page and 1 MiB per document. Regex scans are limited to 8 MiB, a 512-character
pattern, 100 matches per page, a 100 ms engine timeout and 32,768 excerpt characters.
Regex uses .NET non-backtracking syntax: lookarounds and backreferences are
unsupported; scalar-splitting matches fail explicitly. Binary formats need an
explicit transformation into supported UTF-8 text during preparation.

Source consultation, Snapshot history/details and `get_status` read persisted
metadata only. They do not probe publications, read Artifact bytes, open provider
sessions or resolve Secrets. Content availability is reported separately as
`Unknown` (shown as **Not checked**) or metadata-known `Retired`. An active Snapshot
and a `ready` status do not guarantee current provider health or permission to
read content. `CheckedAt` dates the metadata evaluation, not a content probe.

Actual reads check the selected Artifact's exact version, current access and
integrity; unrelated Artifacts are not pre-read. Structured queries validate the
exact pinned publication before running the query. Failures leave publication
metadata and the active selection intact. See
[ADR-0234](../decisions/0234-knowledge-consultation-reads-only-metadata.md).

`get_status` never triggers acquisition or projection. Its freshness evidence
comes from the active Snapshot's recorded acquisitions; it does not verify remote
origin changes. The active Snapshot can be older than the latest published one
when a user intentionally reselects an older publication.

The Console **Consultation** tab uses the same three operations. The editor's
**Update dependencies** action saves the configuration and adopts changed
Data Source and Flow dependencies after confirmation. Ordinary saving preserves
unchanged pins.

An optional custom `knowledge.retrieval/v1` Flow can serve the Projection's
`/search`, `/query` and `/read` operations. Native endpoints under
`/api/projections/{name}/content/` are `read`, `search-regex` and `status`
(all POST; preparation returns HTTP 202). Native access invokes no retrieval Flow
and creates no synthetic Flow Run. See [ADR-0210](../decisions/0210-knowledge-exposes-native-snapshot-access-tools.md).

## Flow contract catalog

Classified Flows use the single Flow-owned `flow.contract` metadata key:

| Contract | Owner | Purpose |
| --- | --- | --- |
| `datasource.acquisition/v1` | Data Sources | Acquire an origin and return a bounded Artifact manifest. |
| `artifact.transform/v1` | Artifacts | Optionally transform one Knowledge binding before projection. |
| `knowledge.projection/v1` | Knowledge | Select or reshape prepared Artifacts for a new Snapshot. |
| `knowledge.retrieval/v1` | Knowledge | Search, query, or read within one selected Snapshot. |
| `artifact.storage.write/v1` | Artifacts | Persist staged content and return a durable Artifact receipt. |
| `artifact.storage.read/v1` | Artifacts | Materialize durable content as governed local content. |

The contract value is a classification and schema boundary, not a new deployment unit. REST, Console, MCP, and background work delegate to the same family services inside the authoritative Agentstration process.

See [ADR-0164](../decisions/0164-data-sources-own-governed-acquisition.md), [ADR-0166](../decisions/0166-flow-contracts-use-one-flow-owned-metadata-key.md), and [ADR-0167](../decisions/0167-knowledge-sources-project-data-source-artifacts.md).

See [ADR-0207](../decisions/0207-knowledge-publishes-retained-storage-content.md) for publication limits and recovery semantics.

## Artifact identity and Storage materialization

Every successfully produced native acquisition and retained Knowledge output is
registered as an Artifact. Its materialization identifies the exact Storage
revision, content key, available version, length and integrity digest; its producer
identifies the Data Source or Knowledge Source revision, acquisition/projection
and actual Flow Run. Selecting a Storage does not remove Artifact identity.

Open **Artifacts** to follow the producer and Storage links, then use the existing
**Content** tab to create a governed local copy for preview or download. Acquisition
history and Snapshot details also link to these Artifacts. A direct Storage write
does not invent a source local copy or a Storage Flow Run.

Existing native histories are reconciled in bounded background batches under the
original caller's current permissions. This only restores missing Artifact metadata
and acquisition manifests: content, origin executions and immutable Snapshots are
preserved. Revoked or changed dependencies remain explicitly unavailable.

Artifact identity does not add retention guarantees to a provider. Retained
Snapshot output still supports the builtin local implementation; Azure/OpenDAL
requires its own qualified publication adapter. See
[ADR-0208](../decisions/0208-produced-content-remains-an-artifact-materialized-in-storage.md).

Implementation evidence: [native Knowledge access validation](../architecture/implementation/knowledge-native-access-validation-2026-11-10.md).

The Knowledge Source **Projections** tab polls the existing projection history
while a projection runs. It shows an indeterminate activity indicator, elapsed
time and acquisition/preparation/publication phases; once the root Flow exists,
it also links its execution and reports completed root steps. The history and
Snapshots refresh after success or failure, without retrying the start request.
Reloading the page resumes observation of an existing active projection. A
refresh failure leaves processing in progress and offers an explicit refresh.

## Querying structured acquisition content

For a Data Source with a structured Store destination, open **Content** and
choose a successful retained acquisition. Its query panel reads that acquisition's
immutable publication. The acquired JSON preview remains available. Save the
query under a display name and technical name to create an independent draft.

Open **Queries** to edit and publish that draft, inspect its versions and execute
one exact publication or the latest published version. Editing a draft changes no
published version. Published queries live in Agentstration's configuration store,
separately from acquired documents. The Query access panel controls sharing with
descendant scopes; Source and Storage Use remain necessary at execution.

Open **Tools** to find the Data Source's persisted publications after navigation
or refresh. **Edit** opens the existing Tool definition editor to prepare and
publish a new Tool version; the published invocation link remains available.
The generic Query Tool belongs to the shared catalog and is omitted from this
Data Source-specific list. It accepts the scoped Query reference; its invocation
JSON is available on the selected Query. A named relay fixes the Query identity and
optionally its version. Without a version, each initial call uses the most recent
publication, including when its version number is lower. Publishing a compatible
filter/order change requires no Tool or Flow republication. An incompatible
contract fails explicitly instead of falling back; publish a new Tool version to
adopt it. Acquisition selection is independent: latest successful retained
acquisition or one fixed acquisition when publishing the relay.

New Query relays hide the internal acquisition UID/pin from their caller schema. The initial call accepts `{}` and selects the latest retained acquisition automatically; platform authorization supplies the execution identity. In the Tool draft, **Hide** / **Masquer** can additionally omit optional inputs such as `request.acquisitionId` or the whole `request` object. Publish a new Tool version and explicitly adopt it to change an existing model-facing contract.

Continue with the returned Query cursor only. The Query version and acquisition
remain fixed during pagination even after new publications. Current permissions
are checked on each page; retention and bounded cursor expiry still apply. Results
record the resolved Query identity/version, digests and acquisition.

Existing direct acquisition Tools are retained and listed as existing direct
exposures. They still take query JSON at invocation; free-form input uses raw JSON
editing. They are not rewritten into named queries automatically.

For an acquired object containing `results`, the collection schema must describe
the whole stored object. Selecting `/properties/results/items` does not split it.
An OData payload such as `{"$select":"results"}` selects the envelope property;
`{"$filter":"results/any(r:r/status eq 'EN COURS')"}` selects envelopes containing
a matching item without filtering items inside the returned array. Per-item
queries require an explicit transformation before publication.

Use Storage administration for the connection and provider limits. Manage
document collections on the [Store](../reference/structured-documents.md#logical-collections).
For structured ingestion, select a Store, an adopted model and a mapping to
its EntitySet. Queries and Tools read the retained publication. The former
Storage collection endpoints have been removed.

See [ADR-0227](../decisions/0227-data-source-document-tools-select-latest-or-exact-acquisitions.md)
and [ADR-0228](../decisions/0228-data-source-queries-evolve-independently-from-tool-exposures.md).

## Discover and access Knowledge contributions

On a Knowledge Source, **Proposed Tools** and **Published Tools** are two views
of the same Tools section. Both views use the standard pager. Search and filters
apply to the full Tool list before pagination. Use a row’s **Actions** menu to
preview its contracts or open its published Tool when available. The preview
shows the proposed contracts for proposals and the saved Tool for published
rows. Users with execution permission can open the Tool’s execution section.
Authorized users can navigate back to the source from a generated Tool or
ToolSet, and a Tool can link to its ToolSet. **Refresh proposed Tools**
calculates the list from saved
configuration and authorized metadata, without publishing, acquiring, projecting
or reading content. Inspect each Tool's description and input/output contract,
and compare added, modified, removed, unchanged or unavailable operations with
the last publication. An unresolved capability is not a confirmed removal.
Publication checks the reviewed proposal digest; refresh and review again after
a relevant configuration or capability change.

Newly published ToolSets include **describe**, recorded status, and eligible
access Tools for each configured Data Source contribution. Descriptions explain
business coverage to the Agent. An input inherits its
Data Source description unless an input-specific override is supplied. Editorial
changes become visible on the next describe/context preparation without
republishing Tools. Display-name/description edits keep executable generations
and dependency pins unchanged; ETags and audit records still track the update.
Text-readable output supports bounded
read/regex access; compatible structured output additionally supports the fixed
query profile/model when its provider implements governed document subsets.
Discovery is part of the same ToolSet assigned to an Agent. Calling `describe`
with an empty request lists inputs and their business
purpose with compact assigned Tool references. Each input exposes its `name`,
`input` identifier and exact `describeTool`/`describeArguments`. Calling a
newly published contribution Tool with `{}` retrieves its schemas and data
Tools. The contribution's identity is fixed. Older exposures may use the
source-wide describe with an exact exposed input identifier or unambiguous
binding name. The optional `snapshotId` selects exact retained Snapshot
evidence. The system prompt lists source overviews and contribution describes
separately, guides the Agent through discovery
before first data access, and requires consulting every available input before
synthesis while reporting coverage gaps. Discovery alone is not data consultation.
It reuses metadata already obtained for the same version/Snapshot. Invocation
instructions from published contracts remain present if live editorial Source
metadata is unavailable, without granting any extra access. Discovery does
not make unassigned
Tools callable or prove current provider health. Large descriptions fail at an
explicit bound rather than silently reporting incomplete structure as complete.

Tools access the final projected Knowledge content, not the upstream acquisition
operations. Read/search/query and aggregate results are constrained to their
fixed contribution. Two bindings of the same Data Source remain distinct.
Transformations which produce a merged ensemble without unique input membership
are represented as derived output; unavailable separation is diagnosed. Document
inputs may be explicitly transformed into JSON records for a compatible
structured output; there is no automatic binary document extraction or vector
search.

Reuse the returned `snapshotId` for subsequent contribution calls when a question
requires one publication context. Continue with the returned cursor only; the
relay supplies its fixed contribution/profile automatically. An explicit
historical reference never switches to the active Snapshot. Discovery retains
individual acquisition dates, since a composite Snapshot does not imply that its
inputs were acquired simultaneously.

Existing immutable Tools/ToolSets and Agent/Flow pins are not rewritten. Publish
and explicitly adopt a new exposure to use contribution-specific access. Older
native relay contracts which no longer match their platform source fail
explicitly and require republication; historical Snapshot content remains intact.
See [ADR-0237](../decisions/0237-knowledge-toolsets-describe-and-restrict-contributions.md).

## Guided contracts and authoring samples

Source sequence cards expose effective input/output contracts and exact origin.
Expand a summary on the left to inspect its Schema; select a card to inspect its
value on the right. Compact disclosures keep full contract names readable across
multiple lines, with a separate version badge and exact references inside the
detail. Native content and its JSON transport envelope remain distinct. The right
panel has no independent step navigation.
Compatibility is verified, incompatible or undetermined. Matching media types do
not prove structural compatibility.

`json.explode` offers object-collection paths from the preceding declared JSON
Schema and derives the exact item binding, parent/version/hash and Schema path.
Manual configuration remains available for ambiguous or unsupported selections.
Samples never define authoritative contracts. Correct a stale derived choice
explicitly after an upstream contract change.

Operation discovery exposes separate transport and adopted content contracts.
Adopt an exact published Schema version explicitly. XSD validates the matching
`mediaType` envelope's `content` string; the JSON transport contract remains enforced.
New Schema publications do not change adoption or accepted consumer pins.

**Acquire a sample** calls only the configured read-only operation and captures
its response before Data Source transformations. **Recalculate preview** replays
the supported draft sequence against that same sample without another operation
call. Neither publishes a production result, changes last success/freshness nor
activates a Knowledge Snapshot. Unsupported steps stop preview explicitly. Draft
changes mark results stale; changed operation parameters require explicit sampling.

Samples are principal/context-bound ephemeral evidence, limited to 1 MiB and
15 minutes within the existing bounded execution payload budgets. They support
explicit deletion and disappear on restart. Invalid responses remain inspectable
with failed validation but cannot be replayed as valid input. Display excerpts do
not truncate engine execution.

Knowledge bindings explicitly select compatible completed retained acquisitions.
These are already transformed Data Source results, represented by the same Artifact
manifest consumed in production. They are not raw operation samples. Prepare named
bindings before the aggregate input. Missing required inputs block preparation;
optional failures stay explicit. Global transformations run once on the builtin
projection result. Custom points are compatible only when their input directly maps
to a supported governed boundary. When no retained result exists, acquire a raw sample explicitly on the Data Source and
prepare its saved sequence result once by sample ID. This supports direct inputs without
publishing production content. Historical Profile inputs without an exact native
consumption boundary remain unavailable; rendering never starts production acquisition.

See [ADR-0295](../decisions/0295-source-authoring-keeps-contracts-and-raw-samples-separate.md)
for lifecycle, compatibility and integration boundaries.

### Property projection and inactive draft steps

`json.select` extracts one JSON Pointer value. Use `json.project` with `paths` to keep
selected properties on an object or on every object in a collection. Selection is
based on the input contract; nested objects retain their structure, optional absent
properties stay absent, and collection order and record granularity are preserved.
The derived output keeps exact input/configuration evidence instead of claiming an
unchanged published Schema. Explicit `properties` name/path mappings remain available
in advanced configuration. The two modes cannot be combined.

Cards retain their controls and drafts when collapsed. Collapse does not select the
preview or change the definition. A disabled call keeps its parameters but produces
no executable node; the following step receives its unchanged input and contract.
Required source boundaries cannot be disabled. Changes mark the preview stale;
replay still uses the same sample, with no operation call or production publication.
Compatibility appears beside the contracts; missing required configuration is shown
separately and never presented as a ready-to-run success.

Knowledge property choices use declared consumed-content contracts, after Data Source
transformations. An optional `inputSchema` uses the existing SchemaBinding parameter
and validates actual consumed contents. `target: contents` explicitly selects Artifact
content processing; default `target: value` retains literal JSON selection. A global point offers common properties only
when the successful named bindings provide the same declared content identity.
Ambiguous or heterogeneous inputs remain explicit and require manual configuration.

This unreleased increment changes the `json.project` 1.0.0 descriptor. Reseed disposable
Development state before using the new catalogue; retain or back up existing data.
A fresh `Data:Directory` exercises the normal Development Bootstrap without modifying
the prior directory. The change does not automatically reset an instance or rewrite
immutable versions and accepted executions. See [ADR-0296](../decisions/0296-guided-projections-and-disabled-composition-calls.md).

A Data Source can append `artifact.explode` after collection extraction and property
projection to produce one Artifact per item. Its declared collection root appears
as `$`; the saved JSON Pointer is empty. The production pipeline retains the same
bounded record publication and registers each exact member separately. Plain
`json.explode` continues to produce one Artifact containing multiple records.
Both retained Knowledge inputs and their consumed previews preserve this distinction.
The preview never prepares Storage, registers production Artifacts or activates a
Snapshot. See ADR-0282 for publication membership and recovery evidence.

Creating a transformation Flow also works at a point without declared input or
output constraints. The draft inherits available declarations; an absent contract
initializes an unconstrained boundary. Publishing and explicitly adding the Flow
remain separate actions, and source drafts stay in the original tab.
