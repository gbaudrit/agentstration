# ADR-0326 — ForEach admits collection pages before processing

## Status

Accepted

The maintainer [approved this decision under #2118](https://github.com/gbaudrit/agentstration/issues/2118#issuecomment-8078051715)
on the [`2b4a32c3` candidate](https://github.com/gbaudrit/agentstration/commit/2b4a32c34fa77dc39775ea32a41873d2e9601653).
Implementation is tracked in [#1648](https://github.com/gbaudrit/agentstration/issues/1648).

## Decision

A ForEach may bind `source` to a named output of a declared resource. A provider
adapter resolves the resource and authorizes reads. The binding selects a single
read or paged traversal, supplies argument mappings, and identifies the array by
its property path. An empty path means the response itself is an array.
`ItemsMapping` and partitioning continue to serve materialized input.

The authority admits the adapter's exact collection identity and freezes the
mapped arguments in the existing scoped Runtime state store. It records each
bounded page under the owning run and step attempt before returning any items to
the Worker. Only the authority can use the adapter's position and lease. The
adapter checks live permissions before a fresh or recorded page is delivered.
Paged sources must support durable positions. Reads have an individual time limit
and the overall traversal has a bounded lease.

Each admitted item has an ordinal across the entire traversal. The Worker uses
ordinary process units and their deterministic child Run identities. It processes
pages in order, admits items in bounded parallelism within a page, and assembles
results in ordinal order. After the final page, admission closes once. A repeated
page request reuses its receipt, and a repeated child request reuses its recorded
result. A changed argument, invalid position, exceeded limit or expired lease
produces a stable execution error.

Execution material `1.6` reserves this path for compatible Workers. An interrupted
root Run can be resumed by its original principal. Reassignment restores completed
graph steps and replays private page receipts through the same governed path.

## Consequences

The existing process region identity, Flow definition immutability and assignment
fencing continue to apply. Runtime page state uses the existing SQLite and
PostgreSQL state documents.
