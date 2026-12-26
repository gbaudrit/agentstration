# ADR-0322 — Disabled Knowledge withholds admitted results

## Status

Accepted

## Context

[ADR-0312](0312-agents-bind-tool-exposures-at-admission.md) preserves the target
of a Tool exposure after admission and requires reauthorization on recovery.
Knowledge definitions can also be disabled while a Run is active.

## Decision

Disabling a Knowledge definition denies further operations and delivery of
protected results for Runs that adopted its publications. Core keeps the
exact publication in the admission receipt. When it verifies the receipt, it
checks current access to that publication and its owner. A binding edit or a
new publication leaves the admitted target and version in place. Completed
effects are preserved.

Recovery checks the existing receipt and its dependencies without planning or
provisioning. Prepared Query contributions require current access to the
published Query and exposure before they can be given to the model.

## Consequences

A receipt with a Knowledge binding and no exact version cannot establish
admitted authority. Start a new Run when such a development receipt is
encountered. Store retirement continues to follow the Store lifecycle policy.
