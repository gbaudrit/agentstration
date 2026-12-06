# ADR-0298: Family permissions authorize exact resource scopes

## Status

Proposed

## Context

Console and HTTP clients need the same decision when they invoke a business action. Existing role grants cover broad categories such as `resources/read`. A business action also needs the logical scope of its target. Console context selection only identifies a presentation context and may not replace the authority supplied by a credential.

## Decision

Resource families define permission identifiers and the scope kinds they support. Infrastructure composes the definitions. Identity evaluates the caller and the exact scope. The owning family calls that decision before querying or mutating the target, and applies its resource-specific visibility and lifecycle constraints. Console uses the same catalog operation as REST. The initial operation is `agents/list`.

Existing default grants continue to authorize the operations they currently enable. During the transition, a family may declare the existing grant that covers an operation. Permission descriptions distinguish this compatibility grant from the new operation identifier. Scoped decisions for PATs retain the intersection established at authentication. Console selectors preserve each authenticated credential scope. Short-lived Console delegations carry the logical scope of their signed operational Workspace. Scoped decisions evaluate current grants using that boundary. PAT descendants require a currently authorized issuer in addition to the persisted chain, granted permissions and expiration. Work and Flow persist the credential identifier for worker authorization and retries.

## Consequences

Families can introduce operation permissions without adding a central list of resource kinds. The existing Workspace-backed PAT contract remains described by ADR-0070 until the PAT lifecycle, storage and transport changes are delivered. The initial scoped decision does not introduce hierarchical PAT issuance or resource-specific token selectors.
