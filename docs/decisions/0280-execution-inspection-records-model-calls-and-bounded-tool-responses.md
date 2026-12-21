# ADR-0280 — Execution inspection records model calls and bounded Tool responses

## Status

Accepted

## Context

A Flow step or a direct Agent execution can invoke a model several times as Tools run. A single terminal usage summary cannot explain the running sum. Operators also need to inspect selected Tool responses without loading large payloads into execution history.

## Decision

- Record one metadata-only observation at the governed model boundary for each AWP invocation. Use the authorized Run, step, participant and turn coordinates. Include the provider-reported input, output and total counts independently, whether the call requested or received a Tool result, and whether it completed. Flow and Runtime keep these observations in their respective execution journals.
- Flow consolidation uses distinct model observations for each measured step. Older steps with aggregate usage continue to contribute that aggregate. Child Flow Runs contribute their finalized inclusive usage once. Missing observations or counters remain unknown.
- The existing Tool execution pipeline records a rough result-size estimate using UTF-8 bytes divided by four. This estimate helps inspect a Tool response and is excluded from provider-reported totals. The estimate can be available even when the response was discarded.
- Response retention follows the opt-in approach in ADR-0059, with its own immutable execution choice and host limit. Runs containing transient payloads or sensitive Tool input skip capture. Retained response text belongs to the exact Tool call and physical attempt. Runtime keeps it in its existing scoped execution state and Flow keeps it in its scoped run document store. Deleting a Run removes its captures.
- Read a capture through a separate authorized invocation endpoint. The Tool lifecycle and causality payloads carry availability and size estimates. The Console loads a capture on explicit request, confines its preview to 8,192 characters, and offers the retained text as a download.

## Consequences

The Console shares the Tool call and token details components across direct and Flow executions. Providers that omit counts yield partial or unavailable usage. Previous Runs retain the usage detail present at the time of execution. This amends ADR-0055 and ADR-0059 for explicitly retained Tool responses and preserves ADR-0108's payload-free causality view.
