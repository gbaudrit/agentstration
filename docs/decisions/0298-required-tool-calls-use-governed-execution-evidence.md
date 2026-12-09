# ADR-0298 — Required Tool calls use governed execution evidence

## Status

Proposed

## Context

An Agent can return a final answer even if it skipped a Tool the task depends on.
Feature [#1513](https://github.com/gbaudrit/agentstration/issues/1513) lets Agent
authors require an authorized Tool and lets Flow authors set a requirement for
one Agent step when the Agent has left the policy unspecified.

## Decision

An Agent owns the per-Tool policy. A missing entry delegates the choice to the
Flow. Explicit optional and required entries take precedence. Agent revisions
pin policies by canonical Tool identity from the effective authorized catalog.
A Flow version can require additional calls on an exact Agent step only for
Tools that the revision authorizes and leaves unspecified.

The AWP authority adds the effective requirements to the Agent's model
instructions. It also checks the existing governed Tool lifecycle journal
before accepting an Agent Run's completed turn or a Flow's completed Agent
step. A direct run uses the authorized turn attempt. A Flow uses the run,
logical step and Agent revision so a durable resume can still observe effects
from the same step. Each required Tool must have a successful invocation.
Missing and failed calls produce distinct execution errors.

## Consequences

The policy uses the same approval, authorization and Tool pipeline as ordinary
Agent Tool calls. Existing Agent and Flow definitions without a policy have no
additional Tool-call requirement. A rejected completion prevents the Worker
from advancing along the Flow. Branches whose Agent step was never reached
impose no requirement.
