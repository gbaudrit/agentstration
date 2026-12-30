# ADR-0363 — Graph Flows resume at the suspended step

## Status

Accepted by the maintainer in [#2730](https://github.com/gbaudrit/agentstration/issues/2730)
for [#2904](https://github.com/gbaudrit/agentstration/issues/2904).
This extends the scope of [ADR-0307](0307-durable-tool-dispatch-preserves-run-authority.md).
The baseline is `07465c2d`. Implementation and qualification are pending.

## Context

A manual Graph Flow invokes an Agent, then sends a notification
on success. Each step has its own error transition. The Agent can query a
Knowledge source that needs a fresh publication. The Run currently fails at
admission with `deferred_flow_execution_unsupported` even if the Agent would
answer without invoking that Tool. An explicit Graph Tool step separately
rejects Deferred execution with `deferred_flow_step_unsupported`.

The Graph worker can follow previously selected transitions through completed
steps. That history cannot restore a model turn in progress.
[ADR-0306](0306-sequential-workflows-resume-a-whole-assignment.md) gives
sequential orchestrations a protected continuation with the preceding output.
A graph also needs the selected path and the outputs used by subsequent
mappings. A standalone Tool step has no model session to restore.

## Decision

### Admission

Base all decisions on published capabilities, policies and scoped resource
identities. The example in #2904 belongs only to acceptance fixtures and
documentation. No product code, default, diagnostic or protocol field may
depend on a sample name, query alias, provider or notification destination.

Reapply resources for the new deployment. No migration of old Runs or
compatibility path for earlier definitions is required. For each new root
Graph Run, determine the execution requirements from its published snapshot
and the effective offers, including bound Knowledge operations. Automatically
select resumable execution when an Agent or explicit Tool step requires it.
No per-Flow flag is needed. A Tool being available does not invoke it.

Admit declared branches and conditions with known Agent and Tool targets.
Resolve and pin the exact scoped publications before effects. Validate
worker capability and checkpoint support. A worker cannot silently switch
a Deferred Tool to synchronous execution. Refuse an unsupported combination
before effects with a diagnostic identifying the affected step and reason
without exposing credentials or arguments. Preserve existing behavior for
immediate-only graphs, direct Agent Runs and sequential workflows.

### Suspension and resumption

Flow owns the published graph, Run and step history. Runtime owns the
Assignment, authority to dispatch and protected continuation. Keep concrete
MAF session handling in the adapter. Use a distinct Graph checkpoint contract
and worker capability. Validate the Run scope and ID, graph version and hash,
logical step, execution attempt, selected path and exact resource identities.
Preserve the outputs required by later mappings and the failure carried by
an error transition. Protect and bound the continuation. Reject missing or
inconsistent evidence rather than repeating an earlier step.

- **Agent step.** Save the participant, session, current turn and original
  provider call IDs. Use the ordered batch rules in
  [ADR-0303](0303-suspended-tool-batches-resume-in-call-order.md).
  Resume the same logical step with the captured results in call order.
  A later Tool batch can suspend the same step again.
- **Explicit Tool step.** Bind the invocation to the Run, logical step and
  resolved Tool. Preserve mapped arguments, effect attempt and result
  identity. No synthetic Agent, model turn or provider call is needed.
  Apply the result to the step once. Persist the selected transition so a
  restart does not reevaluate a condition or repeat the notification.

Persist suspension before releasing the assignment slot. A compatible worker
can resume after restart. Check the execution scope, current permissions,
lease and budgets again before new effects. A stale worker or duplicate
delivery cannot advance the graph. Preserve the independent preparation
phase of [ADR-0313](0313-store-producers-govern-context-freshness.md).
A Tool-owned acquisition Flow retains its parent attempt and deadline.

### Outcomes

Return a known Knowledge query error to the Agent. A valid partial answer
can continue to notification. If the Agent step fails, follow its error
transition without invoking the notification. A confirmed notification
failure follows the Tool step's error transition without repeating the Agent.

Before invoking a notification, durably record its logical identity and
dispatch attempt, including for an Immediate notification following a
resumed Agent. If a durable result is available, consume it once. If delivery
may have occurred and the result cannot be established, end the Run with
an explicit unknown-outcome diagnostic. Follow neither success nor error
transitions. Retain safe Run, step, invocation and attempt references for
verification. Never resend automatically or claim the message was delivered.
This applies even when the worker fails just before recording an acknowledgement.

Apply ADR-0307 clocks from persisted Run creation. Pause the Run budget
only for blocking Tool approval. Tool time starts at first authorized dispatch.
On approval expiry, return the structured result without invocation. Respect
the distinction between a Tool result and the outcome of an Agent step.
Cancellation or Run expiry prevents any subsequent effect or transition.
Late results cannot restart a terminal Run.

### Operator diagnostics

Expose the stable error code, affected node and safe correlation identifiers
to authorized viewers of the Run. At admission the node can be known even
when no step execution exists. Do not invent an execution ID. In the Console
Run details, show the cause and recommended action in English and French.
For incompatible graphs identify the unsupported configuration. For uncertain
delivery, advise checking the destination using the recorded references
before any manual resend. Keep the technical details accessible without
disclosing arguments, credentials, protected outputs or internal Workspaces.

## Consequences

The first delivery targets root Graph Flows with a single active path.
Separate planning is needed for dynamic Tool Route and standalone routing,
parallel execution, full-history sequential handoffs, nested steps that
suspend, independent human input checkpoints, secret inputs and transient
Runs. A Tool launching a governed acquisition Flow is distinct from a nested
Graph Flow step that itself suspends.

### Verification plan

Use deterministic Knowledge and notification fixtures with a single worker
slot and persisted state. Repeat with unrelated Agent, Tool, data source and
step identifiers and verify identical behavior. Verify the following cases at the real boundaries
that own admission, dispatch and recovery.

| Case | Expected observation |
| --- | --- |
| Agent never selects the available Deferred Tool | No Tool dispatch for that query and a normal successful path |
| Query triggers acquisition, then the worker restarts | The acquisition can use the freed slot. The same Run resumes, consumes one result and sends one notification |
| Query fails and the Agent provides a valid partial answer | The notification receives that answer |
| Agent step fails | Agent error transition and zero notification attempts |
| Notification fails definitively | Tool error transition and one notification attempt |
| Notification confirmation is lost after dispatch | Terminal unknown outcome with safe references, no retry and no fallback action |
| Explicit Deferred Tool step | Persist mapped input and return the result once through the correct transition |
| Cancellation, deadline, duplicate result or stale lease | No unauthorized effect or duplicate transition |
| Changed publication, wrong Workspace or unsupported graph shape | No substitution or cross-scope access. Reject unsafe execution |
| Run details in English and French | Node, cause, safe next action and technical references are accessible on desktop and mobile |
