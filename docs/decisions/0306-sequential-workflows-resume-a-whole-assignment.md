# ADR-0306 — Sequential workflows resume a whole assignment

## Status

Accepted

## Context

[#1565](https://github.com/gbaudrit/agentstration/issues/1565) extends durable Tool execution to a multi-Agent Flow. The scope and lifetime of a Flow assignment remain those defined in [ADR-0168](0168-runtime-execution-is-placed-on-independent-awp-workers.md).

## Decision

- A published root orchestration opts in with `flow.deferredTools: "true"`. Material `1.5` accepts `Sequential` with `includeFullHistory: false`, exact published participant references and at least one deferred Tool. Parallel shapes, full-history handoffs, secret inputs and coexisting external input or approval fail material admission with an explicit diagnostic on this route.
- Store the suspended participant's MAF session, immediate predecessor output, exact participant revision sequence and current position in the protected assignment checkpoint. The authority pins each batch to the exact participant and StepExecution, runs the same governed Tool pipeline and releases the whole assignment. A compatible worker validates and resumes that checkpoint, starting at the suspended participant.
- Keep the existing Flow Run and its published definition and steps. Flow cancellation revokes the assignment and discards protected continuation payloads. Treat the configured Flow orchestration deadline as one budget measured from the first assigned attempt.

## Consequences

Only the supported sequential route receives material `1.5`. Existing interactive Flow orchestration keeps its independent external-input checkpoints. During a deferred Tool wait, the persisted assignment records `WaitingForTool` and retains capacity for other compatible Runs.

## Follow-up

[ADR-0307](0307-durable-tool-dispatch-preserves-run-authority.md) records the corrective dispatch, deadline, Tool policy and ownership decisions.
