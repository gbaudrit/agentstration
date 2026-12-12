# ADR-0299 — Knowledge Snapshot orchestration records authority-owned phases

## Status

Proposed

## Context

Knowledge projection admission, exact input selection, transformation, and Snapshot activation are durable authority operations. The existing projection Flow executes the projection composition, but starts after acquisition and finishes before Snapshot publication. That timing made the run link unavailable during acquisition and could show a successful run after the overall operation failed. A Runtime worker may have a single assignment slot. A Flow assigned to that slot cannot wait for an acquisition that requires a separate assignment on the same worker.

## Decision

Admit an authority-coordinated Flow Run on an exact, published built-in graph before starting acquisition. Record the acquisition, transformation, projection and publication phases at the existing Knowledge orchestration boundaries. Only the Knowledge coordinator advances the graph. The existing Flow composition and its pinned versions continue to execute in the Runtime.

A newly admitted child starts under the current phase and shares the operation's correlation. It keeps its own Runtime assignment and hosts its own native Flow descendants. Retained acquisitions used again are linked as provenance. The causal graph checks the physical and logical execution scope and the recorded attachment.

Record Snapshot publication success after the sealed output is catalogued and the active Snapshot pointer is saved. Failures are attached to the phase that failed. Recovery uses the same operation, child executions and publication identities. The graph and operation link are added for new projections. Published versions and existing run histories are immutable.

## Consequences

The global run can be inspected during acquisition. A failed publication can preserve completed upstream phases and leave the prior active Snapshot visible. Document preparation progress reports processed records while the provider transaction is open. The count can reach its total before sealing and activation finish.
