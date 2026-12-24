# ADR-0288: Compatible model reads pin historical defaults

## Status

Accepted

## Context

[#1463](https://github.com/gbaudrit/agentstration/issues/1463) lets a DataSpace explicitly adopt compatible additive model revisions while retaining immutable publications. A Query may read a retained publication with the original model or explicitly select a compatible newer model. Default interpretation must agree across row evaluation, sorting, aggregation and pagination.

## Decision

An exact historical read using the original model keeps its original behavior. A Query that explicitly uses a compatible newer model evaluates a property against that read model.

| Stored state | Effective value under the newer model |
| --- | --- |
| Property is absent and the model declares a native default | Use the declared default, such as CSDL `$DefaultValue`. |
| Property is explicitly null and the read model permits null | Keep null. |
| Property is absent, nullable and has no default | The initial query profile interprets it as null. |
| Property is invalid under the read model, or a required value is absent with no admitted default | Reject unsupported compatibility or fail explicitly when invalid data is encountered. |

The same effective value applies to projections, filters, sorting, aggregation and cursor evaluation. At the start of execution, pin the resolved read model, exact version, definition and effective defaults with the query profile and exact publication. Continuations reuse that evidence for the entire query. New model or Query publications and changed defaults cannot alter an in-flight execution. Existing authorization checks continue on each page.

## Consequences

An explicit compatible model adoption can affect new reads and future acquisitions. Published Query and Tool output contracts remain governed by their own publications. Historical publications are physically immutable. Defaults are evaluated during the read, without backfill or automatic migration. Providers must validate compatibility and reject constructs or operators they cannot execute with these semantics.
