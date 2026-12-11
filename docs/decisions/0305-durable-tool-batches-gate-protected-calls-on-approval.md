# ADR-0305 — Durable Tool batches gate protected calls on approval

## Status

Accepted

## Context

[#1564](https://github.com/gbaudrit/agentstration/issues/1564) extends the durable Tool batch from [ADR-0303](0303-suspended-tool-batches-resume-in-call-order.md) to protected Tool calls. A human decision must remain scoped and replay-safe across a restart.

## Decision

- Project approval-required invocations in a deferred-enabled Agent Run as inputs. Use the existing scoped Run read and execute permissions and the same boolean response convention as interactive Flow inputs. The input identifier belongs to one logical call in one batch.
- Store the approval deadline, verified actor, answer and server timestamp with the durable work. Use the assignment version to resolve a decision once. Accept a duplicate of the actor's exact answer without starting work again, and reject a conflicting answer.
- Revalidate the Run initiator and the approver immediately before the effect. The approval wait uses the earlier of two minutes and the Run budget. Start the Tool budget when the authority acquires the first authorized attempt. Denial and expiry produce a structured result and retain call ordering.

## Consequences

Deferred-enabled Runs can release capacity while they wait for a decision. Uninterrupted executions continue to use existing MAF approval behavior. Tool input views expose identifiers, decisions and deadlines. The protected Tool arguments remain internal.

## Follow-up

[ADR-0307](0307-durable-tool-dispatch-preserves-run-authority.md) records the corrective dispatch, deadline, Tool policy and ownership decisions.
