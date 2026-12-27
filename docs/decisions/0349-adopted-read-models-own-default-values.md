# ADR-0349 — Adopted read models determine default values

## Status

Accepted

## Context

[ADR-0288](0288-compatible-model-reads-pin-historical-defaults.md) defines
how a newer model interprets missing properties in immutable publications.
[#1463](https://github.com/gbaudrit/agentstration/issues/1463) also needs a
decision when a property already has a default and a designer changes it.

## Decision

Allow a different valid default for an existing property in a **new compatible
model revision**. Preview the impact on mappings, retained reads and published
consumers. Check type and provider compatibility and recheck the expected
revision at explicit adoption. A rejected adoption leaves the previous
revision intact. Changing a default grants no permission to change a key,
narrow a type or reinterpret an invalid value.

Resolve the effective value from the explicitly selected read model. For
example, publication A predates the nullable property `rank`. Model B adds
it with default 7. Model C changes the default to 8.

| Read | Result for a record in A |
| --- | --- |
| Original model A | Original shape, without `rank` |
| Model B | `rank = 7` |
| New read explicitly selecting C | `rank = 8` |
| Continuation of the B read after C is adopted | `rank = 7` |

For records written under a model that declares the property, a stored value
wins, including zero. A permitted explicit null stays null. An absent nullable
property without a default reads as null. Invalid values fail explicitly.

## Consequences

Apply one interpretation to projections, filters, sorting, aggregation and
pagination, including ties. Keep the resolved Query version, read model,
defaults, profile, arguments and exact publication for the entire execution.
Recheck current authorization on every page. Published Query and Tool contracts
retain their approved shapes and version selection rules.

No adoption rewrites stored rows or backfills sealed publications. Compare the
original record identities, payloads and receipts before and after the change.
Test changing the **same property** across a continuation. Adding a different
defaulted property leaves that case untested. See the
[implementation status](../reference/structured-documents.md#structured-ingestion-decisions).
