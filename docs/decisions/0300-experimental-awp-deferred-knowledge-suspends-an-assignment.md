# ADR-0300 — Experimental deferred Knowledge suspends an AWP assignment

## Status

Proposed

## Context

The [MAF experiment](https://github.com/gbaudrit/agentstration/blob/main/samples/maf-deferred-tool-calling/REPORT.md) verified that Microsoft.Extensions.AI exits the tool invocation loop on a declaration-only tool. A later process can restore the MAF session and return the original call result. An AWP worker normally holds its assignment while the server invokes a tool. A production-facing experiment needs to release that assignment while preserving the original Run, effective scope and governed tool invocation.

## Decision

- Keep the feature opt-in. Admit direct agent Runs against execution material `1.3`. Resolve the selected tool against the agent's pinned catalog and a published Knowledge `query_documents` exposure. Admit one call against an explicit retained Snapshot. A tool requiring approval, an ephemeral payload, a mixed or multi-call lot and a second suspension in the same Run fail explicitly.
- Validate the current worker ownership proof before suspension. Persist the protected MAF checkpoint and durable tool request with the suspension of the assignment attempt in the same assignment document and database write. The Run stays nonterminal. The worker's ownership is no longer valid after the write.
- The authoritative server acquires the query with an independent, bounded execution lease. It resolves the original Run and principal again and invokes the existing governed operation gateway. The pinned published relay, authorization, schema and hooks still apply. Result publication and assignment readmission are one optimistic update. Stale and duplicate updates cannot admit the Run twice.
- A compatible worker claims a new attempt on the same assignment and Run, opens a new Turn, and restores the session. It supplies the retained result under the original model call identifier. Protect the checkpoint, arguments and results under distinct Data Protection purposes tied to the exact execution scope and assignment.
- In the database transaction that makes the Run terminal, remove the deferred checkpoint and clear the protected arguments and result from the assignment. Apply the same cleanup when the caller cancels an active Run, even if the worker has yet to acknowledge cancellation. Retain the Run history, AWP events, attempts, Turns and deferred call identifiers.

## Consequences

The experiment reuses SQLite and PostgreSQL assignment document layouts and the existing AWP checkpoint transport. Compatible workers advertise the new execution material version. A read of an immutable Snapshot may be attempted again after an executor lease expires. Durable result publication has one winner. The experiment keeps the existing worker-loss policy for loss before suspension. Workflow orchestration and general deferred side effects require separate decisions.

The existing semantics for external input, Flow checkpoints and human approvals continue to apply to their own execution paths. Related decisions are [ADR-0055](0055-agentstration-owns-tool-execution-boundary.md), [ADR-0168](0168-runtime-execution-is-placed-on-independent-awp-workers.md) and [ADR-0299](0299-knowledge-snapshot-orchestration-records-authority-owned-phases.md).
