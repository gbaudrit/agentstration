# ADR-0323 — Project direct execution metrics from durable evidence

## Status

Accepted

## Context

Agent Runs and Flow Runs record model observations and aggregate counters at different granularities. A failed Agent Turn can have durable model calls before its end diagnostic. A repeated Flow step can have observations from several physical executions and an aggregate from only the latest execution.

## Decision

- Keep Runtime and Flow journals and execution state authoritative. Compose the direct metrics reader over exact scoped reads and validate the caller's Run read permission before loading evidence. Limit journal reads and report partial coverage when evidence is truncated or the Run version changes.
- Count distinct durable model-call IDs. Correlate them to the Turn attempt or physical Flow step where available. Retain the three provider counters independently. The metrics include the number of observed calls and the number reporting each field.
- Fold disjoint units of execution. A legacy Turn or step aggregate may supply an absent field for the same unit or a separate unit with no overlapping call evidence. Prefer detailed measurements when complete. Report partial coverage when legacy identifiers leave the overlap ambiguous. Classify proven no-model work as zero and preserve unavailable values as null.
- Use the same direct accounting rules to populate the existing Agent status summary, reading the exact scoped model observations in the assignment state transition. Preserve the existing status counter types and the Flow summary's logical step counts for existing clients.
- Project Tool attempts and estimates separately. Return execution identity and measurement metadata without captured prompts, documents or Tool payloads.

## Consequences

Physical model-call coverage can differ from provider token coverage. A terminal execution can have partial metrics. Existing history is read as recorded. The next increment can traverse independently authorized execution relationships and compose inclusive metrics from these direct contributions.
