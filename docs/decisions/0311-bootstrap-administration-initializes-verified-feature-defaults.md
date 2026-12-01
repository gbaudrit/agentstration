# ADR-0311: Bootstrap administration initializes verified feature defaults

- Status: Accepted
- Date: 2026-12-01
- Related: [#1436](https://github.com/gbaudrit/agentstration/issues/1436), [ADR-0241](0241-bootstrap-declares-local-descendant-access.md), [ADR-0308](0308-resource-access-composes-descendant-rules-and-verified-contributions.md), [ADR-0309](0309-feature-administration-previews-operational-access.md), [ADR-0310](0310-provider-and-service-type-operational-activation.md)

## Context

Extension enrollment and local consumer administration have different authorities. A user must be able to apply an independent administrative profile without changing or reinstalling the extension. The previous Bootstrap declaration supported targeted allowances but not general descendant rules, denials, related collections or operational activation. Its consumer resolver required enabled contributions before resource application, which prevents applying a declaration intended to enable those contributions.

The maintainer approved explicit `all` selection, a snapshot default and opt-in future contributions, independent access/activation and an observable administration stage before dependent resource validation. Existing explicit decisions and immutable executable assignments must remain authoritative.

## Decision

### Local declarations and exact identities

Extend `ResourceAccessPolicy` with `allDescendantActions`, targeted `deniedActions` and optional `selection: { related: all }`. Add `ResourceActivation` with an explicit `enabled` value and the same optional collection selection. Without selection it administers the exact activatable resource, not a composition-only ToolSet. Installation and administration profiles remain independent. Managed Pack/extension contexts cannot declare local administration.

Administrative selectors use exact owner/namespace/kind/name or `extensionRef` with one exact registration name or public extension ID, optional installation ID and exact contribution kind/ID. Resolve from the profile's owner scope using owner write authorization. Enrollment and family services provide membership. ToolSet projection records its public `ContributionId` explicitly; generated names and prefixes supply no membership evidence. Normal consumption still uses its existing visibility, eligibility, activation, availability, generation/version and pin checks.

Administrative policies follow the live exact resource UID across refreshes. Ordinary Bootstrap resource-policy declarations keep ADR-0241's existing optional generation/version binding. A recreated identity never adopts its predecessor's policy or collection default.

### Durable collection defaults

Persist one independently versioned collection-default record per exact parent identity, separately from governed content, individual policies and individual operational states. Access and activation are independent aspects. For each aspect, omitted/false `includeFuture` stores the reviewed member UIDs; true stores an explicit open selection. Every evaluation still requires current verified membership and exact owner identity. Removing membership makes its default ineffective. A new UID is not an old snapshot member.

Use the existing access graph for discovery, preview and execution. Preserve prerequisite/Extension eligibility, action-specific checks, direct Instance-to-Workspace grants and explicit individual denials. After explicit member decisions, applicable collection denials precede inherited ToolSet allowances; an explicit direct member grant remains authoritative. Valid ToolSets retain ordinary member-access inheritance; snapshot selection is not a change to that existing rule. A consumer-created ToolSet cannot delegate through collection defaults unless the member's family-owned `InheritFrom` proof authorizes that set.

For activation, explicit individual state wins, then a verified ToolSet default, then a broader verified collection default, then the family declaration. Conflicting defaults at the same specificity use disabled-first. Defaults never create a fictitious activation capability on compositions/publications, publish resources, change definitions/generations/pins, grant access, or cancel running work. APIs and runtime use the same effective activation resolver; technical availability remains separate.

Initialization is create-only per aspect: preserve saved defaults and explicit individual overrides on retry or edited YAML. Provide owner-authorized GET/PUT administration with current membership and ETag checks for deliberate replacement or clearing; clearing collection aspects never removes individual settings. Persist equivalent SQLite/PostgreSQL models and audit writes. This is unreleased fresh-data schema work, not an upgrade/compatibility migration.

### Staged application

Reuse the existing engine and family handlers. Startup now performs topology/workers/builtins, extension enrollment and materialization, **feature access and activation**, then consumer dependency/use validation and dependent resources, then finalization. Presence lookup is administrative; it does not grant use or substitute for consumer checks. Only selected requirements block readiness; optional unrelated extensions remain optional.

Manual compositions containing administration use the same handler phases. Preview is read-only, binds current administration identity/membership, and labels dependent validation as deferred. Revalidate consumers after administration; preserve actual resolved bindings, configured inputs and failure codes/results. An explicit denial/deactivation or unavailable prerequisite still blocks consumers. Phase filtering retains Source/seed disposal, provenance and existing Workspace-seed target/prerequisite restrictions; it introduces no second seed/provisioning engine.

Recheck catalog/target fingerprints before mutation, verify the reviewed membership at application, retain ETag conflicts and partial outcomes, and bound enrollment waits with cancellation and existing timeouts. The Console exposes the new localized stage using its existing progress contract. No additional confirmation is required.

## Consequences

- Operator-authored profiles can administer contributions after a separate installation and before any dependent consumer is admitted.
- `all` has explicit current/future semantics; reapplication does not silently expand a saved snapshot or replace an administrative choice.
- Durable defaults remain inspectable/editable outside Bootstrap, with individual overrides retained.
- AEP ToolSet contribution IDs become an explicit projection contract without activating, publishing or sharing a newly projected set.
- Existing consumer authorization and immutable execution boundaries remain in force. New reusable browser coverage stays gated by maintainer UX validation and merge in [#1437](https://github.com/gbaudrit/agentstration/issues/1437).
