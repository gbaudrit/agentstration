# ADR-0358: Reconciliation publishes ToolSets with reviewed relays

## Status

Proposed

## Context

ADR-0150 fixes the identity, provider mapping and contract of each ToolSet member at publication. ADR-0202 gives each relay publication its own materialized Tool. Reconciliation can adopt an already published relay successor through the ToolSet owner while retaining the historical ToolSet and its consumers.

## Decision

- Select the exact old and new materialized Tools of one ordinary relay definition, one ToolSet source publication and an explicit available target version. The ToolSet and Tools belong to the same owner and namespace. The source publication matches its current draft. The new relay preserves the public schema and approval guarantees. The Tools family validates the provenance and exact current dependencies of the selected successor and all retained member pins.
- The new immutable ToolSet version changes the selected member pin and preserves its route, capability and the other members. The ToolSet draft, original publication, relay publications and existing consumers retain their identities. The owning family commands handle subsequent publication and adoption.
- The authorized graph preview identifies the selected member and the proposed exact binding. Confirmation revalidates the preview and calls the family service. The family rechecks current rights, authoring and publication evidence, then commits the successor and a scoped action receipt in one transaction. Duplicate attempts recover the same receipt. An occupied version or changed evidence requires a fresh review.
- ADR-0357 continues to apply to the Agent and Flow plan. Persisted actions of that plan retain their execution keys and checkpoint format.

## Consequences

This operation adopts an existing relay successor. Publishing a relay from a changed upstream Tool and adopting a new ToolSet in a consumer require their own conditional family operations. These actions remain available for preview. Unsupported or changed dependencies block execution without modifying the reviewed version or its consumers.
