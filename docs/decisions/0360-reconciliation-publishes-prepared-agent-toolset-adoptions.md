# ADR-0360: Reconciliation publishes prepared Agent ToolSet adoptions

## Status

Proposed

## Context

ADR-0150 and ADR-0178 require published Agent revisions to retain exact ToolSet versions and member pins. ADR-0358 publishes a selected ToolSet successor. An authorized operator needs to adopt that successor in one Agent and optionally publish one selected downstream Flow. Existing revisions and unselected consumers retain their original bindings.

## Decision

- The operator prepares the next Agent generation using the existing authoring workflow. The review selects two publications of the same ToolSet and the Agent revision pinned to the previous publication. It verifies the prepared definition against the source revision, with only the reviewed ToolSet version changed.
- The first supported case is one complete ToolSet assignment in the Agent's owner and namespace. One member changes to a compatible publication of the same relay. Exact pins for unchanged dependencies are preserved. The review binds the authoring and publication ETags, Tool and provider evidence, and applicable inherited Use grants. Confirmation revalidates the evidence and current authority.
- The Agent service publishes an immutable revision of the prepared generation and a scoped action receipt in the same transaction. The canonical publication address must be available. A replay returns the committed result. The command preserves the prepared Agent resource and earlier revisions. Worker activation remains a separate operation.
- The operator can also select one existing Direct Flow publication in the same owner that pins the source Agent revision, and supply its unused target version. The review binds both families’ evidence and both action IDs use the ledger from ADR-0357. Before a first Agent write, the execution rechecks the reviewed Flow or recovers the recorded Agent result.
- The Flow service publishes the new immutable version from the exact Agent receipt. It rechecks current authority and Flow preconditions and verifies the canonical successor’s ToolSet adoption provenance. The source Flow and active version retain their identities. The two stores commit independently. When Flow publication is refused after successful Agent adoption, the Agent publication remains available and the ledger reports both outcomes.

## Consequences

Consumers keep the Agent revision they originally selected. ToolSet bindings outside the supported case remain in preview. The adoption command uses the existing Agent version and hash conventions. An unselected Flow keeps its original Agent pin. Flows with a saved draft, managed origin, or an unsupported definition remain preview-only. As in ADR-0357, forced purge between successor validation and Flow commit can leave an unavailable exact revision.
