# ADR-0292: DataSpace writes seal an exact head

## Status

Proposed

## Context

[#1468](https://github.com/gbaudrit/agentstration/issues/1468) adds governed writes alongside immutable ingestion. Earlier publications and active continuations must retain their original model and record evidence.

## Decision

Scope a mutable head to the Storage binding, DataSpace UID and entity set UID. A successful write seals the next head in the same database transaction that records the previous head and its replacement. Readers can retain the returned publication digest. The adopted entity key determines a record's logical identity, and update and delete require the exact current record revision.

| Operation | Effect |
| --- | --- |
| Append | Insert the batch and reject existing keys. |
| Replace | Set the head to the supplied batch. An empty batch seals an empty head. |
| Upsert | Insert or replace complete records by their adopted key. |
| Create | Insert one keyed record and reject an existing key. |
| Update | Replace one keyed record with the supplied expected revision. |
| Delete | Remove one keyed record with the supplied expected revision. |

The caller supplies the expected head digest. An explicit null selects an empty head scope before its first write. An identical retry reuses its request identity and returns the stored receipt. A conflicting retry or stale precondition fails. Each mode requires a matching provider capability and an explicit `writeModes` entry in the Storage envelope. Agentstration also checks owning scope, DataSpace Use and execution/write permissions.

## Consequences

PostgreSQL keeps the previous sealed rows and serializes writes to one head. The reference provider bounds a head to 100 records. Retention can retire earlier sealed heads. It cannot remove the current head through the immutable publication retire operation. A head on an older model refuses writes requiring a different adoption until an explicit transition is supported. Required related sets use the separate atomic publication contract. Direct Tool ingestion initially uses immutable publication.
