# ADR-0359: Reconciliation publishes reviewed Tool relay versions

## Status

Proposed

## Context

ADR-0202 gives each Tool relay version an immutable publication and a version-qualified Tool. ADR-0358 lets a ToolSet adopt an existing relay successor. Reconciliation also needs to publish the successor against the exact upstream Tool generation an operator reviewed.

## Decision

- The operator prepares a successor relay draft, compares two generations of the same upstream Tool and selects the prior relay publication and the draft's target version. The first supported case is an ordinary single-level relay with unchanged public schemas and execution policy. The owner and namespace are shared. The successor preserves or strengthens the approval requirement.
- The Tools service checks the draft, prior publication and materialization, exact current upstream Tool and its provider, and relay materialization provider. The review validates both target addresses are available. Confirmation revalidates the evidence and the actor's current authority. The store commits the immutable successor, its materialized Tool and a scoped action receipt in one transaction. Duplicate confirmation recovers the committed result. A stale dependency or occupied address leaves both target addresses untouched by the action.
- The operation preserves the draft and earlier publications. The operator can review and confirm a separate ToolSet adoption of the resulting relay through ADR-0358. Existing Agent and Flow bindings keep their exact identities. Conditional Agent or Flow adoption remains a separate family operation.

## Consequences

The successor is available after both new resources commit. Review and execution use local metadata without invoking the Tool. Managed upstream Tools and providers can supply exact read evidence. Managed relays, cross-owner dependencies, dynamic bindings and unsupported relay shapes stay in preview. The ordinary authoring workflow retains its existing publication entry point.
