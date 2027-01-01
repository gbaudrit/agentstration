# Data Source, Knowledge, and Artifact Flow contracts

Published Flows advertise one primary contract through `definition.metadata.flow.contract`. The metadata key belongs to Flow; the value and schemas belong to the resource family that invokes the Flow.

```yaml
apiVersion: agentstration.io/v1
kind: Flow
metadata:
  name: example-acquisition
definition:
  metadata:
    flow.contract: datasource.acquisition/v1
  # graph, publish, and activation fields omitted
```

The classification does not grant Tool authority. The published Flow still pins its Tools or exact ToolSet routes, and every invocation crosses the governed Tool pipeline.

## Artifact manifest

Acquisition, transformation, and projection Flows return a bounded object with an `artifacts` array. Each element requires the durable Artifact identity and declares how the caller may use it:

```yaml
artifacts:
  - artifactId: "<durable-artifact-id>"
    kind: durable
    disposition: publishable
    name: documentation.html
    mediaType: text/html
    digest: "<sha256>"
```

Knowledge transformation and projection accept only durable, publishable outputs for Snapshot publication. The services resolve each identifier through the Artifact boundary and verify Workspace, storage lineage, length, and integrity; the Flow cannot establish provenance by returning arbitrary metadata.

## Contract roles

### `datasource.acquisition/v1`

The Data Source service supplies trusted source identity and generation, exact profile evidence, source configuration, caller parameters and identity, correlation identity, and acquisition identity. The Flow returns an Artifact manifest. Origin configuration is data, not authority: executable Tools remain fixed by the published Flow and resolved profile.

### `artifact.transform/v1`

An optional Knowledge binding transformation receives the binding name, exact Data Source acquisition evidence, acquired Artifacts, binding configuration, caller, correlation, and transformation identity. It returns a new Artifact manifest. Omitting the transformation passes the acquired references through unchanged.

### `knowledge.projection/v1`

The projection receives the Knowledge Source identity and generation, the complete per-binding evidence, the flattened prepared Artifact set, caller parameters and identity, correlation identity, and projection identity. It runs once for all bindings and returns the only Artifact manifest eligible for the new Snapshot.

### `knowledge.retrieval/v1`

The retrieval Flow receives the selected immutable Snapshot and its Artifact receipts, a trusted operation (`search`, `query`, or `read`), the bounded request, caller execution evidence, correlation identity, and retrieval identity. It returns bounded items, citations, an optional answer, and an optional continuation token. Every returned Artifact or citation must belong to the selected Snapshot.

Retrieval Flows also declare their supported operations through `definition.metadata.knowledge.capabilities`, using a comma-separated subset of `knowledge.search/v1`, `knowledge.query/v1`, and `knowledge.read/v1`.

### Artifact storage contracts

JSON record publications retain one logical Artifact with ordered member identifiers,
lengths and SHA-256 digests. A whole-content read returns the canonical record array.
`GET /api/artifacts/flow-run-artifacts/{id}/records` enumerates persisted metadata;
`GET /api/artifacts/flow-run-artifacts/{id}/records/{memberId}/content?offset=0&length=65536`
explicitly authorizes and verifies only the selected record. No endpoint accepts a
physical path or replacement Storage target. The Artifact receipt carries separate
whole-array and record contracts; document query responses associate each returned
document with its logical Artifact and member ordinal. File Storage does not gain
document-query capabilities. See [ADR-0235](../decisions/0235-json-record-projection.md).

`artifact.storage.write/v1` receives a staged Artifact identity plus the authoritative producer Flow Run and step identities. It returns a normalized durable receipt used to complete a `FlowRunArtifact`. `artifact.storage.read/v1` performs the inverse operation and materializes durable content as a new governed local copy.

### Read acquired durable content from an Agent

Assign `agentstration.durable-artifact.read-content` alongside the acquisition Tool. An acquisition returns an artifact reference; it does not return the acquired document. When `artifact.kind` is `durable`, pass its `artifact.artifactId` to the reader:

```json
{ "artifactId": "e88f6bde90874cd6a15e2a5fc3b412ef" }
```

The reader invokes the standard Storage Read Flow and waits for its materialization for at most 90 seconds. It returns `text`, `mediaType`, `totalBytes`, `offset`, `nextOffset`, `endOfContent`, and `materializationRunId`. Each response discloses at most 64 KiB of UTF-8 content. To continue, send the same `artifactId`, the returned `materializationRunId`, and `offset` equal to `nextOffset`. This reuses the same temporary copy; byte offsets preserve UTF-8 character boundaries. Optional `length` is between 4 and 65536 bytes. Binary content requires the binary download path.

