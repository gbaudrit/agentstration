# ADR-0313 — Store producers govern context freshness

## Status

Accepted

On 2026-12-14 the maintainer resolved the producer and Context Provider
questions in [#1570](https://github.com/gbaudrit/agentstration/issues/1570).
This decision completes the operation selection and recovery rules in
[ADR-0312](0312-agents-bind-tool-exposures-at-admission.md).

## Context

An Agent needs two contributions before answering a question. The first
comes from a current documentation Store. The second requires a protected
refresh of a stale inventory. The refresh may replace data, require approval
or fail. A model Tool loop can then make several calls within the same
invocation. The Agent needs consistent input across those calls.

## Decision

### Reserve one producer per verifiable write scope

Bind a DataSource or Projection to its destination, input mapping, write
scope and freshness policy. In V1 admit at most one producer per scope.
Multiple producers may use the same Store only when the provider can prove
and enforce disjoint effects, including replacement and cleanup. Otherwise
treat the whole Store as one scope. Reject a conflicting binding before
writes, including races between two configuration requests. For example,
two independently replaceable EntitySets can qualify. A whole-Store
replacement overlaps both. There is no overlap or merge mode in V1.

The Store coordinates refresh and reports freshness per producer and in
aggregate. Preserve Agent contributions. Neither an Agent write nor a
successful acquisition proves that another producer published fresh data.
Share ongoing work only across equivalent, authorized requests. Check each
consumer's partition and rights again before returning data.

### Prepare all selected contributions before inference

An Agent selects individual Context Providers independently of callable
Tools. An unbound optional Knowledge requirement contributes no provider.
Every **selected** provider is mandatory. Prepare each contribution once
per logical Agent invocation, before its first model call. Use the exact
admitted operation and target. Apply the producer binding's freshness,
on-demand refresh and stale-data rules directly. For a direct DataSource
use its acquisition policy. A Context Provider has no second refresh policy.
Authorize any required acquisition or update separately.

Preserve bounded results for subsequent model calls and Tool loops in that
invocation. Recheck authority before reuse. A later invocation evaluates
freshness again. A policy-permitted stale result may satisfy the request
within its original partition. It cannot bypass denial or missing authority.

### Suspend before a protected effect

Keep durable preparation progress on the existing invocation. Identify each
pending operation by participant, invocation, selected provider and admitted
exposure. Protect the exact target, status and completed contributions.

1. If preparation, acquisition or refresh needs interactive approval, stop
   before the effect. Request a scoped, expiring decision through the existing
   [approval path](0305-durable-tool-batches-gate-protected-calls-on-approval.md).
   No model call may start while preparation is pending.
2. On approval, verify the decision, approver, current assignment, delegation,
   permissions, partition and original target. Resume only unfinished work.
   A duplicate answer cannot start another effect. Recover uncertain effects
   only with [explicit replay evidence](0304-deferred-tool-replay-requires-an-explicit-guarantee.md).
3. Release the complete context to the model only when every contribution is
   available and authorized. Denial, expiry, cancellation, revocation or a
   missing contribution blocks the invocation. Return a bounded diagnostic
   without disclosing protected data. A late answer cannot restart it.

## Consequences

- [#1579](https://github.com/gbaudrit/agentstration/issues/1579) owns writer
  exclusion and freshness. [#1585](https://github.com/gbaudrit/agentstration/issues/1585)
  defines one bounded operation per provider. [#1586](https://github.com/gbaudrit/agentstration/issues/1586)
  owns selection. [#1589](https://github.com/gbaudrit/agentstration/issues/1589)
  implements preparation and recovery in the existing Runtime.
- Existing [Tool batches](0303-suspended-tool-batches-resume-in-call-order.md)
  assume a previous model turn. Preparation needs durable progress before
  such a turn exists. Never fabricate a model call ID. The
  [sequential 1.5 route](0306-sequential-workflows-resume-a-whole-assignment.md)
  excludes approvals. Reject incompatible assignments before effects until
  they demonstrably support this phase.
- [#1594](https://github.com/gbaudrit/agentstration/issues/1594) must suspend
  after the first contribution, change Workers, redeliver the approval and
  observe a single protected refresh. Test refusal and missing contributions
  with zero model calls. Existing completed work stays protected on failure.
