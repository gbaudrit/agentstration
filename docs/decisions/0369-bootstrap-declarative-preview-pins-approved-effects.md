# ADR-0369 — Bootstrap declarative preview pins approved effects

## Status

Proposed

## Context

Bootstrap needs one approval preview for selected profiles and minimal unit-only provisioning. The approved revision must identify the target, actor, authority, input evidence, effect limits and native revisions independently of the order in which the operator selected equivalent roots. #1621 prepares this evidence for the durable application in #1622.

## Decision

An explicit versioned composition can request a declarative application plan with a maximum permitted effect count. Explicit mode admits profiles and unit roots. Dependency-only mode admits individual unit roots and uses the same native requirements and catalogue closure. In both modes the plan retains selected and required reasons, and a dependency with multiple reasons contributes one effect. The preview calls read-only family planners and records exact retained resource evidence.

The `agentstration-bootstrap-application-plan-v1` fingerprint uses canonical UTF-8 JSON. It binds the approved actor, selection mode, normalized variant, exact concrete or symbolic destination, maximum permitted effects, profile revisions, catalogue pins, authorized Native revisions, expected management authority, prerequisites and blocking diagnostics. Profile selection permutations and duplicate equivalent reasons normalize to one fingerprint. A changed target, catalogue publication, effect, revision, owner, variant or bound input requires renewed approval. Typed protected choices retain references only. The API returns opaque evidence for ordinary evaluated configuration and revision checks.

A prospective Workspace is identified by its exact authorized Tenant and normalized Workspace name and display name. Workspace creation is an explicit reviewed effect. Workspace resource effects retain logical native addresses without a Workspace GUID. Exact ancestor references and deterministic selected or required declarations can be checked before approval. Checks that need the newly created Workspace remain deferred only when their possible effects are already represented in the bounded plan. Unresolved or incompatible references block approval.

The authorization and mutation boundaries remain in native family commands. The current preview and Workspace destination checks do not create a Workspace, enroll an extension or create resource effects. #1622 persists the immutable approved revision, resolves the created Workspace through its receipt and checks approval again at execution boundaries.

## Deployment and migration

Existing Bootstrap previews, topology selections and startup remain valid. Clients opt in by sending `declarativePlanOptions` with a versioned composition. A new approval client uses the returned plan fingerprint and its blocking diagnostics. Pack and extension authority still require the verified admission for their respective installation paths.
