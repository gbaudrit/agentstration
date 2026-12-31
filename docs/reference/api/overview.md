# HTTP API and OpenAPI

The authoritative ASP.NET Core server exposes its generated contract and Swagger UI in Development or Testing. The endpoints are:

```text
GET /openapi/v1.json
GET /swagger
```

Use `http://localhost:5100/swagger` to browse and invoke the API, or `http://localhost:5100/openapi/v1.json` to consume the OpenAPI 3.1 document. OpenAPI is the source of truth for complete route and schema enumeration. Every operation receives a stable operation identifier and a functional tag, and protected operations declare the supported JWT bearer and application-cookie authentication schemes.

Swagger uses an existing Console application cookie automatically when the browser is signed in. Use Swagger's **Authorize** action to supply either a JWT bearer token in OIDC or Hybrid mode, or an Agentstration personal access token. Agentstration does not issue OAuth tokens and Swagger does not add a token endpoint.

Uploads and streaming formats that cannot be inferred from handler signatures are described explicitly, including Pack ZIP archives, Pack downloads, and server-sent event streams. SignalR hubs and the MCP endpoint are separate transports and do not appear in OpenAPI.

Current API families include:

- Management resources under `/api/agents`, `/api/deployments`, and related short routes;
- Runtime Runs under `/api/runtime/runs`;
- execution comparisons under `/api/execution-comparisons/query`;
- Work Items under `/api/work/workitems`;
- Workplace routes under `/api/workspaces/{workspaceName}`;
- Flow definitions and Runs under `/api/flows` and `/api/flowRuns`;
- model providers/profiles and runtime profiles under `/api/...`.

Problem Details, ETags/conditional writes, pagination, and `202 Accepted` are used where their implemented boundary requires them. API versioning is explained in [Versioning strategy](../versioning.md).

Individual cleanup operations are exposed through `DELETE /api/flowRuns/{runId}`, `DELETE /api/runtime/runs/{runId}`, and the default or namespaced Entry routes. Run deletion is limited to terminal Runs, requires the current ETag through `If-Match`, and atomically removes the history owned by the corresponding Flow or Runtime module. Entry deletion retains its existing draft and dependency safeguards; callers must explicitly opt in when Dashboard references need to be removed or eligible durable Interactions need to be closed.

## Field presentation in model input

A JSON Schema string leaf can request `"x-agentstration.presentation": "reference"`
for an opaque identifier, `"value"` for an inline preference or `"auto"` for
normal detection. The extension also accepts a nullable string. An omitted
hint defaults to automatic detection. A direct Data Source Query can set
`presentation` on each returned string field, alongside `return`, `filter`
and `sort`. Duplicate a generated Query to edit it. A Projection is optional.
Edit inherited Tool contracts at the source that owns the output schema.

For a direct acquisition through a published Query Tool, the Runtime can
replace strings inside `/result/page/documents/*/value`. It keeps document IDs,
revisions, continuation handles and page metadata intact. A model-facing
document reference identifies an exact result from the authorized page.
Delivery checks the Tool publication, Query, source and acquisition again.
If the acquisition has expired, the reference is unavailable. Resolution
never starts another acquisition.

For a specific Agent, set `definition.toolPresentations` on its revision source.
Paths use JSON Pointer escaping and a wildcard at each array index.

```json
[
  { "toolId": "lookup", "path": "/rows/*/customerId", "preference": "value" }
]
```

The binding takes precedence over the field unless the binding is omitted or
set to `auto`. Required replacements and disclosure restrictions still apply.
Field presentation grants no access. A destination that accepts a reference
declares `"x-agentstration.acceptReference": true` on its own string field.
The original constraints apply to resolved values.

## Compare one model call

`persistModelInputBeforeReplacement` defaults to false. Set it on the Agent
execution options or on a draft or published Flow Run request. This additional
option only covers categories already selected by `persistModelPrompt` or
`persistToolResponses`. Tool arguments and prepared context are excluded.

The model call's nullable `retainedReplacementCount` indicates whether a
comparison was recorded. A count of zero can include incomplete evidence.
Use the Run's exact scope and call ID for the on-demand read.

```text
GET /api/tool-governance/{ownerKind}/{runId}/model-calls/{modelCallId}/comparison?scopeRef={scopeRef}
```

Use `runtime` or `flow` as the owner. The server rechecks current Run access
and returns `Cache-Control: no-store`. Each retained part pairs the input
immediately before replacement with the permitted content passed to the model
client. The provider may encode it differently. Check `partial`, `truncated`
and `interrupted` before interpreting unchanged content. Missing parts cannot
be reconstructed. Raw Tool output and the Agent reply remain separate.

