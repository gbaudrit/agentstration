# ADR-0364 — Preserve output correction after deferred Graph resumption

## Status

Proposed for [#3047](https://github.com/gbaudrit/agentstration/issues/3047).

## Context

ADR-0363 resumes a suspended Agent at its original Graph step. ADR-0328 can
correct an invalid final response using the existing Agent session. The two
paths currently exclude each other. Simply admitting both would allow the
deferred path to return without reviewing the candidate.

## Decision

Use execution material 1.10 for an admitted Deferred root Graph that has an
Agent step with one output contract correction rule. Keep material 1.9 for
other Deferred Graphs and preserve material 1.8 for immediate-only output
correction. Tool call count constraints remain outside the combined path.
The worker and packaging catalogue both advertise the new capability.

Use the existing Deferred checkpoint until the model has consumed every
settled Tool result and produced a final candidate. Validate that candidate
through the existing scoped constraint ledger. Save the review decision,
protected Agent session and retry accounting before issuing a correction
prompt. A replacement worker restores the decision first. Only the normal
Agent phase may suspend for a Tool batch. The correction phase uses the
existing session and applies a server-side dispatch fence. Expose no Tool
declarations to the model during correction.

Allow reassignment at a pinned output correction step. Completed Graph
transitions, settled Deferred results, recorded model replies and the
existing constraint dispatch ledger retain their original identities.
Resume the last review if it has committed. If the review has yet to commit,
reuse the recorded model response and Tool outcomes. An unresolved
immediate dispatch never grants a replacement worker another attempt.
Preserve existing cancellation, expiry, authorization and payload bounds.
Return a terminal step error if output correction exhausts its budget.
Only an accepted output can take the success transition.

## Verification

Exercise a Deferred Knowledge query and a separate published Deferred Tool.
Verify valid first output, an invalid candidate followed by correction,
exhausted or disabled correction, and Worker replacement before and after the
durable correction decision. Count Tool dispatch and notification effects.
Verify that the old material does not acquire the combined assignment and
that Tool count constraints still reject admission. No real notification or
data-source access is needed.
