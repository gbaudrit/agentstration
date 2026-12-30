# ADR-0325 — Sequential Flows use durable Tool approvals

## Status

Accepted

The maintainer approved this scope in the milestone 22 coordination conversation.
See the [decision and local evidence](https://github.com/gbaudrit/agentstration/issues/1595#issuecomment-8088330857).

## Context

[ADR-0306](0306-sequential-workflows-resume-a-whole-assignment.md) supports
resuming a published, opt-in sequential Flow from a participant's durable Tool
batch. It excludes approval from that route. A Knowledge or Store binding can
require a human decision for one of its exposed operations. An independent
published Tool with an explicit Deferred policy needs the same capability.
Runtime can preserve and verify these executions through the existing
[per-call approval contract](0305-durable-tool-batches-gate-protected-calls-on-approval.md).

## Decision

A root sequential Flow opting in through `flow.deferredTools: "true"` may use
execution material 1.5 when at least one pinned participant has a qualified
deferred Tool or an approval-required bound Tool. Use the supported
`Sequential` pattern with `includeFullHistory: false` and exact published
participant revisions.

- For an independent Tool requiring human approval, require an explicit
  Deferred execution policy and the existing validation of the exact Tool
  publication. Verify the Tool identity, generation and enabled state through
  the eligible provider contract.
- For a Knowledge or Store operation requiring approval, retain its admitted
  exposure and original target. The approval requirement on an eligible
  bound Tool can itself qualify the Flow for material 1.5.
- Persist the decision for one call in the suspended participant's batch.
  The Core verifies the actor and current authority before dispatch. A
  refusal produces a bounded error result without an invocation. A compatible
  replacement Worker restores the original participant checkpoint and receives
  the permitted ordered results. The earlier completed participants do not
  repeat.
- Keep independent Immediate Tool approvals outside material 1.5. This
  remains true when the participant also declares another qualifying Tool.
  Other existing shape and authority checks continue to apply.

This decision supersedes the restriction on Tool approvals in ADR-0306
within that scope. The restriction on required context preparation before
inference remains as described in [ADR-0313](0313-store-producers-govern-context-freshness.md).
External inputs and the Run timing decision are separate.

## Consequences

The approval procedure introduces no new transport or checkpoint version.
A local SQLite and AWP trial used one published independent Flow Tool.
Approval created one child Flow and refusal created none. Both paths resumed
the original parent assignment after a Core restart on another Worker.
The test for the maintained route also covers rejection of independent
Immediate Tool approvals. Provider types outside the supported published
Tool policy require their own qualification.
