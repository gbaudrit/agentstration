# ADR-0367 — Resolve native dependencies from pinned candidates

## Status

Proposed

## Context

A Bootstrap composition can include roots from Local and Source profiles or individual units. Installing another profile to satisfy a dependency would activate unrelated resources. DRP-05 in #1620 resolves the missing native resources needed by the selected roots before execution planning.

## Decision

The shared ResourceGraph walks the existing family requirement descriptions. It first recognizes usable installed metadata at the exact visible address. A missing requirement can request one compatible authorized publication from a catalog adapter. The graph records the publication fingerprint and native definition without creating a physical UID. Each consuming edge is authorized separately. A shared dependency is ordered once and retains both incoming reasons. Existing resource, unavailable, promised and conflicting states remain distinguishable. DependencyGraph computes the deterministic order and reports cycles.

A v1 Bootstrap composition can provide `dependencyCandidates` alongside its selected roots. Candidate pins use the same Local installation or Source Version and Channel Snapshot evidence as root pins. Only a needed candidate is read. An authorized older exact pin can be used without choosing a latest release. Multiple authorized candidates at the same native address require an explicit choice. An inaccessible or missing publication yields a blocking diagnostic without exposing other Workspaces.

Graph preparation of a typed slot can retain a verified same-target logical reference before the target exists. This reference has separate evidence and carries no native UID, generation or ETag. Ordinary unit preparation still requires exact authorized native metadata. Borrowed native evidence includes the verified UID and revision. Secret use continues to use the metadata-only Secret and Vault authorization path.

Bootstrap preview retains the root composition evidence, graph order, discovered pinned dependencies, reasons and diagnostics. The graph does not apply resources. Family validation and the approved application journal consume this evidence in the plan and execution increments.

## Deployment and migration

Existing profiles without `dependencyCandidates` follow their current preview path. Applicants can use an empty candidates array to ask for a closure using only the selected roots and visible installed resources. Catalogues need an exact native manifest pin to supply an additional definition. Unsupported families or unverified provider-specific selectors are reported as blockers until their native definitions and resolvers support them.
