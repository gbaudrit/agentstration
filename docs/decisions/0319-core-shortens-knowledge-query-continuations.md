# ADR-0319 — Core shortens Knowledge Query continuations for models

## Status

Accepted

## Context

Published Data Source Queries use protected cursors to retain the selected
publication and query across pages. A Knowledge Tool can return this protected
state to the model as several thousand characters.

## Decision

Core marks exposed Knowledge Data Source Queries during Tool admission. At the
governed Tool boundary, it replaces the returned `nextCursor` with a random
24-character handle. The model passes the handle in `request.cursor` of the same
Tool. Core resolves it before executing the published Query, which still checks
current authorization and uses the original cursor to select the same page.

The existing Runtime execution state store holds the protected cursor for durable
runs. Each immutable entry belongs to an exact execution scope and run and is
bound to the Workspace, Tenant, principal, logical consumer, agent participant,
Flow step and exact exposed Tool. Entries expire with the original cursor and
follow the run's state retention. Transient executions keep handles in a bounded
in-memory cache in Core. A missing, expired or out-of-scope handle fails before
the Query runs.

## Consequences

- The model can ask for more results without carrying the internal cursor in its
  conversation. A retried call can reuse its handle for the same page.
- The standalone Data Source Query API and MCP contract continue to use protected
  cursors as specified by [ADR-0227](0227-data-source-document-tools-select-latest-or-exact-acquisitions.md).
