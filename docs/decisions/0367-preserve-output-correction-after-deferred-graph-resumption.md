# ADR-0367 — Preserve output correction after deferred Graph resumption

## Status

Proposed for [#3047](https://github.com/gbaudrit/agentstration/issues/3047).

## Context

[ADR-0366](0366-graph-flows-resume-at-the-suspended-step.md) resumes a suspended Agent at its original Graph step. ADR-0328 can
correct an invalid final response using the existing Agent session. The two
paths currently exclude each other. Simply admitting both would allow the
deferred path to return without reviewing the candidate.

## Decision

Use execution material 1.10 for an admitted Deferred root Graph that has an
Agent step with one output contract correction rule. Keep material 1.9 for
other Deferred Graphs and preserve material 1.8 for immediate-only output
correction. Tool call count constraints remain outside the combined path.
The worker and packaging catalogue both advertise the new capability.

For both immediate and Deferred Graphs, the Runtime owns the output repair
instruction and includes the public contract diagnostic. This supersedes
the optional author guidance for `outputContract` in ADR-0328. A single
instruction keeps the session and Tool restrictions consistent across
Console, API and YAML definitions. An omitted `retries` allows four repairs
after the initial response. Explicit values from zero to ten take precedence.
The separate `toolCalls` rule retains its own guidance and budget.

Use the existing Deferred checkpoint until the model has consumed every
settled Tool result and produced a final candidate. Validate that candidate
through the existing scoped constraint ledger. Save the protected Agent
session with the assignment before committing the review decision and retry
accounting. The ledger records a reference rather than the session payload.
A replacement worker restores the decision and revalidates current access
before restoring its protected state. The assignment clears the session
when the step advances or execution ends, including timeout. Only the normal
Agent phase may suspend for a Tool batch. Assignment persistence enforces
that boundary, and the model receives no Tool declarations during correction.

Allow reassignment at a pinned output correction step. Completed Graph
transitions, settled Deferred results, recorded model replies and the
existing constraint dispatch ledger retain their original identities.
Resume the last review if it has committed. If the review has yet to commit,
reuse the recorded model response and Tool outcomes. An unresolved
immediate dispatch never grants a replacement worker another attempt.
Preserve existing cancellation, expiry, authorization and payload bounds.
Return a terminal step error if output correction exhausts its budget.
The authority binds a successful step to the accepted output. It verifies
the published path and mapped arguments before permitting a downstream
Deferred Graph Tool effect.

## Verification

Exercise a Deferred Knowledge query and a separate published Deferred Tool.
Verify valid first output, an invalid candidate followed by correction,
exhausted or disabled correction, and Worker replacement before and after the
durable correction decision. Count Tool dispatch and notification effects.
Verify that the old material does not acquire the combined assignment and
that Tool count constraints still reject admission. No real notification or
data-source access is needed.
