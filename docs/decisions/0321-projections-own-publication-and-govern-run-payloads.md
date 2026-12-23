# ADR-0321 — Projections own publication and govern Run payloads

## Status

Accepted

## Context

The Knowledge and Memory review exposed separate paths for legacy Knowledge
Sources and Projection definitions. Projection output is also present in the
Flow Runs used to produce it, where reading a Run alone does not establish
access to the input evidence.

## Decision

Use one Projection resource, one management API and one Console resource
family. Remove the former Knowledge Source resource and its routes. Bootstrap
profiles and Pack authoring declare Projections directly. Each publication into
a Store resolves the exact Projection producer and obeys the reservation and
exclusion rules in [ADR-0313](0313-store-producers-govern-context-freshness.md).

Record the owning Projection Run when Core creates a Flow Run that handles its
payload. Child Runs inherit the owner. Use the same evidence for detail,
collections, input requests and event history. If the reader can no longer use
the retained inputs, continue to present the Run's identifier, status, times
and progress with protected payloads removed. Shared live events carry
metadata for these Runs. Authorized readers retrieve details under their own
current authority.

## Consequences

Existing development manifests that declare the removed kind must be
re-authored. The durable Flow Run can still be inspected when access to its
payload changes.
