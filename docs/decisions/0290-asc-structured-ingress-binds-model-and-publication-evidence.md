# ADR-0290: ASC structured ingress binds model and publication evidence

## Status

Proposed

## Context

[#1454](https://github.com/gbaudrit/agentstration/issues/1454) separates the lifetime of a DataSpace model adoption from the lifetime of a physical Storage. Acquisitions, retained Artifact readers and Queries must exchange exact evidence without relying on product resource resolution by a provider.

## Decision

Use the existing ASC structured MCP identity and the AEP protected configuration exchange. Carry an opaque DataSpace identity, stable entity-set identity, exact model adoption and digest in the authorized target. Protect effective model, logical source, mapping and optional adaptation definitions through the binding. Declare the actual provider format, dialect, mapping and query combinations. Interpret their contents through the selected provider profile.

A model-driven intake validates all projected records before staging. The staged receipt contains exact input and logical fingerprints, mapping and profile evidence, publication identity and bounded member references. The provider seals the publication separately. Reads and continuations require exact sealed proof and current scoped authorization. Replay with a changed original input or model/mapping evidence conflicts even if its projected output would have matched.

## Consequences

The independent content profile continues to support native transport and object transfer. Structured profile conformance can run in memory over MCP. Product modules can use the same receipt and continuation fixtures while PostgreSQL adopts the shared contracts. Future publication layouts can group several entity sets beneath a DataSpace without changing product ownership.
