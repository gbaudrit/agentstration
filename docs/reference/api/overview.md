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
- Work Items under `/api/work/workitems`;
- Workplace routes under `/api/workspaces/{workspaceName}`;
- Flow definitions and Runs under `/api/flows` and `/api/flowRuns`;
- model providers/profiles and runtime profiles under `/api/...`.

Problem Details, ETags/conditional writes, pagination, and `202 Accepted` are used where their implemented boundary requires them. API versioning is explained in [Versioning strategy](../versioning.md).

Individual cleanup operations are exposed through `DELETE /api/flowRuns/{runId}`, `DELETE /api/runtime/runs/{runId}`, and the default or namespaced Entry routes. Run deletion is limited to terminal Runs, requires the current ETag through `If-Match`, and atomically removes the history owned by the corresponding Flow or Runtime module. Entry deletion retains its existing draft and dependency safeguards; callers must explicitly opt in when Dashboard references need to be removed or eligible durable Interactions need to be closed.

## Exact Flow reads

For `GET /api/flows/{id}`, `GET /api/flows/{id}/versions` and `GET /api/flows/{id}/versions/{version}`, `scopeRef` identifies the requested owner; the request context identifies the consumer. The equivalent `/api/namespaces/{namespace}/flows/...` routes follow the same rules. A canonical owner outside the consumer hierarchy returns `404 flow_not_found`, as does a Flow unavailable through the applicable access policy. Reads never substitute a same-named Flow in the consumer Workspace or return its ETag or content.

This normalization applies only to these resource reads. Flow execution still rejects an out-of-hierarchy definition reference with `400 flow_reference_outside_scope`. Command authorization and other validation or infrastructure errors retain their existing handling.

## Storages

The [Storages API](../storages.md) owns `/api/storage-types` and `/api/storages`,
including scoped lifecycle, immutable type versions, explicit manual export
mappings, ETags, bounded validation and protected consumer resolution.

## ToolDefinitions

The [ToolDefinition and relay API](../tool-relays.md) owns `/api/tooldefinitions`, its `/{name}/versions` publication/listing routes and `/{name}/usages`. Draft writes use the existing ETag and exact scope/namespace conventions. `toolKind` selects Flow, relay or acquisition behavior. Publication creates an independently versioned ordinary Tool; consumers adopt it explicitly through their existing revision/version mechanisms. Execution remains under the governed `/api/tools/{name}/run` and MCP paths.
