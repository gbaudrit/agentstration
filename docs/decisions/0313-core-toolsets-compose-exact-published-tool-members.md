# ADR-0313: Core ToolSets compose exact published Tool members

## Status

Accepted

## Context

The native Staged artifacts and Knowledge ToolSets are composed by platform provisioning components, while their Tools are governed by the internal Tool component. Requiring identical component references excludes their published members from verified access administration and inheritance. The membership requirement in ADR-0308 must retain exact proofs without treating platform component names as resource ownership.

## Decision

A Core-governed ToolSet can include a same-owner Core-governed Tool from another Core component through its exact current immutable publication. Both resources must have Core management authority and built-in origin. The publication must retain the ToolSet's exact UID, owner, namespace, name, generation, declared version and management authority. Each member must match the Tool's exact UID, owner, namespace, name and current generation. Ambiguous, foreign, stale or mismatched evidence fails closed.

This exception applies only to publication-backed Core composition. Managed drafts still require their existing exact member proofs and matching manager. Operator and Extension membership rules remain unchanged. Core-looking names, annotations or prefixes provide no authority. The same projection supplies administrative inventory and authorization inheritance; explicit refusals and consumer scope isolation remain authoritative.

Console policy coordinates retain their catalog meaning: a Flow uses the actual published version value; a ToolSet's definition version is not a top-level resource identity version and is not supplied as an access-policy pin. No definition, publication, generation or operational activation changes are made by access administration.

## Consequences

- Native ToolSets expose their verified published Tools and can administer descendant access through the existing shared draft.
- Regression checks cover cross-component Core publication, stale pins, foreign authority, cross-owner membership, unchanged resource content and real Console saves.
- No HTTP, storage schema, compatibility or migration change is required. This corrects #1436 and is delivered with #1438; deferred reusable UX follow-up remains #1437.