## Compare executions

`POST /api/execution-comparisons/query?api-version=agentstration.io/v1` compares two to eight distinct terminal Runs in the order supplied. Use `AgentRun` or `FlowRun` for `kind`, an exact canonical execution scope for `scopeRef`, and a zero-based `baselineIndex`.

```json
{
  "runs": [
    { "kind": "AgentRun", "scopeRef": "/workspaces/5e79709b-794d-4c44-82bd-07fe9e8e8098", "runId": "agent-run-id" },
    { "kind": "FlowRun", "scopeRef": "/workspaces/5e79709b-794d-4c44-82bd-07fe9e8e8098", "runId": "flow-run-id" }
  ],
  "baselineIndex": 1
}
```

The query requires Runs Read and applies the same exact execution scope checks as the underlying Run APIs. Use the authorized Workspace, Tenant or Instance context for the request. Within a Tenant or Instance administrative context its operational Workspace can identify the same stored Run. The response uses the canonical logical scope for each reference. Unknown or inaccessible Runs return `404 execution_not_found`. An active Run returns `409 execution_not_terminal` after the selection has passed access checks. Invalid selections and duplicates return `400`. Bodies over 8 KiB return `413`.

Each row contains the recorded definition identity and timestamps, direct and inclusive consumption, attributable preparation and separately identified historical preparation observations. Token metrics preserve provider input, output and total as independent values with coverage and provenance. Direct Tool counts distinguish logical calls from physical attempts. A Flow scopes each call ID to its logical step. Retries stay with that call, and a relay cannot substitute for a direct Tool attempt. Tool result estimates remain separate from provider token totals. `detailHref` opens the existing permission-aware Run API for additional evidence.

### Reading the evidence

- `componentsMatchTotal` compares the recorded input plus output with the independent provider total. A missing or incomplete field leaves the comparison unknown. Never infer one counter from the other two.
- `directEvidence` groups direct observations by model, Agent revision and Step execution. `directEvidence.modelCalls`, `inclusiveCalls` and `preparationCalls` list distinct physical calls for the respective views. Each call identifies its source Run, participant, available Turn and Step coordinates and success state. Each list follows its own completion times. Equal completions use start time then call ID for display order. Parallel calls can overlap, so use the Run's elapsed duration for wall time.
- `cumulativeProviderTotal` sums reported totals at call completions. It remains null until the first measurement. With missing measurements, `cumulativeCoverage` marks the observed subtotal partial. Historical Turn or Step aggregates may contribute to a summary without an identifiable call on the timeline. The timeline always excludes these aggregates and Tool estimates.
- `dependencies` contains verified parent and child references, the relationship kind and the child's direct metrics. Several edges may reach the same child. Use the inclusive summary for the deduplicated total. Attributed preparation is a subset of inclusive usage. Reused publications and shared work are separate prior observations.
- A data acquisition or publication Flow can report zero direct model calls alongside nonzero Tool attempts and measured child usage. The proof requires a complete metrics projection and a graph of non-model steps. Each reached Tool must be a verified Instance operation for Connected Service acquisition or publication, with matching attempts and a successful result. The finalized Flow Run summary records zero input, output and total tokens for proven absence. An inclusive zero requires the same proof for all attached children. Missing evidence leaves the counters unknown. External provider consumption stays separate.
- `directTools.observedCalls` counts distinct logical Tool call IDs within each Run and logical step. `observedAttempts` counts distinct call and invocation ID pairs in that scope. Retries with new invocation IDs add attempts. Replayed events add neither. A failed, denied or cancelled attempt counts when recorded. A model request or an approval alone does not establish an invocation.
- `directTools.coverage` is `Complete` for a stable, final Run with a complete metrics projection when the execution path requires recording before dispatch, each start has a consistent terminal event and the history agrees with the Agent attempt counters or Flow steps. `Partial` retains usable observations when a check fails, including missing lifecycle events and Flow content access outside the governed recording path. `Unavailable` returns null counts. Only a proven Tool-free path reports zero. Exact Tool deltas require complete coverage on both sides. Response estimates and links to later model calls have independent evidence. Replacing a deferred batch preserves the link to the model that consumed the earlier Tool result. A Flow with multiple suspensions cannot prove complete Tool coverage from its latest batch alone.
- `directTools.tools` groups named Tools by their recorded identity with up to 50 Tools and 50 attempts per Tool. `name` falls back to the grouping identifier. `technicalId` is the recorded Tool identifier. `callId` normalizes the recorded Tool identifier. A runtime fallback identifier may differ from the one returned by the model. `followingModelCallId` identifies the first model call known to have received the result, with `receivedToolCallIds` listing up to 50 recorded result IDs per call. Check `receivedToolCallIdsTruncated` for overflow. Missing matching identifiers or conflicting Step execution coordinates leave the relationship unknown. The whole following call can be shared by multiple Tools. `directShare` and `inclusiveShare` give its Tool group's fraction of the respective observed total when meaningful. Shares can overlap. They do not measure the cost attributable to a Tool.

