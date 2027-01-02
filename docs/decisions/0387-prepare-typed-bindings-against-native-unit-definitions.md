# ADR-0387 — Prepare typed bindings against native unit definitions

## Status

Proposed

## Context

A unit manifest can be selected independently or contributed by one or more Bootstrap profiles. Each selection must preserve the unit's immutable publication and record the inputs and target separately. This implements the unit-side contract for #1618 under D2 and D3 in #2029.

## Decision

A unit may declare a top-level `bindings` list. Slot names are ordinal and unique. Each slot declares `kind`, optional `targetKind` for a resource, `required` (true by default), and an optional typed `default`. A use replaces an entire native field with `{ "binding": "slotName" }`. The family validates the JSON pointer and the slot's type and cardinality. A manifest can declare at most 128 slots and 128 uses. Every declared slot must have a use.

The supported scalar kinds are `string`, `integer`, `number`, and `boolean`. `resource` selects an exact scoped native address of its declared kind. `secretReference` selects an exact Secret address. The Parameter family accepts a required scalar under `definition.value`. The Connected Service family accepts native scalar, Parameter and Secret input positions. The pinned Connected Service type follows the existing native contract. Actual materialization still validates each input against the pinned type.

A required selection can come from the approved operator selections, the active profile overrides, or the manifest default, in that order. Each layer has at most one value per slot. Unknown names, duplicate choices, wrong types and unavailable resources produce blocking diagnostics. An optional unused field is omitted only where the family accepts it. The resulting definition must pass the full native definition validator. A profile override never modifies the authored content, owner or management intent.

The runtime resolver returns exact authorized native metadata. A Secret lookup uses the existing Secret and Vault `Use` decisions in read-only mode. It calls no Vault value, status or health API. Preparation preserves the raw and canonical manifest digests and creates a separate evidence digest over the exact target and the effective choices. Evidence for a protected slot contains the reference and the native revision only. Execution continues to resolve actual protected values through the owning family. The unit preparer currently accepts installed references when the native metadata is available. The dependency planner owns logical promises before materialization.

## Deployment and migration

Concrete manifests require no change. Native kinds must opt in before accepting templates. Existing configured Bootstrap initializer fields keep their current behavior. A profile can reuse a typed unit by selecting its exact catalogue version and supplying choices for named slots. Recompute the prepared evidence when a choice or native revision changes before accepting an approval.
