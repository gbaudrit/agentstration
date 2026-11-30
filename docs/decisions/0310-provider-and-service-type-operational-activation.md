# ADR-0310: Provider and service type activation uses the operational overlay

- Status: Accepted
- Date: 2026-11-30
- Related: [#1436](https://github.com/gbaudrit/agentstration/issues/1436), [ADR-0308](0308-resource-access-composes-descendant-rules-and-verified-contributions.md), [ADR-0309](0309-feature-administration-previews-operational-access.md)

## Context

The Features surface must support administrative activation of ToolProviders and ConnectedServiceTypes in addition to Tools, Agents and Flows. Editing an extension-governed definition to enable these contributions would change its generation and invalidate governed content. Technical availability and authorization remain separate facts.

## Decision

Family projections advertise activation for ToolProviders and ConnectedServiceTypes. Both fall back to their declared enabled value; the existing exact UID, owner, namespace and kind operational state overrides that value. Verified collection membership, owner write authorization, independent ETags, bounded batches and audit use the existing application operations. No new persistence representation or migration is needed.

Tool provider activation is checked before invocation through Console, MCP, Flow and ToolSet/publication resolution. A disabled provider blocks its Tools without changing their individual activation or access. Re-enabling it restores only Tools whose own activation, access and dependencies allow use. Administrative inspection and refresh remain available.

Connected Service type activation is checked when validating, authorizing or resolving a service's pinned type and before discovery/acquisition execution. Disabling a type blocks new uses, including through already configured services. Definitions, versions, schema digests, existing services and access policies are retained. No command cancels an already executing operation.

Features retains native identities, family icons, verified ToolSet groups and one activation counter per group. Access shows authorization independently from disabled, unavailable or unreported availability. It does not present unknown availability as an unusable resource through an ambiguous aggregate counter. The Connected Service type is consultable at its exact owner and namespace through a read-only native details screen; the generic Access component retains its own administration authority.

## Consequences

- Provider and type switches affect all already authorized consumers without granting access or changing executable pins.
- Unknown or unsupported resource families still have no synthetic activation capability.
- SQLite and PostgreSQL reuse their existing operational overlay behavior.
- Behavioral tests cover blocked use, retained definitions and policies, independent conflicts and reactivation. Desktop/mobile inspection and existing browser regressions remain required; the reusable combined journey stays deferred in #1437.
