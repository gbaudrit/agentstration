# ADR-0312: Resource access drafts compose parent and feature grants

## Status

Accepted

## Context

The maintainer's follow-up to [#1436](https://github.com/gbaudrit/agentstration/issues/1436) requires upper-panel grants to authorize verified features and immediately update the lower panel before saving. Separate Save commands made eligibility and effective rights difficult to predict. ADR-0308 separates the parent's policy from contribution policies; ADR-0311 supplies explicit collection access defaults without altering governed definitions or activation.

## Decision

Retain those authorization boundaries. In Console screens composing a verified related-resource panel, editing the parent policy is an explicit grouped administrative command. Its proposed parent policy is combined with an explicit collection access default allowing discovery and use, gated by the parent's effective action-specific access. The default covers the reviewed nontechnical member UIDs. An existing explicit future-member selection remains open; otherwise later members are not silently included. Current and future descendant scopes follow the parent's general or targeted propagation rules. Preserve existing collection-denial grants, independently authored member decisions, direct Workspace grants, activation defaults and operational overrides.

The generic policy PUT and Bootstrap declarations retain their independent meanings. A parent policy alone does not create contribution access. Grouped Console grants persist both declarations explicitly, reusing the same graph as discovery and execution. Preview accepts a proposed parent policy, membership token and policy/default ETags; validates the exact owner, identity, ancestry and verified membership; and evaluates the entire draft without writes. The lower editor can stage unit exceptions against that proposed eligibility.

The application service prepares and validates all writes before one atomic access-store commit. SQLite and PostgreSQL use a serializable transaction for the reviewed parent/member policy versions and collection-default version. A conflict rejects the whole draft. The store is a narrow transaction boundary, not a second authorization engine. No schema, definition generation, publication, immutable assignment, operational activation or external credential changes are introduced. Administrative policies in the grouped editor bind the live exact resource UID after validating the reviewed current identity; ordinary API/Bootstrap policy pins are retained.

A resource-local presentation session joins both Access panels, their retained drafts and the existing leave guard. Both panels publish to one standard bottom `UnsavedChangesBar` in the shared resource template, including governed resources whose definition is read-only. Save is unavailable during preview or conflict review. Discard restores both panels together. Other definition drafts retain their own lifecycle. Parent revocation makes retained contribution configuration ineffective; it does not delete it.

## Consequences

- Global and targeted parent grants have one visible preview/save workflow, with no intermediate parent save.
- Explicit refusals remain visible and authoritative under grouped grants; authorization and activation remain separate.
- Existing collection and policy contracts gain bounded draft/transaction operations, with equivalent offline store behavior.
- This refines the Console workflow in ADR-0308 without replacing the underlying policy precedence or independent Bootstrap administration in ADR-0311.
- [#1437](https://github.com/gbaudrit/agentstration/issues/1437) continues to gate the new reusable browser journey on maintainer validation and merge; implementation behavior tests and desktop/mobile smoke checks remain required.
