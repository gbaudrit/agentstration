# ADR-0361: Runtime references and selective streaming

## Status

Accepted by the maintainer in the architecture review for [#2426](https://github.com/gbaudrit/agentstration/issues/2426).
The decision covers [Run references](https://github.com/gbaudrit/agentstration/issues/1261),
[rule management](https://github.com/gbaudrit/agentstration/issues/2828),
[Bootstrap](https://github.com/gbaudrit/agentstration/issues/2829) and
[model input comparison](https://github.com/gbaudrit/agentstration/issues/2865).
Implementation and qualification are tracked under [#2425](https://github.com/gbaudrit/agentstration/issues/2425).

## Context

An Agent can cite an article or pass its URL to a Tool without seeing the full URL.
A direct Data Source Query, a published Snapshot and a user message can all supply
that value. A string may carry no useful format annotation. Once prepared context
is converted to ordinary chat messages, a processor can no longer reliably tell
a Context Provider excerpt from a user message.

A Run may span parallel branches, deferred Tools, approval waits and retries.
An alias must keep its meaning across those boundaries while access can change.
At delivery, a marker can cross any number of model deltas. Waiting for the entire
response delays ordinary prose. Releasing a partial marker can disclose a handle
or invalidate a structured result before the server can intervene.

## Decision

### Process a copy of the authorized input

The server owns the processing pipeline under
[ADR-0168](0168-runtime-execution-is-placed-on-independent-awp-workers.md).
Server modules register typed processors with stable identifiers, deterministic
order, supported contexts and output capabilities. The Runtime runs each phase
in order, propagates cancellation and passes each result to the next processor.
An empty phase preserves its input. Workers keep generic contracts and validation.

Before every ordinary or streaming model call, including after resumption, assemble
the authorized input and retain typed provenance **before** message conversion.
Cover immediate and deferred Tool results, direct Queries, Knowledge excerpts,
Context Providers, Flow inputs, user messages and retained conversation history.
Prepare a model-facing copy. Preserve the authoritative source, roles, instructions,
call IDs, protocol metadata, JSON keys, non-string types, order and every occurrence.
Escape untrusted marker-like text. Never process an issued handle a second time.

A direct Query works without a Projection. Query fields, transformations, optional
Projection outputs and Tool contracts can carry `x-agentstration.presentation`
on string leaves. Values are `auto` (also the default), `reference` or `value`.
An opaque identifier can request a reference without a recognizable pattern.
Keep the original business schema. Supply an intermediate string schema only
where a handle is eligible. Validate the concrete value against the original
contract at the receiving boundary. See [ADR-0214](0214-effective-data-contracts-follow-flow-invocations.md).

### Resolve policy once per call

Start with replacement **on**, HTTP(S) URL and UUID/GUID detection **on by default**,
and before-replacement capture **off**. This is the first delivery. There is one
initialization path and no legacy policy migration or backfill.

Read a consistent policy revision for the exact invocation scope defined by
[ADR-0180](0180-execution-state-uses-exact-invocation-scope.md). Scope follows the
execution even when the Agent or Model Profile belongs to the Instance.

1. Enforce current access, masks and protected bindings. No presentation choice grants access.
2. The live Instance switch suspends new substitutions at the next call, even in an
   active Run. Preserve saved policies, other processors and previously issued
   handles. Turning it off never expands old handles into plaintext.
3. Apply processor, rule and context decisions from Instance through Tenant to
   Workspace. The first explicit decision locks that dimension for descendants.
   Disabling a rule applies to its immutable ID. A separate detector must still
   honor the field's disclosure restrictions.
4. Where permitted, apply the Agent–Tool binding preference, then the field hint,
   then automatic matching by format or value. A locked decision takes precedence.
5. For overlapping matches, satisfy mandatory coverage first, prefer a covering
   span, then use configured priority and immutable rule ID. A URL containing
   a UUID is replaced once as a whole when both are eligible. Resolve selected
   spans in source order without scanning the replacement text again.

| Ancestor decision | Descendant may enable | Descendant may disable |
| --- | --- | --- |
| Default on | Yes | Yes |
| Default off | Yes | Yes |
| Explicit on | Already on | No |
| Explicit off | No | Already off |

An active rule covers every eligible origin by default. Per origin, inherit,
require or exclude. A rule locked on can still have adjustable implicit contexts.
A required context prevents a blanket disable. An excluded context stays excluded
below its owner. Reject combinations that neutralize an obligation. An ancestor
lock takes effect over saved local choices. Recompute from those choices when
the owner removes the lock. Expose the effective decision, origin and reason.

Bound expression evaluation, input size, work and match counts. A failed optional
match may retain only independently permitted inline content. On an unavailable
policy, incompatible obligations or failed mandatory processing, use a permitted
safe mask where sufficient or stop before transmission. Treat missing authority
as a refusal. Never interpret a policy read failure as the switch being off.

The Console uses the same matcher and policy evaluator for text and JSON.
An isolated test may exercise an inactive or draft rule. Effective simulation
honors the switch, scope, origin and binding. Both use disposable synthetic
handles without creating Runs, calling Tools or models, or retaining samples.

### Initialize the catalog once

Rule IDs are immutable and independent of display names and revisions.
Reserve `builtin.*` and reject shadowing. Keep disabled definitions available
for inspection and isolated tests. Separate the live switch from catalog policy.

During first Instance catalog provisioning, `builtins.defaultEnabled: false`
allows selective opt-in. `builtins.enabled: false` prohibits built-ins, including
future additions. A scoped policy can address one rule by ID. Custom rules remain
independent. Explicit activation and deactivation obey the same inheritance table.

Under the Instance initialization lease, persist a completion decision even
without a profile. Support idempotent retry of interrupted provisioning.
Keep this checkpoint separate from the composition history in
[ADR-0310](0310-startup-bootstrap-remembers-completed-compositions.md).
A new composition, restart or manual application never restores initial authority.

On demand, allow compatible additions and targeted decisions on optional rules.
Reject initial-only directives, conflicting IDs, attempts to undo imposed choices
and forced replacement of existing settings. Authorize the exact target at
preview and again at write time. Include the effective policy revision in plan
validation. Require a new preview after relevant changes and report partial
outcomes faithfully.

### Keep authority in a Run registry

Use one bounded server-owned registry per exact execution scope and standalone
Agent Run or root Flow Run. Branches share identities, never grants. Carry
authorized evidence across retries and child execution within that authority.
An independent Run cannot resolve a copied alias.

| Handle | Registry evidence and allowed use |
| --- | --- |
| `[[d:17/url]]` | Exact acquisition or Snapshot, immutable publication, member, document, revision and granted field. Never retarget to a newer publication. |
| `[[v:18]]` | Origin, location and protected Run-local value or authorized recoverable pointer for a non-document string or fragment. |
| `[[p:alias]]` | Approved Parameter binding, resolved with its declared type at Tool invocation only. |
| `[[s:alias]]` | Symbolic Secret binding, resolved only through the protected adapter at invocation. |

Register the same immutable identity atomically and reuse its alias on retry.
For example, the server can qualify a trusted `[[d:/NOM_1]]` from an authorized
excerpt as `[[d:17/NOM_1]]`. An untrusted literal cannot create this grant.
Equal text from unrelated evidence does not establish identity. Keep every
occurrence. Content deduplication is outside this decision.

Use existing Runtime persistence with SQLite as the standalone default and
equivalent PostgreSQL behavior. Keep protected non-document values only through
authorized pauses, resumption, finalization and the bounded retry window.
Purge on expiry or Run deletion. Transient payloads stay in bounded memory
as in [ADR-0212](0212-source-content-lifecycle-and-ephemeral-handoff.md).
Loss or expiry produces explicit unavailability without reacquisition or replay.

Expose bounded batch operations through a typed server-side HTTP client at a
configured internal origin. Use `POST /api/internal/runtime/v1/references/register`
and `POST /api/internal/runtime/v1/references/resolve` on the existing server.
Authenticate technical callers, enforce execution authority per operation, and
keep the routes off public ingress and public OpenAPI. Apply deadlines, cancellation,
idempotent retries and safe Problem Details. Suppress request and response bodies
even with Development diagnostics enabled under
[ADR-0231](0231-http-categories-enable-both-bodies.md).

Registration checks the active assignment, attempt and lease. After the Worker
releases its lease, only the server can finalize the accepted result idempotently.
Recheck cancellation, deadline and current rights before each effect or disclosure.
A stale attempt cannot publish. Reuse an accepted result without reinvoking a
Tool, consistent with [ADR-0307](0307-durable-tool-dispatch-preserves-run-authority.md).

### Resolve at the authorized destination

For a Tool, check the exact consumer, declared input path, accepted type and
destination policy before execution, including retries. Resolve only permitted
arguments and validate the complete business input. An alias never authorizes
a network destination. Keep Parameters and Secrets out of output resolution
under [ADR-0203](0203-durable-flow-inputs-retain-live-secret-references.md).

For documents, use the authorized read path for the exact acquisition or
Snapshot. Keep structured Queries restricted to eligible direct members.
Use authorized native text or regex reads for derived excerpts. Qualify only
trusted document-relative markers such as `[[d:/NOM_1]]`, preserving excerpt
ranges. Publish protected mappings atomically with the Snapshot. Keep previous
publications active on failure and retire their mappings with them. Recheck
disclosure rights for each recipient. Mask by default. See
[ADR-0224](0224-structured-snapshots-pin-immutable-document-publications.md),
[ADR-0321](0321-projections-own-publication-and-govern-run-payloads.md),
[ADR-0323](0323-knowledge-versions-govern-snapshot-queries-and-tools.md),
[ADR-0324](0324-snapshot-discovery-and-current-reads.md) and
[ADR-0331](0331-knowledge-collection-reads-retain-the-exact-acquisition.md).

### Stream according to the output contract

Choose the most restrictive requirement of the contract and every active output
processor before the first public delta. Keep that delivery mode for the response,
including after resumption. A switch change cannot make earlier handles disappear.

| Capability | Delivery behavior |
| --- | --- |
| `Streaming` | Forward safe deltas immediately when no processor or contract needs lookahead. |
| `BufferedStreaming` | For free text and Markdown, emit safe prefixes immediately. Retain the shortest suffix that could begin a marker, then the candidate through its closing delimiter. |
| `FullResponse` | For structured JSON, a global business constraint or any processor requiring the complete result, hold the bounded response, resolve authorized fields in batches and validate before releasing content. |

The reference resolver requires at least `BufferedStreaming` wherever handles
may occur. Apply the decision on the server before publishing Agent `ResponseDelta`
or Flow `StepOutputDelta` events. Preserve safe progress events in every mode.

For example, consider three consecutive chunks in a free-text answer.

| Chunk received | Safe output now | Pending |
| --- | --- | --- |
| `Read [` | `Read ` | `[` |
| `[d:17/` | None | `[[d:17/` |
| `url]] today` | The authorized URL followed by ` today` | None |

Release a disproved prefix as literal text. Honor escaping across chunk boundaries.
Once a reserved marker is recognized, never emit its raw or partial form.
Resolve completed markers in order, batching available lookups when useful.
Apply backpressure while a preceding value is pending. Reuse an exact read only
under current grants. Emit inserted values literally, without recursive resolution.
Check the recipient before disclosure. Shared history and event stores retain
only permitted symbolic or masked evidence.

Bound pending bytes, wait time and total output. Unknown, unauthorized, revoked,
expired, overlong or unfinished reserved markers produce a permitted mask or a
controlled failure. On cancellation drop pending content. A late failure cannot
retract a safe prefix already delivered. End the stream as incomplete and never
record success. Validate the final result before terminal success on both Agent
and root Flow paths. A retry must not duplicate a released prefix.

### Inspect the actual call

Offer an independent, default-off **Retain input before reference replacement**
choice on Agent, published Flow and draft Flow execution. It cannot broaden
prompt, Tool argument or response retention. Respect child restrictions, transient
Runs, secret-input Flows, excluded prepared context and protected fragments.

Keep the raw Tool response distinct from the assembled input immediately before
replacement and the permitted content actually passed to `IChatClient`. Correlate
the two snapshots by scope, Run, model call and physical attempt. Use the same
boundary for streaming and ordinary calls. Mark partial, truncated, interrupted,
unsent and unavailable evidence explicitly. Never reconstruct a missing side from
current rules or infer that an unobserved field was unchanged.

Causality, Activity, execution logs and Tokens link to one authorized on-demand
comparison. Keep only safe metadata in events and diagnostics. Reauthorize bounded
reads, send `Cache-Control: no-store` and purge captures with the Run. Capture
failure must not replay the model call. Follow
[ADR-0059](0059-tool-arguments-require-explicit-bounded-retention.md),
[ADR-0108](0108-flow-run-causality-is-a-read-model.md) and
[ADR-0281](0281-execution-traces-retain-tool-results-passed-to-model-clients.md).

## Consequences

- A direct Query can return the same URL twice. Both occurrences keep their
  positions and may use the same document alias. A permitted downstream Tool
  receives the exact original. A later recipient whose access was revoked
  receives a mask or a safe failure, even if the Tool previously succeeded.
- A client ID in a message can become `[[v:18]]` without a schema hint. Suspending
  issuance on the next turn preserves this handle. An authorized lookup Tool
  receives the ID in its declared argument. A recipient with current access
  sees the original ID. A different Run or an unapproved argument cannot use
  the handle, even if the lookup succeeded.
- Ordinary prose stays responsive. A decision about a marker can delay subsequent
  text. A structured response pays the latency and memory cost of validation.
  Tests must split markers and escapes at every boundary, exercise revocation,
  cancellation and restart, and verify both consumer events and retained evidence.
- The internal HTTP contract adds failure and latency boundaries. Bounded batches
  and idempotent finalization are required. No separately deployed service is needed.
