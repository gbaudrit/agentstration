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

Each row contains the recorded definition identity and timestamps, direct and inclusive consumption, attributable preparation and separately identified historical preparation observations. Token metrics preserve provider input, output and total as independent values with coverage and provenance. Direct Tool counts report observed calls and attempts. Tool result estimates remain separate from provider token totals. `detailHref` opens the existing permission-aware Run API for additional evidence.

`directTools.tools` groups named Tools by their recorded identity with up to 50 Tools and 50 attempts per Tool. `name` is the recorded name or, when missing, the grouping identifier. `technicalId` is the Tool identifier from the journal when available. With recorded correlation, each attempt can include the first model call that received its result. These are counts for the whole model call and can be shared by multiple Tools. Response estimates remain separately available when recorded.

`directEvidence` contains up to 50 entries for each grouping and up to 50 model calls in chronological order. Compare `observedCount` with the number of items to detect truncation. `journalFullyRead` describes coverage of the underlying journal. Inclusive queries share a budget of 64 dependency reads beyond the selected Runs, with the normal per-Run traversal limits also in effect. `dependencyReadLimitReached` and the metric coverage show when the shared budget restricted the result. `overlaps` identifies pairs that share verified Runs or physical model calls. Each row is measured independently.

Deltas are the row value minus its baseline, with the percent relative to the baseline when supported. Partial or unavailable measurements carry a reason in place of exact deltas. A zero baseline yields an absolute delta. Token percentages also require the same recorded model and provider basis. Profiles are compared when recorded. Historical tokenizer identity is unverified for model-backed usage. Treat provider counts as consumption evidence and consult `modelBasis` and `tokenizerBasis` before using them to compare executions.

## Exact Flow reads

For `GET /api/flows/{id}`, `GET /api/flows/{id}/versions` and `GET /api/flows/{id}/versions/{version}`, `scopeRef` identifies the requested owner; the request context identifies the consumer. The equivalent `/api/namespaces/{namespace}/flows/...` routes follow the same rules. A canonical owner outside the consumer hierarchy returns `404 flow_not_found`, as does a Flow unavailable through the applicable access policy. Reads never substitute a same-named Flow in the consumer Workspace or return its ETag or content.

This normalization applies only to these resource reads. Flow execution still rejects an out-of-hierarchy definition reference with `400 flow_reference_outside_scope`. Command authorization and other validation or infrastructure errors retain their existing handling.

## Storages

The [Storages API](../storages.md) owns `/api/storage-types` and `/api/storages`,
including scoped lifecycle, immutable type versions, explicit manual export
mappings, ETags, bounded validation and protected consumer resolution.

## ToolDefinitions

The [ToolDefinition and relay API](../tool-relays.md) owns `/api/tooldefinitions`, its `/{name}/versions` publication/listing routes and `/{name}/usages`. Draft writes use the existing ETag and exact scope/namespace conventions. `toolKind` selects Flow, relay or acquisition behavior. Publication creates an independently versioned ordinary Tool; consumers adopt it explicitly through their existing revision/version mechanisms. Execution remains under the governed `/api/tools/{name}/run` and MCP paths.
