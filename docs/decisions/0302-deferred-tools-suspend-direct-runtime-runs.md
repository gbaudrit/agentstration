# ADR-0302 — Deferred Tools suspend direct Runtime Runs

## Status

Accepted

## Context

The [experimental implementation](0308-experimental-awp-deferred-knowledge-suspends-an-assignment.md) proved that an AWP worker can relinquish an assignment while the authority invokes a Tool. The published execution policy enables the production path for compatible direct Agent Runs. See [#1558](https://github.com/gbaudrit/agentstration/issues/1558).

## Decision

- Pin the deferred Tool reference when admitting a direct Agent Run and offer material version `1.4` to compatible AWP workers. In this increment a direct Run can select one deferred published ToolDefinition without an approval requirement.
- A suspension records the protected checkpoint and bounded work, invalidates the current lease and records `WaitingForTool` in the same store commit. A receipt bound to the exact authenticated request permits a repeated acknowledgement without reopening ownership. A superseded worker has no mutation authority.
- The authority invokes the Tool through the governed pipeline with an independent, conditional lease. Publishing the result readmits the same Run and Assignment. The next worker restores the compatible checkpoint with the original provider call ID, and opens a new Turn and fenced attempt.
- An expired invocation can leave an uncertain outcome. Treat that outcome as a result and let the existing model turn continue. An active Run may be cancelled during the wait, losing eligibility for new work or a late result. Terminal transitions purge protected arguments, results and the private checkpoint.
- SQLite and PostgreSQL use the same externally observable transitions. Authority restart reuses the same store and Data Protection keys.

## Consequences

The experimental Run parameter and host settings are replaced by the published Tool policy. Version `1.4` identifies this checkpoint contract independently of prior Worker material versions. Existing immediate workers can continue handling compatible material.

## Follow-up

[ADR-0307](0307-durable-tool-dispatch-preserves-run-authority.md) records the corrective dispatch, deadline, Tool policy and ownership decisions.
