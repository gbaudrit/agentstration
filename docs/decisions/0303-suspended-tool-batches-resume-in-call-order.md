# ADR-0303 — Suspended Tool batches resume in call order

## Status

Accepted

## Context

A model response can request immediate and deferred Tools together, and a resumed turn can suspend again. [ADR-0302](0302-deferred-tools-suspend-direct-runtime-runs.md) defines the assignment boundary for a direct Agent Run. [#1559](https://github.com/gbaudrit/agentstration/issues/1559) extends the same boundary to complete batches.

## Decision

- Treat all pending invocations for the suspended Turn as one ordered batch. Validate the original call IDs, pinned Tool identities and argument shapes. Persist the entire batch with the protected MAF checkpoint before executing any sibling.
- Process the batch in order through the governed Tool pipeline. An immediate invocation in a suspended batch participates in the same durable dispatch. Keep acquired results and admit the next worker only when the full batch has settled.
- Restore the session with the results in original call order. Retire the previous protected continuation at the next suspension. Streamed model output is assembled into a model response before the adapter commits a batch.

## Consequences

The ordinary immediate-only model loop remains native. Deferred batches support multiple suspension boundaries within the same direct Run. Until approval handling is available for deferred batches, a pending approval fails safely before executing the batch.

## Follow-up

[ADR-0307](0307-durable-tool-dispatch-preserves-run-authority.md) records the corrective dispatch, deadline, Tool policy and ownership decisions.
