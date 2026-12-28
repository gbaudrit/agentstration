# ADR-0356: Agent Model Profile adoption publishes a new generation

## Status

Accepted. The maintainer approved the generation and atomic publication choice for #1031.

## Context

An Agent revision records the exact identity and generation of its Model Profile under ADR-0178. Updating the profile can make the original revision unavailable. Preparing that Agent generation returns the existing revision. A single conditional Agent operation is needed for an authorized caller to adopt the reviewed profile generation without changing the Agent definition.

## Decision

- Agent application code reviews the exact owned Agent and its published revision, the pinned and proposed generations of the same Model Profile, and the other dependency evidence. Review reads existing state and returns a generic reason when evidence is unavailable.
- Confirmation requires a stable action ID, the reviewed evidence and current owner write authority. Inherited profile use requires a grant for the exact reviewed profile. The storage boundary compares the reviewed resource and profile policy versions before committing.
- A changed pin advances the same Agent UID to generation G+1. The Agent definition and the revision's other resolved dependencies remain the same. The Agent update, immutable revision and action receipt commit in a single transaction. The new revision uses the existing Agent definition hash format.
- The receipt is scoped to the Agent owner. A retry with the same evidence and current authorization returns the recorded outcome. Reuse of the action ID for different evidence conflicts. A confirmed unchanged review can record a receipt without publishing a revision.
- Existing Agent revisions and published Flow references retain their exact identities. Preparation and Worker readiness are separate operations. The Runtime continues to enforce exact pins.

## Consequences

The Agent family exposes the review and confirmation operations to #1199. Plan selection, ordering, execution history and explicit downstream Flow adoption remain owned by #1199. Console interactions and batch adoption remain tracked by #2725. The receipt is retained independently of the source and result revisions so retention of the immutable revisions does not determine replay behavior.
