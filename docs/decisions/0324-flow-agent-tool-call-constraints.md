# ADR-0324 — Tool call constraints on Flow Agent steps

## Status

Proposed, [#1651](https://github.com/gbaudrit/agentstration/issues/1651).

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
