# ADR-0364 — Required Tool calls use governed execution evidence

## Status

Proposed

## Context

An Agent can return a final answer even if it skipped a Tool the task depends on.
Feature [#1513](https://github.com/gbaudrit/agentstration/issues/1513) lets Agent
authors require an authorized Tool and lets Flow authors set a requirement for
one Agent step when the Agent has left the policy unspecified.

## Decision

An Agent owns the per-Tool policy. A missing entry delegates the choice to the
Flow. Explicit optional and required entries take precedence. Agent revisions
pin policies by canonical Tool identity from the effective authorized catalog.
A Flow version can require additional calls on an exact Agent step only for
Tools that the revision authorizes and leaves unspecified.

The AWP authority adds the effective requirements to the Agent's model
instructions. It also checks the existing governed Tool lifecycle journal
before accepting an Agent Run's completed turn or a Flow's completed Agent
step. A direct run uses its authorized turn attempts. A Flow uses the run,
logical step and Agent revision so a durable resume can still observe effects
from the same step. Each required Tool must have a successful invocation.

Before publishing a successful child Run or completing the root assignment,
the authority checks the completed path against the pinned Flow. It follows
the graph from the entry step to a successful output. It re-evaluates
transformations, routing, conditions and transition priority. A failed
condition cannot select a boolean branch. A Flow call on the selected path
must match the registered child for that parent, step and attempt. The
authority evaluates the published input mapping before admission and compares
the adapted input, terminal outcome and output at completion. A graph child's
named exit and returned value must match the executed output mapping.
A Repeat step must establish its ordered child executions, each mapped input
and the first successful stop condition within the published limit.

For Tool and ToolRoute steps the authority stores an immutable receipt with
digests of the arguments and result, scoped to the run and step execution.
A rejected child admission can follow a failure transition without a child
only with a matching rejection receipt. Deterministic mapping failures are
re-evaluated. These checks also apply when only the child has a required Tool.
Dynamic orchestrations with Tool requirements
must record at least one participating Agent.

An input request can release the assignment while the Flow waits for a
response. The authority checks the persisted waiting state and the matching
assignment checkpoint before allowing that release. A later successful
completion still requires the normal evidence. Failed, cancelled and timed-out
children retain their failure outcomes without a successful-call check.
The final assignment write checks the same execution coordinates and event
count to detect concurrent updates.

When the model proposes a final answer and evidence is missing, the authority
reserves a correction from the affected Tool's model-correction policy for
that execution or logical step. It returns the Tool identity, the missing or
failed diagnostic code, and any stable cause code. The Worker continues the
conversation after the configured delay. The authority persists reservations
and their eligibility times across deferred suspension and replays the same
reservation for a repeated review request. Each entry in the logical step's
correction journal records the turn attempt, review identity, Tool, policy and
response in a single insert. Concurrent reviewers contend for the same next
entry even when the missing Tool changes. Once the budget is exhausted,
missing and failed calls produce distinct terminal execution errors.

The Tool's technical retry policy has a separate count and delay progression
per logical invocation. It applies to transient invocation failures for which
the authority can establish replay safety. Immediate attempts share one
constraint admission. Each physical attempt runs the governance hooks and
records its own lifecycle, including a refusal before invocation.
A deferred technical retry schedules
another physical attempt behind the same durable work item and deadline. A Tool
can set either policy explicitly in its published execution settings or inherit
the corresponding Runtime defaults.

## Consequences

The policy uses the same approval, authorization and Tool pipeline as ordinary
Agent Tool calls. Existing Agent and Flow definitions without a policy have no
additional Tool-call requirement. A rejected completion prevents the Worker
from advancing along the Flow. Branches whose Agent step was never reached
impose no requirement.
