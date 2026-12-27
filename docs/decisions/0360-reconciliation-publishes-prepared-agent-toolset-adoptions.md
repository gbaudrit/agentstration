# ADR-0360: Reconciliation publishes prepared Agent ToolSet adoptions

## Status

Proposed

## Context

ADR-0150 and ADR-0178 require published Agent revisions to retain exact ToolSet versions and member pins. ADR-0358 publishes a selected ToolSet successor. An authorized operator needs to adopt that successor in one Agent while preserving the previous Agent revision and its consumers.

## Decision

- The operator prepares the next Agent generation using the existing authoring workflow. The review selects two publications of the same ToolSet and the Agent revision pinned to the previous publication. It verifies the prepared definition against the source revision, with only the reviewed ToolSet version changed.
- The first supported case is one complete ToolSet assignment in the Agent's owner and namespace. One member changes to a compatible publication of the same relay. Exact pins for unchanged dependencies are preserved. The review binds the authoring and publication ETags, Tool and provider evidence, and applicable inherited Use grants. Confirmation revalidates the evidence and current authority.
- The Agent service publishes an immutable revision of the prepared generation and a scoped action receipt in the same transaction. The canonical publication address must be available. A replay returns the committed result. The command preserves the prepared Agent resource and earlier revisions. Worker activation remains a separate operation.

## Consequences

Consumers keep the Agent revision they originally selected. ToolSet bindings outside the supported case remain in preview. The adoption command uses the existing Agent version and hash conventions. Flow adoption of the resulting revision remains a separate family operation.
