# ADR-0318 — Knowledge Tool calls prepare bound Data Sources

## Status

Accepted

## Context

An Agent can receive a valid Knowledge Tool before its bound Data Source has
published anything. A standalone retained Query tool only reads published data
under [ADR-0227](0227-data-source-document-tools-select-latest-or-exact-acquisitions.md).
Preparing mandatory context at invocation start would acquire even for turns that
never call the Tool. [ADR-0313](0313-store-producers-govern-context-freshness.md)
defines that separate preparation path.

## Decision

Core admits an exact Data Source revision for eligible Knowledge Tools. In the
acquisition stream's own execution scope, the Tool invokes an acquisition only
when a usable retained result is missing or stale. Source lifetime and configured
producer freshness and on-demand permission apply. An authorized equivalent
invocation can observe work already in progress. Existing direct acquisitions,
standalone Query publications, exact historical selections and cursor reads keep
their existing execution contracts. A shared consumer can read retained data from
an authorized ancestor stream. Acquisition in that stream requires its own
execution authority.

After Tool authorization and input validation, use the existing deferred dispatch
to free the Worker while the acquisition Flow runs. The acquisition uses the
Data Source's saved parameters, verified initiator, current permissions and a
call-specific idempotency key. A failed acquisition or timeout produces a bounded
Tool error for the model. The ordered deferred Tool batch and its replay guarantees
remain authoritative.

Record the acquisition and Flow Run identifiers on the originating Tool attempt
as soon as the acquisition is accepted. The causal link remains available when
the acquisition or a later part of the call fails.

## Consequences

- The first eligible Nantes Knowledge Tool call can acquire its bound Data Source.
  The profile's configured Store producer policy governs subsequent refreshes.
- Agent runs with these Tools require Worker support for deferred execution.
  Flow orchestration uses the existing supported deferred sequential material.
- Admission, preview and bootstrap are free of these acquisition effects. The
  acquisition starts when execution reaches the Tool call.
