# ADR-0328 — Tool call constraints on Flow Agent steps

## Status

Accepted

The maintainer [approved this decision under #2118](https://github.com/gbaudrit/agentstration/issues/2118#issuecomment-8078051715)
on the [`2b4a32c3` candidate](https://github.com/gbaudrit/agentstration/commit/2b4a32c34fa77dc39775ea32a41873d2e9601653).
Implementation is tracked in [#1651](https://github.com/gbaudrit/agentstration/issues/1651).

## Decision

A Flow Agent step can declare a `toolCalls` rule against one Tool exposure
of its published Agent revision. The rule has a stable ID, count operator,
counting mode, optional correction and a retry budget. Publication pins the
authorized exposure identity. Agent-level authorization and Tool governance
apply before any constraint is evaluated. The Agent-owned Tool policy in
[#1513](https://github.com/gbaudrit/agentstration/issues/1513) can consume the
same governed dispatch and outcome evidence.

Worker material 1.7 adds constraint review and also supports collection
sources. Core records logical Tool calls by Flow run and step occurrence. A
new call reserves a slot atomically after Tool validation and before dispatch.
Successful-count rules reserve pending slots and release slots on failure.
A replay returns the stored Tool result for the same exposure and arguments.
Core records each provider response before delivering it to the Worker.
On reassignment it replays that response at the same position in the correction
round, preserving the original Tool call identities. The authority verifies
the recorded outcomes before accepting step completion, including when the
model returns no text.

Core spends one retry from the violated rule and records the correction
with its invocation session. A replacement Worker restores that session
and the remaining retries. Results and corrections use the exact execution
scope. A separate process item uses a separate Flow run and its own counters.

## Consequences

The initial implementation supports synchronous Tool exposures and durable
Agent invocations. In-flight calls with an unresolved provider outcome hold
their reservation until Core has a recorded outcome. This protects the
maximum when the provider acknowledgement is lost.

## Output contract correction

An Agent step can also declare one `outputContract` constraint. It reviews the
candidate against the effective output contract of the pinned Agent and Flow.
The authority records the diagnostic and spends the rule’s retry budget only
when validation fails. The correction carries the existing session and the
public validation diagnostic. It may add author-provided guidance. A correction
round uses the previous Tool outcomes and cannot dispatch a new Tool call.
When the budget is exhausted the step fails with the underlying contract error.

Each `ForEach` process item has its own child run and therefore its own Agent
step occurrence, correction state and budget. Worker material 1.8 advertises
support for the new rule. Graphs with only Tool call constraints keep material
1.7. Neither a correction nor Worker reassignment starts a new process unit.
