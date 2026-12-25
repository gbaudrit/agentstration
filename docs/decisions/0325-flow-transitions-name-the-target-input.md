# ADR-0325 — Flow transitions name the target input

## Status

Accepted

The maintainer [approved this decision under #2118](https://github.com/gbaudrit/agentstration/issues/2118#issuecomment-8078051715)
on the [`2b4a32c3` candidate](https://github.com/gbaudrit/agentstration/commit/2b4a32c34fa77dc39775ea32a41873d2e9601653).
Implementation is tracked in [#1646](https://github.com/gbaudrit/agentstration/issues/1646).

## Context

[ADR-0215](0215-process-regions-have-derived-flow-identities.md) gives each
processing step a private region. The source event identifies the connection that
starts processing. With only a destination step name, authors depend on graph
topology to distinguish ordinary step activation from the return that completes
a process unit.

## Decision

A transition may persist `targetInput`. Steps that accept activation expose
`input`. ForEach and ForEachArtifacts also expose `result`, the return from
their own `process` region. A transition inside that region must use `result` to
connect to the owner. An external transition must use `input` to activate it.
The Flow validator rejects unavailable ports and reports the transition that
violates the region boundary.

When the field is absent, a transition from the owner's region to the owner
resolves to `result`. Other transitions resolve to `input`. JSON and YAML omit
the absent value, preserving existing definition hashes. Composition keeps the
authored port when rebinding a transition.

The authority derives the process unit graph from the published definition.
It converts the return to a transition to the synthetic result Output. The
condition, priority, and payload forwarding stay attached to that transition.
`${transition.output}` continues to refer to the source step's output. Execution
and contract inference use the same target input resolution.

## Consequences

Bootstrap and the Flow authoring surfaces can round-trip named target inputs
through the existing graph contract. Existing published graphs and derived
process definitions retain their identities. The contract exposes ports owned
by the step type.
