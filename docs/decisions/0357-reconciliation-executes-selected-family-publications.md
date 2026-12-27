# ADR-0357: Reconciliation executes selected family publications

## Status

Proposed

## Context

ADR-0354 defines an authorized preview over selected dependencies. ADR-0356 gives the Agent family a conditional Model Profile adoption with an immutable successor and a durable action receipt. #1199 can now execute a bounded plan through the owning application services.

## Decision

- The first executable plan selects the old and current generations of the same Model Profile, its pinned current Agent revision and one existing static Direct Flow publication. The Agent and Flow have the same owner. The new Flow version is explicit and available. Unavailable, ambiguous, cyclic, truncated and unsupported selections remain previewable with their disposition.
- The review fingerprint binds the selected graph evidence, current authorization and exact family review evidence. Confirmation validates the same review and assigns a stable operation ID under the actor and owner scope. The ledger persists that accepted plan once in the existing relational planning store. Families own all resource writes.
- Agent adoption precedes Flow publication. At admission the Agent action rechecks the reviewed Flow evidence and recovers any committed Agent receipt. The Flow family checks its current authoring ETag and source publication and validates the exact R2 successor before conditionally inserting the selected version. New Flow publications preserve the existing definition, active version, original publication and other consumers.
- Flow receipts retain exact review evidence, the adopted Agent pin and technical publication result (version, ETag, time and hash). They do not duplicate the authored Flow payload. The Flow publication follows normal deletion rules, while its technical action evidence remains available for authorized correlation and recovery. Storage initialization converts receipts written by earlier implementations to this shape.
- Each action receives a stable family action ID. The ledger checkpoints against the expected version and admits one live attempt under a time-limited claim. A recovery can confirm a late immutable family receipt. A refusal after an uncertain earlier attempt remains retryable until its outcome can be established. Cancel records the request, preserves already committed outcomes and suppresses admission of further actions after the in-flight action is resolved.
- Resuming is an explicit action on the accepted plan. Results and replay use the original actor, owner and current authorization. An accepted operation ID cannot be rebound to changed evidence. The UI displays each action's disposition and treats publication and Worker readiness as separate operations.

## Consequences

The two owning stores enforce their own atomic publication and action receipt. The execution ledger coordinates recoverable partial outcomes across stores. An Agent publication confirmed before a later Flow conflict remains published. Flow references retain exact identities. A concurrent forced purge between successor validation and Flow commit can leave an unavailable exact revision, and the Flow resolver continues to refuse that reference. The scoped first cohort provides no guarantee about global topology or unrelated consumers. Tool relay, ToolSet and additional Flow shapes require matching conditional family operations before execution can include them.