Each evidence page contains at most 50 items. Compare `observedCount` with the number of items to detect truncation. `journalFullyRead` indicates that the persisted metrics projection covers the committed journal at a stable Run version. Each metric has its own coverage checks. Output volume and the detail limit do not affect summary totals. See [ADR-0362](../../decisions/0362-persist-execution-metrics-with-run-events.md) for consistency and the pre-release storage reset. Inclusive queries share a budget of 64 dependency reads beyond the selected Runs, with the normal per-Run traversal limits also in effect. `dependencyReadLimitReached` and the metric coverage show when the shared budget restricted the result. `overlaps` identifies pairs that share verified Runs or physical model calls. Each row is measured independently.

Deltas are the row value minus its baseline, with the percent relative to the baseline when supported. Partial or unavailable measurements carry a reason in place of exact deltas. A zero baseline yields an absolute delta. Token percentages also require the same recorded model and provider basis. Profiles are compared when recorded. Historical tokenizer identity is unverified for model-backed usage. Treat provider counts as consumption evidence and consult `modelBasis` and `tokenizerBasis` before using them to compare executions.

When either count is partial, the Console displays the difference between the recorded counts, even across different models. A positive reference also allows a percentage in parentheses, calculated as `(value − reference) / reference × 100`. The API’s exact deltas remain unchanged. A partial badge means that coverage is uncertain, even for a successful Run. Direct Tool counts are marked partial whenever an attempt is recorded. Token coverage depends on the available counters, the completeness of the journal and, for inclusive usage, the linked executions.

### Verified execution links

`POST /api/execution-comparisons/links/query` reads one scoped terminal Run. It accepts the same API version, authorization, body limit and error responses as the comparison query. Supply `run` as a comparison reference, a one-based `page` (1–256, default 1) and `pageSize` (1–50, default 20). Optional filters combine before paging.

| Filter | Match |
| --- | --- |
| `identifier` | Case-insensitive substring of the parent or child Run ID, up to 64 characters |
| `parentStep` | Exact step in the immediate parent Flow Run, up to 256 characters |
| `kind` | `ChildFlow`, `ToolFlow` or `KnowledgePreparation` |

Omit unused filters. Each item reports `parent`, `child`, `kind`, the child's `direct` usage, and `parentStep` when the verified attachments agree. The selected Run's children come first, followed by parent ID and kind, child ID and relationship kind in stable order. Shared children can appear under multiple relationships. Use the comparison query for inclusive metrics.

`parentSteps` lists all verified step choices independent of filters or page. Follow `hasMore` with the same filters and the next page. `observedCount` and `observedFilteredCount` describe verified relationships. Only complete results supply exact `total` and `filteredTotal`. When `incomplete` is true even the last page may omit relationships because evidence is missing, unverified, still collecting or outside the traversal limits.

The server rechecks access on each request. Link queries can continue beyond one 64-read window within a single root's budget of eight levels and 256 candidate relationships. Each page is a fresh read, so results can change if the evidence changes. The comparison summary keeps its own shared read budget.

## Exact Flow reads

For `GET /api/flows/{id}`, `GET /api/flows/{id}/versions` and `GET /api/flows/{id}/versions/{version}`, `scopeRef` identifies the requested owner; the request context identifies the consumer. The equivalent `/api/namespaces/{namespace}/flows/...` routes follow the same rules. A canonical owner outside the consumer hierarchy returns `404 flow_not_found`, as does a Flow unavailable through the applicable access policy. Reads never substitute a same-named Flow in the consumer Workspace or return its ETag or content.

This normalization applies only to these resource reads. Flow execution still rejects an out-of-hierarchy definition reference with `400 flow_reference_outside_scope`. Command authorization and other validation or infrastructure errors retain their existing handling.

## Storages

