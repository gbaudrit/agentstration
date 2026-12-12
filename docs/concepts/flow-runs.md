# FlowRuns

A FlowRun is one durable execution of a Flow definition resolved to an immutable published version or captured draft revision. It records status, ordered events, correlation, outputs, cancellation, and parent-run relationships for continuations.

The Console presents a semantic execution timeline by default. Consecutive output-delta events from the same step are combined into one bounded streaming-output entry; lifecycle, transition, tool, and failure events remain individual timeline entries. The complete ordered event history remains available in the Raw events view for diagnostics without expanding the page for every streamed fragment.

A Flow is reusable configuration; a FlowRun is execution history. A Runtime Run may be created by a FlowRun for an Agent step, but the two records belong to different boundaries.

## Token usage

Every Flow Run starts with token usage in the `Collecting` state. When the Run becomes terminal, Agentstration deterministically consolidates provider-neutral usage from its final persisted Agent steps and stores it atomically with the terminal status. `tokenUsage.direct` covers invocations owned by the Run; `tokenUsage.inclusive` adds the final inclusive consolidation of each direct child Flow Run exactly once. The Workspace-scoped detail API returns this stored outcome without traversing the descendant graph.

An Agent step accumulates usage from every recorded model round, including requests that call a Tool and requests that send the result back to the model. The Console **Tokens** section shows steps in execution order with expandable model and Tool calls, step subtotals and the cumulative token count. The scope selector includes child Flow Runs using their stored totals and links to their detail.

Each total exposes provider-reported input, output, and total tokens with coverage. For older executions, persisted step aggregates are used when model-call detail is unavailable. A partial total includes only the counts reported by the provider. The Overview continues to show the final Direct and Inclusive usage.

### Tool call details

Activity and Causality show the Agent, owning step, status and duration of Tool attempts. The **Retain tool arguments** and **Retain tool responses** switches are available for manual published and draft runs. Child runs inherit these settings. API callers set `persistToolArguments` and `persistToolResponses` on a Flow submission. The host can set `Agentstration:ToolExecution:PersistResponses` for submissions that leave the option unspecified. Captured text is capped by `Agentstration:ToolExecution:MaximumResponseLength`, which defaults to 65,536 characters.

The **Tools** section lists the Run's tool calls by step, with attempts grouped under each call. Open an attempt and select **View raw tool response** to load the retained text. In **Activity** or **Tokens**, a model call can show the Tool results passed to the model client, with their call IDs. For Crawl4AI, `web_crawl` returns the page and corpus references, and a separate `content_read` can return a Base64 chunk of their contents. OllamaSharp serializes the tool result into a `tool` message whose content contains `CallId` and `Result`. The response opens in a scrollable dialog with the full retained text and the host truncation status. Complete JSON responses can be read with indentation when they fit the formatting limit. The dialog offers a raw view, copy, and download for the retained text. The Tool result token estimate is based on serialized UTF-8 size and is excluded from the model usage totals.

### Model prompts

Enable **Retain model prompts** when running an Agent, a published Flow, or a Flow draft. The switch is off by default. Published and draft Flow runs pass the choice down to their child runs. In **Activity** or **Tokens**, open a model call to inspect the effective instructions and ordered text messages supplied to the model client. Tool results have their own retention switch and viewer. The host response capture limit also applies to prompts. Runs with transient payloads or Flow secret inputs skip capture.

API clients set `persistModelPrompt` on a Flow submission or `execution.persistModelPrompt` on a Runtime Run submission. Enabling either option requires `observability-diagnostics/capture-prompt` in the exact logical execution scope. Workers verify the permission again before retaining the prompt. `hasPrompt` in a model-call event indicates whether the capture is available. The capture is retrieved separately through `GET /api/tool-governance/{ownerKind}/{runId}/model-calls/{modelCallId}/prompt`. Console and API callers need `observability-traces/list` and `observability-diagnostics/read-payload` in the exact logical execution scope as well as access to the run. The capture is deleted with the run.

Direct Agent runs also have **Activity** and **Causality**. Activity groups streamed output alongside model and Tool events. Causality shows the run origin, the previous execution for a retry, and the Tool attempts linked to model calls when the runtime recorded those relationships.

## Durable execution scope

A newly submitted Run stores the canonical Management `TenantId`, `WorkspaceId`, and `PrincipalId` resolved by the server. These values are not accepted from the request body or from Pack metadata, and the persisted scope cannot be changed after creation. The queue is only a delivery mechanism; the persisted Run remains authoritative.

Before starting a queued Run, the worker reloads the Principal and Workspace and re-evaluates the current `runs/execute` permission. It then installs the matching request context only for that execution. A permission revoked after submission therefore prevents execution, and Management resource resolution remains isolated to the Run's Workspace. Run list, detail, event, and cancellation APIs apply the same complete scope and do not reveal cross-Workspace records.

Legacy Runs without this scope fail closed when execution is attempted.

## Interactive suspension and recovery

An orchestration may request external text, a choice, or a confirmation. Agentstration persists that request independently from the UI and changes the Run from `Running` to the non-terminal `WaitingForInput` state. The request records its source, options, expiry, response value, response time, and responding Principal.

The REST surface is:

```http
GET  /api/flowRuns/{runId}/inputs
GET  /api/flowRuns/{runId}/inputs/{inputId}
POST /api/flowRuns/{runId}/inputs/{inputId}/response
```

Posting a valid response stores it once through optimistic concurrency, requeues the Run, and returns `202 Accepted`. A second response conflicts. An unanswered request that reaches `ExpiresAt` becomes `Expired`, and its Run becomes `TimedOut` with an explicit reason.

The Run's captured definition and immutable runtime bindings are authoritative during continuation. The runtime adapter rebuilds the same participant revisions and restores its opaque SQLite-backed execution state; it never resolves the newest Flow or Agent revision. Startup recovery repairs answered-but-not-requeued Runs and expired execution leases. Execution remains at-least-once, so external tool providers must use stable operation identifiers when they offer idempotent effects.
