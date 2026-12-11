# ADR-0304 — Deferred Tool replay requires an explicit guarantee

## Status

Accepted

## Context

After lease expiry, the authority can no longer establish whether an executor performed a Tool call. [#1560](https://github.com/gbaudrit/agentstration/issues/1560) covers this ambiguity, cancellation and bounded recovery for the ordered batches from [ADR-0303](0303-suspended-tool-batches-resume-in-call-order.md).

## Decision

- Record a stable work identity, an attempt number, an attempt lease and the deadline derived from the exact published Tool. Fence results with the current attempt identity and lease.
- Recover an expired attempt only when the governed execution pipeline can establish replay safety for the pinned Tool and arguments. Allow at most one recovery attempt, within the original deadline. The initial qualifying path is a built-in Knowledge Snapshot read pinned to a specific Snapshot. Other Tools return a structured unknown outcome if an attempt may already have taken effect.
- Cancel pending and active work when the Run is cancelled. Wake dispatch when work becomes available and poll periodically for work that matures after a deadline or host restart.

## Consequences

Recovery works with SQLite and PostgreSQL. Tool providers receive at most one attempt for ambiguous operations unless the authority can establish replay safety. A recovery lease carries a new attempt identity and retains the logical work identity.

## Follow-up

[ADR-0307](0307-durable-tool-dispatch-preserves-run-authority.md) records the corrective dispatch, deadline, Tool policy and ownership decisions.
