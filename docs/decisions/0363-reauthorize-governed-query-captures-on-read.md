# ADR-0363 — Reauthorize governed Query captures on read

## Status

Accepted for deferred value resolution in milestone 13.

## Context

An Agent or Flow Run can retain a Tool response and the Tool results sent with a
model call. Run access alone can expose a historical copy of a governed Query
result after the reader loses access to its source. The model input comparison
already checks current Query authority as described in
[ADR-0361](0361-runtime-references-and-selective-streaming.md).
[ADR-0281](0281-execution-traces-retain-tool-results-passed-to-model-clients.md)
defines the capture boundary.

## Decision

Require Run and capture access plus current authority on the observed Query
source at each read of a governed Query capture. Record the observed Query page
and governing Tool at execution time. Store only server-owned proof with a raw
capture, protected and bound to its capture identity. For a model call, retain
the exact capture with the existing registry proof associated with each
governed result.

Reauthorize the reader against the existing Tool, Provider, Query and DataSource
checks for the exact publication. A generic Query Tool authorizes the exact
observed Query chosen by the caller. For a Query backed by a standalone Store,
check the original Store publication, model revision and current Store access.
Use the retained bytes for display. A denied, expired or missing proof makes that
result unavailable. Keep permitted parts of a mixed capture and report the partial
result. Return an empty capture when every result is withheld and report only
the disclosed length after filtering. Copy and download request the same
authorized view again.

## Consequences

Revocation affects the next read. An authorized reader can regain access while
the retained content and proof are available. Purge follows capture retention
and Run deletion. A capture without trustworthy provenance cannot disclose a
governed result. Existing records can be read without a storage migration.
