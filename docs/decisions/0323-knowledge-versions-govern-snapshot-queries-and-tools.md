# ADR-0323 — Knowledge versions govern Snapshot Queries and Tools

## Status

Accepted

The maintainer settled the version, access and lifecycle choices for
[#1991](https://github.com/gbaudrit/agentstration/issues/1991).
Implementation and verification remain open in that Task.

## Context

An analyst needs to reproduce a report with `SearchArticles`. The report used
the news contribution of Snapshot S1. S1 also contains alerts with the same
record shape. Since then, the Projection has published S2 and the Query
author has added an optional sort. A publication ID alone cannot prove which
member the report used. A matching schema cannot prove that the Query still
means the same thing.

Three choices have different lifetimes. The Knowledge publisher defines a
coherent contract. A consumer chooses how to adopt it. Each read selects
particular evidence under that contract.

## Decision

### Publish a coherent contract

For Queries exposed through Knowledge, publish one immutable
`MAJOR.MINOR.PATCH` version of the Knowledge, its Query contracts and its
logical Tool set. An immutable manifest identifies the Knowledge, units,
field and operation contracts, exact Query and Tool revisions, schemas,
selection policies and digests. Validate the complete publication before
making it visible as one unit. Unchanged components may reuse immutable
revisions. Never resolve a component independently to its latest revision.
Keep the portable contract logical. The local reviewed binding supplies the
exact provider mapping and target. Neither belongs in a portable unit.

| Change | Publication rule |
| --- | --- |
| Field removal, incompatible type or meaning, incompatible operation or removed Tool | Publish a new major and its own logical Tool set. Keep the previous set usable under its own lifecycle. |
| Compatible optional filter or sort on an authorized field, compatible additional Query or Tool | Publish a minor. New operations still require selection and approval. |
| Correction preserving observable contracts, defaults, semantics and authority | Publish a patch if a component revision changes. |
| New content under the same contract | Publish a new Snapshot with its own identity. Keep the contract version. |

This version belongs to the Knowledge exposure. Independent Data Source
Queries and relays keep the publication order and reviewed contracts of
[ADR-0228](0228-data-source-queries-evolve-independently-from-tool-exposures.md)
and [ADR-0298](0298-governed-query-tools-bind-a-reviewed-result-contract.md).
Existing acquisition and direct publication calls keep their semantics.
The logical set uses [ADR-0312](0312-agents-bind-tool-exposures-at-admission.md)
exposures. It requires no per-instance ToolDefinition or ToolSet.

### Bind evidence to its producing contract

The Projection still owns the Snapshot and Store publication under
[ADR-0321](0321-projections-own-publication-and-govern-run-payloads.md).
At production, retain the exact Knowledge identity, version and digest for
the governed evidence together with the scoped Projection, partition,
Snapshot, member, source binding, Artifact, read model and Store publication
receipt. A Projection generation alone cannot establish the Knowledge version.

Require the same scoped Knowledge identity **and the same major**. Within
that major, an older Query must keep reading newer Snapshots and a newer
Query must support older retained Snapshots, subject to current rights and
selection policy. Enforce this invariant at publication. Reject a minor that
needs a field missing from earlier evidence or changes a field's meaning.
Publish a new major for such a break. No compatibility probe can admit a
Snapshot from another major, even with an identical schema. Refuse missing
or unverifiable provenance. Never infer it from today's binding or relabel
historical data on adoption.

Only a structured contribution or Artifact proven to come directly from
**one** bound Data Source qualifies. Exclude derived and multi-source
outputs, even when the caller can read every input. Apply this rule to
the selected member. A direct news contribution remains eligible beside a
derived summary. Other Knowledge read paths keep their own policies.

### Resolve the version before admission

New version-aware bindings propose following a chosen major (`1.x`) by
default. Approval records the consumer's choice, the permitted operations
and field rights, including filter and sort rights. For a new admission
resolve the highest compatible authorized semantic
version in that major under the approved policy. An exact choice (`1.2.0`)
keeps that release. A new major needs explicit adoption. Existing bindings,
published Flows and exact references stay pinned until explicitly changed.

Choosing to follow a major is standing authorization for compatible
adoption within the approved limits. Recheck the exact instance, local
bindings, units, operations, targets and authority before admitting a new
use. Capture the resolved exact version and digest for that admission.
Publishing a release never rewrites an instance or redirects an active
Run. Following a major for one consumer cannot change a different
consumer's adoption on a shared instance. If the exact contract cannot be
bound without redirecting another use, fail the admission. Preserve
the exact adoption required by ADR-0312.

Following consumers receive optional filters and sorts on fields already
authorized for that use automatically. A visible field alone grants no
additional right. Any wider access to fields, data, targets, selection
modes, operations or Tools requires explicit approval. Keep the previous
grant boundary even when schemas match. An exact consumer retains its
original Query surface. Reject a stale or incompatible offer.

### Select the evidence independently

The Query owner declares permitted modes and members. The Tool publisher
may narrow this policy to a bounded logical choice or one fixed target.
The following names describe behavior, independent of wire syntax.

| Selection | Effect |
| --- | --- |
| `Current` | Resolve the authorized current Snapshot and member for this major once. An omitted selector is valid only when this default is allowed and unambiguous. |
| `Exact` | The caller identifies one retained Snapshot and member within the approved scope. |
| `Fixed` | The reviewed Tool fixes one permitted exact selection. The caller cannot supply or override the target. |

Pinning a version does not pin content. Following a major does not grant
historical access. A fixed Tool needs the underlying permission for that
exact read. Verify membership, Store, EntitySet, publication identity and
digest, model and profile before provider access. Reject an ambiguous,
swapped, unavailable or retired target. An empty eligible member returns
an empty result. Never switch members, fall back to another publication,
refresh or reacquire to replace missing evidence.

### Preserve the execution and recheck authority

Keep the exact admitted contract across suspension, retry and restart.
At the first read, bind the resolved selection, publication, read model,
profile, arguments, effective defaults, output contract, exposure and
initiator to that execution. Protect the cursor and continuation under the
common published Query contract. Reuse the same evidence on every page.
Reauthorize before access and delivery, including prepared results, under
[ADR-0320](0320-initiators-isolate-knowledge-and-store-instances.md) and
[ADR-0322](0322-disabled-knowledge-withholds-admitted-results.md). Revocation
stops delivery. Keep physical targets, credentials and provider cursors
out of public Tool contracts and diagnostics.

### Manage each major independently

| State | Supply and read policy |
| --- | --- |
| Active | Allow governed publication of new content, refresh and reads. |
| Historical | Read retained evidence only. Stop feeding this major, including scheduled refresh and reacquisition. |
| Retired | Deny use, including continuation and pending delivery. Preserve evidence according to retention rules. |

On a Historical major, `Current` can only read the retained Snapshot still
designated current for that major, if authorized. Without that designation
or evidence, fail the read. Never promote another retained Snapshot.

Lifecycle changes require an explicit administrative decision. Publishing
2.0.0 leaves 1.x and its Tools in their existing state. Check the state
at publication and use, including work already in flight. Retirement never
implies a purge, a change of Store ownership or a transfer of reservations.

## Consequences

Under 1.0.0, S1/news contains A and B. Page one returns A. A refresh
publishes S2/news containing C and 1.1.0 adds a sort. Page two still returns
B under 1.0.0. A new `1.x` admission can sort S1 under 1.1.0. A consumer
pinned to 1.0.0 can read S2 without the new sort. Neither 2.0.0 nor its
Tools can read S1. Retirement of 1.x blocks the next page of any remaining
1.x read.

Publishers must retain the exact manifests and provenance needed for
supported reads. Operators must distinguish the adoption policy, resolved
version, lifecycle and allowed member choices. Packs and Bootstrap must
preserve these distinctions without copying local evidence or broadening
authority. The [implementation impact assessment](../architecture/implementation/knowledge-query-versioning-impact.md)
identifies the existing contracts and the tests needed before delivery.
