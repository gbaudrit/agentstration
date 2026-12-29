# ADR-0362 — Persist execution metrics with Run events

## Status

Proposed in [#2885](https://github.com/gbaudrit/agentstration/issues/2885).
This refines the read path in [ADR-0326](0326-project-direct-execution-metrics-from-durable-evidence.md)
and retains the causal accounting rules in [ADR-0327](0327-attribute-inclusive-execution-usage-through-durable-links.md).

## Context

The comparison query used up to four pages of 1,000 general events per Run. A full
fourth page left completeness unknown even when it was the last page. Streaming
output could push a Tool result or a model call outside the window. Increasing
the window would retain this dependence on unrelated traffic.

## Decision

Runtime and Flow each own an indexed partition named `execution-metrics-v1`
in their existing stores. The Runtime execution state key and the Flow resource
key isolate each execution scope and Run ID. Run kind is implicit in the store.
The partition is private to the Run. Ordinary Runtime state cleanup preserves it.
Deleting the Run removes it. Assignment cleanup matches execution scope,
target kind and Run ID so a Flow and an Agent can safely share an ID.

Create an empty cursor with the Run unless an earlier Flow event already
initialized it. Preserve that cursor and its observations when the Run arrives.
Every writer, including the Runtime worker assignment store, allocates the
next journal sequence from that cursor. Commit the journal entry, updated
cursor and any measurement row in the same transaction. For Agent Tool events
this transaction also updates the versioned Run status and attempt counter.
A retry after a collision therefore increments the counter only once.
Concurrent writers contend on the same unique journal key. A failed transaction
leaves its own changes uncommitted. If a concurrent append wins the sequence
during deferred result publication, the worker reloads the assignment and
cursor and retries within its existing retry limit. A restart needs no replay job.

The cursor also counts measurement rows. These have consecutive ordinals and
retain the original journal sequence. Project only the metadata needed to
reconcile Tool lifecycles, deferred work, model calls, step usage and causal
links. Keep one activity marker per Flow step for repeated output and progress
events. Exclude messages, prompts, Tool arguments, results and error text.

Each assignment write also stores a compact metrics column in the same row.
It records the current dispatch identities, suspension count, Turn and step
references and latest Agent usage counters per Turn. Comparisons select only
that column from the assignment. Reading a summary never requires loading the
AWP response stream, checkpoints or protected results.

Read the cursor and observations in one ordered, scoped statement. Validate
ordinals, row count, scope and sequence against the cursor. A missing cursor,
a gap, an invalid row or a changed Run version prevents exact coverage.
The cursor establishes which committed events were projected. Each metric
still requires its own evidence of completeness.

- Count a logical Tool call within its Run and logical step. Distinguish attempts
  by invocation. Collapse exact replays at their first recorded position so
  they preserve the link to the first model call that received the result.
- Record the model's Tool call identity on the lifecycle events. Preserve the
  dispatch identity on deferred Agent results so earlier batches remain
  verifiable after replacement. Check the current dispatch against its result,
  including the work, execution and model call IDs and the recorded outcome.
  A Flow with multiple suspensions lacks this batch result history and cannot
  prove complete Tool coverage. For a single batch, match each deferred
  invocation to exactly one recorded dispatch and each dispatch to its lifecycle.
  A refusal without a dispatch cannot explain an observed call. A direct Tool
  step requires its own Flow and step identity and numbered attempts. A relay
  or a deferred call to the same Tool cannot substitute for the direct call.
  Match both relay IDs to one parent attempt on the same physical step.
  The built-in Connected Service acquisition and publication operations can
  prove zero platform model calls when their Tool evidence matches the pinned
  Instance operation, including namespace, retries and the successful outcome.
  An unexpected relay invalidates this proof. Provider activity outside the
  platform remains separate. Flow finalization uses the same worker and Tool
  checks as comparison. Preserve a proven zero in the direct summary and
  require the proof for every child before recording an inclusive zero.
  On subsequent comparison reads, a saved zero cannot replace missing evidence.
- When a skipped or unstarted step has recorded activity, keep measured usage
  with partial coverage. Neither the step status nor the journal cursor proves
  that the number of calls was zero. Keep a step aggregate without an execution
  ID as partial evidence only for fields without identified measurements.
  Resolve relay step IDs within their own Flow before checking activity.
  Reconcile the worker's step executions and Turns for that Run with its
  reached steps before reporting zero. Model observations and deferred work
  must agree with the physical step of their Turn. A sibling's activity is independent.
  Count identical completions once. Conflicting completions for one execution
  retain the first reported counters with partial coverage.
- Count a physical model call once by its durable ID. Conflicting observations
  for that ID prevent exact model coverage. Preserve provider counters and
  recorded aggregates independently of Tool estimates.
- Apply detail limits after accounting. Keep the existing authorization checks
  and independent traversal budgets for related Runs.

## Consequences

Each append updates one cursor. Reads scale with measurement evidence and
distinct active steps and Turns, independently of repeated progress events.
Assignment writes build the summary from the assignment already in memory. Replayed
facts may occupy additional rows and contribute once to the result. The
guarantee assumes all event writers participate in the transaction. External
edits to the general journal are outside the protocol.

This pre-release layout has no migration, backfill or fallback journal scan.
Use fresh Runtime and Flow stores for local development. Stop the host and
select fresh storage paths or a new development database before starting new
Runs if the existing stores contain older executions. Previous Runs are
unsupported, including resumption of unfinished work.