The [Storages API](../storages.md) owns `/api/storage-types` and `/api/storages`,
including scoped lifecycle, immutable type versions, explicit manual export
mappings, ETags, bounded validation and protected consumer resolution.

## ToolDefinitions

The [ToolDefinition and relay API](../tool-relays.md) owns `/api/tooldefinitions`, its `/{name}/versions` publication/listing routes and `/{name}/usages`. Draft writes use the existing ETag and exact scope/namespace conventions. `toolKind` selects Flow, relay or acquisition behavior. Publication creates an independently versioned ordinary Tool; consumers adopt it explicitly through their existing revision/version mechanisms. Execution remains under the governed `/api/tools/{name}/run` and MCP paths.

## Runtime reference policies

Open **Settings → Runtime processors** in the Console. The active administrative
context selects the Instance, Tenant or Workspace. Read access requires
`resources/read`. Saving requires `resources/write`. Only an Instance
administrator may suspend or resume new substitutions.

| Request | Result |
| --- | --- |
| `GET /api/runtime/reference-policies` | Read the local settings, revision and effective processors and rules. Each explicit decision names its owner. |
| `PUT /api/runtime/reference-policies` | Submit the reviewed `scope`, `revision` and complete `local` settings. A stale local or ancestor revision returns HTTP 412. Reload and review before retrying. |
| `POST /api/runtime/reference-policies/simulate` | Supply `scope`, `input`, `origin` and optional `json`. Pass a `ruleId` or custom `draft` for an isolated test. Omit both to simulate the saved policy. Pass `selectedRuleIds` to simulate a subset of the saved policy. |
| `GET /api/runtime/reference-policies/execution-options` | List active processors and rules and identify policy requirements in the selected execution scope. Requires `runs/execute` and `resources/write`. |

Manual Agent, published Flow and draft Flow submissions accept optional
`modelInputOverrides` with `disabledProcessors` and `disabledRules`. The
Agent request carries it under `execution`. The caller must have
`resources/write` and execution access in the exact invocation scope.
Delegated credentials cannot request exclusions. The server rejects unknown,
inactive or imposed IDs. The admitted exclusions apply to the run and its
child executions. The Runtime checks current policy again at each model call,
so a newly imposed setting takes precedence over an existing run exclusion.

The default processor and rules `builtin.url` and `builtin.uuid` are on.
A default can be overridden. An explicit on or off choice locks descendants.
A required origin prevents a blanket disable. Other implicit origins still
permit exceptions. Custom IDs are permanent. Use a display name for renames.
Custom detectors use the .NET non-backtracking regular expression subset
with at most 256 characters and cannot match the empty string.

The authoritative Web host reads the deployment defaults from
`Agentstration:RuntimeProcessors:References` in `appsettings.json`. The `Limits`
subsection sets the following defaults:

| Setting | Default |
| --- | ---: |
| `MaximumInputLength` in UTF-16 code units | 524288 |
| `MaximumMatches` per text value and per simulation | 512 |
| `MaximumEntriesPerRun` | 1024 |
| `MaximumValueBytes` in UTF-8 | 8192 |
| `MaximumStoredValueBytesPerRun` in UTF-8 | 2097152 |
| `MaximumSimulationLeaves` | 2048 |
| `RegexTimeoutMilliseconds` | 100 |
| `MatchTimeoutMilliseconds` per text value | 1000 |
| `SimulationTimeoutMilliseconds` | 2000 |

An Instance administrator can edit these limits under **Processor settings →
Processing limits**. Leaving a field blank uses the deployment default. The API
stores only the supplied `local.limitOverrides` keys at the Instance and applies
changes at the next model call or simulation. Tenant and Workspace inherit the
limits. A lower registry limit restricts new references while existing handles
can still resolve within their retention period.

`MaximumTransientRuns`, `MaximumTransientBytes`, `DurableLifetime` and
`TransientLifetime` are host settings under `References`. The inspection capture
length is controlled separately by `Agentstration:ToolExecution:MaximumResponseLength`.
It defaults to 65,536 UTF-16 code units and accepts values from 64 to 1,048,576.
The comparison shows the threshold recorded at the time of capture when an
observation or saved comparison reaches this budget, measured in UTF-16 code
units. Observations also have a 512-part ceiling. Replacement counts in truncated
comparisons cover the retained evidence.
Use synthetic examples. The operation issues temporary display handles,
creates no Run or registry entry, and omits the HTTP bodies from diagnostics.
The live Instance switch takes effect at the next model call. Turning it off
preserves the catalog, existing references, access checks and masking.
