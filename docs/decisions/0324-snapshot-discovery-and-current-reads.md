# ADR-0324 — Snapshot discovery and Current reads

## Status

Accepted

This decision extends [ADR-0323](0323-knowledge-versions-govern-snapshot-queries-and-tools.md)
for [#1991](https://github.com/gbaudrit/agentstration/issues/1991).
Implementation and verification remain open.

## Context

An Agent counts 100 articles in Snapshot S1. Before it fetches the titles,
the Projection publishes S2 with 120 articles. The count and titles must
agree. The same Agent may also need to discover S2 and compare it with S1.
Protecting the cursor of a single Query only covers that Query's pages.

## Decision

### Share the Current Snapshot within one Agent invocation

Resolve `Current` on first use for a given Projection in the same logical
Agent invocation, admitted Knowledge contract, scope and partition. Retain
that exact Snapshot across independent calls, including different Queries
and Tools. Concurrent first reads must agree. Each operation still selects
and verifies its own eligible member and retains its own arguments, result
contract and continuation.

Preserve the selection across retries, suspension, restart and Worker
reassignment. Resolve again for a new invocation, even within the same Run.
Never share a selection across participants or isolation boundaries. Apply
[ADR-0312](0312-agents-bind-tool-exposures-at-admission.md) and
[ADR-0320](0320-initiators-isolate-knowledge-and-store-instances.md).
Refuse a missing or unauthorized target without switching to a successor.

An `Exact` call selects the requested permitted evidence. A `Fixed` Tool
keeps its reviewed target. Neither changes the invocation's `Current`
selection. Listing history does not select a Snapshot for a content read.

### Expose discovery as a separate Knowledge operation

Offer `ListSnapshots` as a native, read-only Knowledge operation. Exposing
it as a Tool requires explicit review, selection and authorization.
An approved Query alone grants no discovery operation. Discovery alone
grants no content access and cannot broaden a Tool's permitted selectors.

Return only authorized metadata, including a logical Snapshot reference,
publication time, producing Knowledge version and eligible member references.
Use persisted evidence only under
[ADR-0234](0234-knowledge-consultation-reads-only-metadata.md). Discovery
never prepares a source, probes a provider or guarantees availability.
Within the adopted Knowledge identity and major, show a member only if the
caller has historical read authority for it under an approved operation. Apply the
direct single-source rule of ADR-0323. If no eligible member remains, omit
the Snapshot. Filter before counting and paging. Hidden members and Snapshots
must leave no names, counts or gaps in the public results. Any Query filter
can only narrow this visible set.

Filter dates by **Snapshot publication time**. A price for 15 November,
acquired and published on 16 November, appears in the 16 November listing.
The content Query handles the business date. Acquisition time belongs to
provenance. Listing never resolves a date to a substitute content selection.

### Refresh discovery between searches and stabilize each search

Each new search sees eligible history at its start, including publications
that arrived after the first `Current` read. Preserve that search's membership
and order through pagination. New publications cannot displace, duplicate or
skip entries. Bind continuation to the caller, scope, approved operation,
filters and original search. Keep provider details protected.

Recheck discovery and member rights before each page and content rights
before every read and delivery. A stable search never preserves revoked
rights. Deny continuation if the original authorized result can no longer
be served safely. Preserve the refusal rules of
[ADR-0322](0322-disabled-knowledge-withholds-admitted-results.md).

## Consequences

| Action in one invocation | Authorized result |
| --- | --- |
| Count articles using `Current` and start a history search | S1 has 100 articles. The search includes S1 and earlier eligible Snapshots. |
| Publish S2, then fetch titles using `Current` | Titles still come from S1. |
| Continue the first history search | S2 stays outside that search. |
| Start another `ListSnapshots` search | S2 is discoverable if eligible. |
| Read S2 using `Exact`, then count using `Current` | The explicit read sees S2. The count still uses S1. |

Core must preserve the invocation's selection separately from each search
and each Query execution. An operational history listing alone cannot
establish which members a particular Agent may read. The
[impact assessment](../architecture/implementation/knowledge-query-versioning-impact.md)
identifies where to verify these guarantees.