Workspace access, content-read permission, Storage Flow execution permissions, and temporary-copy retention remain enforced. No physical storage reference or lease token is exposed. Content is untrusted data and must not be treated as instructions. Assigning the Tool makes it available to the model; it does not guarantee that a model will choose to call it.

New acquisition Tools include the reading instructions in their description. Existing acquisition Tools retain their saved descriptions; recreate them or update their description to explain this reader. A nested Agent invocation needs another available Worker assignment slot for the materialization Flow, just as for the acquisition Flow; increasing capacity is a workaround rather than protection against saturation.

## Capture a step result as an Artifact

Agent, Tool, Tool-route, child-Flow, repeat, and Flow-output steps may capture a successful result without adding another graph node:

```yaml
- type: tool
  name: fetch
  displayName: Fetch document
  tool: { resourceId: http-get }
  artifactOutput:
    fileName: ${step.name}
    mediaType: application/json
    contentMapping: ${step.output}
    maximumBytes: 1048576
    clean: auto
    storageFlow:
      resourceId: artifact-storage-filesystem-write-builtin
      namespace: default
      scopeRef: /instance
      versionStrategy: exact
      version: 1.0.0
```

`contentMapping` may select the current raw result through `${step.output...}` or an earlier result through `${steps.<name>.output...}`. `${step.name}` and `${step.displayName}` are available for file metadata. When `fileName` is omitted, Agentstration uses the technical step name and infers an extension from `mediaType`; an explicit name such as `toto` remains extensionless.

