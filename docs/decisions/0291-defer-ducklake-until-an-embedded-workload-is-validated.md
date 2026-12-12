# ADR-0291: Defer DuckLake until an embedded workload is validated

## Status

Proposed

## Context

[#1466](https://github.com/gbaudrit/agentstration/issues/1466) considers DuckLake as an optional physical layout for the embedded provider. The current workload uses bounded RSS acquisitions, immutable publication in PostgreSQL and queries issued under exact model and publication evidence. The DuckDB provider in [#1464](https://github.com/gbaudrit/agentstration/issues/1464) is deferred. Its executable baseline and a workload with a measured need for independent object storage are prerequisites for a meaningful comparison.

## Decision

Defer adoption. Keep the PostgreSQL reference provider and preserve the ASC and AEP contracts. Evaluate DuckLake when an embedded workload establishes a need for externally managed data files or independently scalable object storage.

## Evaluation criteria

Compare the DuckDB baseline and DuckLake using identical inputs and provider-neutral assertions. Record software and catalog versions, input size, read and write concurrency, storage topology, and measured query and ingestion times. Verify that concurrent writers preserve publication isolation, retries preserve exact evidence and failed sealing keeps staged rows invisible. Check historical reads and continuations while an operator expires snapshots. Verify that the catalog and object-store roles are independently scoped, and that startup needs no destructive privileges.

The PostgreSQL lane can be reproduced with the provisioned PostgreSQL 17 fixture and `AGENTSTRATION_TEST_ASC_POSTGRES` running `Agentstration.Extensions.PostgreSql.Tests`. Its structured publication tests cover DataSpace isolation, empty publications, exact history and paging. A DuckLake comparison requires the deferred DuckDB provider and a representative workload.

## Consequences

No DuckLake dependency or configuration is introduced. An eventual opt-in provider strategy must preserve exact history, publication atomicity and logical identity while documenting separate operator permissions for provisioning and retention.
