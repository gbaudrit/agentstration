# ADR-0361 — Query verified execution links separately

## Status

Proposed

## Context

The comparison summary embeds the first 50 links. Its shared budget of 64
dependency reads protects inclusive measurement (ADR-0327). A single Flow can
have more than 64 children. Filtering the summary misses verified steps and
cannot produce reliable page counts.

## Decision

Use a separate read-only query for one authorized terminal Run. Reuse the
exact scoped journal reads and attachment checks of ADR-0326 and ADR-0327.
Preserve the 64-read budget for inclusive metrics and the comparison summary.
Only the separate link query can continue the same breadth-first traversal in
additional 64-lookup windows within a request. The traversal still ends at
eight descendant levels or 256 candidate relationships, so a link query can
consume at most four windows. Honor cancellation between lookups. Keep all
state request-local and revalidate access on each page.

Deduplicate by parent, child and relationship kind. Keep a parent step only
when verified attachments agree. Filter before slicing. Only verified links
contribute to counts and choices. Label incomplete observations and withhold
exact counts whenever evidence is incomplete.

## Consequences

Paging large fan-outs can cost more reads than comparing them. The Console
requests links only on expansion, independently of the summary. No persisted
index or cross-request authorization cache is needed. Ordering is stable on
unchanged evidence. Newly available evidence can change later pages. Direct
child measurements never replace inclusive totals.