`contentEncoding` accepts `auto`, `json`, `utf8`, or `base64`. In `auto`, JSON-compatible media types serialize JSON, a string result becomes UTF-8 text, and other binary content must be explicitly base64. MCP-aligned `content` and `structuredContent` normalization is not part of this contract and remains tracked by [#737](https://github.com/gbaudrit/agentstration/issues/737).

`clean` accepts `auto`, `true`, or `false`. `auto` is the default and removes the local staged copy when the containing Flow reaches any terminal state, whether or not a Storage Flow is configured. `true` fixes the same cleanup behavior explicitly; `false` retains the copy until ordinary retention expires it. A requested capture or storage failure fails the Flow instead of silently discarding the Artifact.

See [ADR-0151](../decisions/0151-artifacts-use-toolset-backed-staging-and-storage-flows.md), [ADR-0165](../decisions/0165-flow-steps-optionally-capture-results-as-artifacts.md), [ADR-0166](../decisions/0166-flow-contracts-use-one-flow-owned-metadata-key.md), and [ADR-0167](../decisions/0167-knowledge-sources-project-data-source-artifacts.md).

## Retained Storage publication

Knowledge `output` selects an exact `StorageRevisionReference` and a narrowing
`StorageContentPolicy` rule. Native inputs require an output. The existing
`artifacts` manifest array also accepts `kind: inline`, `disposition: publishable`,
`artifactId`, `mediaType`, optional `digest` and bounded `contentBase64`. `inline`
is content for projection, not a durable Artifact receipt. Transformations and
projection retain the existing `artifact.transform/v1` and
`knowledge.projection/v1` Flow orchestration. The builtin projection aggregates
prepared entries; a specialized Flow can emit normalized or filtered content.

A published entry's optional `content` contains the retained Storage publication
reference. Historical entries without it continue to resolve durable Artifacts.
Retrieval remains `knowledge.retrieval/v1` and returns the existing item/citation
shape. The builtin routes validate the complete persisted Snapshot before reading
its exact content. Neither a caller nor a model can substitute another Storage,
version or content reference.

`StartKnowledgeProjectionRequest.idempotencyKey` is bounded to 200 characters.
Conflicting reuse is refused. Pending attempts retain exact input evidence and
resume through the ordinary Flow service. See
[ADR-0207](../decisions/0207-knowledge-publishes-retained-storage-content.md).

### Protect strings in an owned JSON publication

Direct acquisition Queries remain available without a Projection. For retained
JSON records, an optional `protectedFragments` property on the Projection
definition identifies top-level string fields and an installed reference rule.
For example, the following configuration protects the `message` field.

```json
{
  "protectedFragments": {
    "dictionary": { "name": "customer-fragments" },
    "ruleId": "private.names",
    "fields": ["message"]
  }
}
```

Provide the dictionary as a private JSON Secret available to the Projection.
Set `sourceUid` to the exact Projection UID and `fragments` to an object mapping
stable names such as `NAME_1` and `MAIL_1` to distinct strings. Set `recipients`
to the allowed principal UIDs and `toolUids` to the allowed destination Tool
UIDs. Both lists default to empty. Keep the dictionary out of manifests and
diagnostic samples. The deterministic replacement uses ordinal matching and
prefers the longest phrase at each position. The protected fields must remain
valid under their declared record contract.

The Snapshot pins an encrypted mapping receipt. Native reads and regex
excerpts expose relative markers such as `[[d:/NAME_1]]`. Only complete markers
inside an authorized excerpt can be qualified for a model call. The Runtime
checks the exact Snapshot, document and current permission again on delivery.
Removing a recipient or retiring the Snapshot prevents further disclosure.
This publication path requires a Projection-owned Storage output. It rejects
borrowed publications and structured Store ingestion.

### Freshness, direct inputs, and history

The optional native dataset `lifecycle` controls acquisition TTL from successful
completion. No input Storage requires explicit `allowDirect`; TTL and input history
require Storage. Direct input data is an ephemeral projection handoff, never a
reusable acquisition or intermediate Artifact. It expires and cannot resume after
process loss. Composed child Flows are supported; Flow-backed Tool Definitions
inside direct work are refused because their WorkItems would retain the payload.

Knowledge independently configures Snapshot `timeToLive`, `keepHistory`,
`historyRetention` and `allowExpiredOnRefreshFailure`. A binding may set
`allowStaleOnRefreshFailure` with `maximumFallbackAge` at least its Data Source TTL.
Refresh is attempted first, and provenance records its failure before any fallback.
A failed replacement preserves the previous active Snapshot. An exact native read
cursor remains attached to its Snapshot to the original lease expiry, even if a
new Snapshot is published meanwhile.

Cleanup preserves metadata and producer/Storage provenance after retiring bytes.
Active input/read leases and Workspace executions postpone cleanup. Built-in local
Storage supports exact retirement; supported remote ASC stores use a conditional
empty replacement, while unsupported/revoked providers remain pending. Provider
backups and object version history have their own retention settings. Existing
resources without lifecycle keep legacy binding freshness rules.


## Artifact data-contract evidence

A manifest entry may include `dataContract` for the content it references. This is
separate from the Flow's manifest schema. Dataset acquisitions retain their exact
validated output schema. Artifact processing and Snapshot publication preserve
concrete evidence after validating content. See
[effective data contracts](artifact-transformations.md#effective-data-contracts).

## Projection readiness

`GET /api/projections/{name}/readiness` keeps the diagnostic text in `issues`
and in each input's `dataSources[].issue`. When available, `issueCodes` pairs
stable reason codes with the top-level messages by index. A null entry means
that a message has no code. Each input can also include an `issueCode`.
Clients can localize recognized codes and fall back to the original text for
unknown codes or older responses. These fields contain codes only and use the
same access checks as the existing readiness response.

## Asynchronous projection launch

`POST /api/projections/{name}/runs` returns `202 Accepted`, the durable
projection resource, `Location` and `ETag` after authorization, source/dependency
admission and persistence. It does not wait for acquisition, Agent execution or
Snapshot publication. Supply an `idempotencyKey` and reuse it after a lost response;
a changed request with the same identity is rejected. Poll the returned resource or
Projection history for the authoritative terminal state. The definition uses
kind `Projection` and is managed at `/api/projections` and in the Console at
`/data-projections`.

Projection Flow Runs retain their execution status and progress when the reader
loses access to an input. Run and step payloads are then withheld from detail,
collection and live views. See [ADR-0321](../decisions/0321-projections-own-publication-and-govern-run-payloads.md).

Each Workspace admits at most 32 pending/running projections; admission returns 429
when that bound is reached. A bounded wake-up accelerates the existing recoverable pending-resource scan. A lost
wake-up or server restart does not lose admission. The worker restores the original
caller and exact scope and refuses changed accepted Source generation. Projection
execution uses the same application use case as recovery. Console monitoring replaces
an earlier communication failure with the persisted model/contract execution error;
a launch timeout does not imply that its Flow failed or should be submitted twice.

## Production acquisition progress

The acquisition response optionally includes `progress`: `stepName`, invariant
`state`, `attempt`, available `startedAt`, `updatedAt`, `completedAt` and safe
`errorCode`. New standard retained executions expose real preparation, sealing and
Artifact registration nodes in their global `flowRunId`. `Pending` means waiting
for pickup; `Active` means work is running; `WaitingForProvider` means a retryable
provider wait. Completion still uses the existing acquisition state and manifest.
Batch publication has no invented record percentage.

History and detail/status are metadata-only for native acquisitions. They cannot
start a source operation, transform content, publish or repair Artifact metadata.
Explicit content access retains current permission and exact historical target
validation. Direct results and previously accepted/custom executions preserve their
original publication mode. New standard roots require a Worker supporting AWP
execution material 1.2; deploy the updated Worker alongside the server.

An explicit retry after a failed standard publication retains the same acquisition
and root identities and successful source/transformation checkpoints. Preparation,
sealed membership and Artifact identity remain fixed; changing references requires
a separately admitted acquisition. Cancellation and timeout do not resume implicitly.
