# ADR-0307: System Explorer projects declared external service origins

## Status

Proposed

## Context

The System Explorer workspace in [#1205](https://github.com/gbaudrit/agentstration/pull/1205)
needs to distinguish managed Connected Services from the external HTTP systems
that their saved configuration declares. This is observation of metadata, not
connection discovery or proof of a reachable deployment.

## Decision

The Connected Services contributor may emit an auxiliary external-service node
for a unique literal binding whose exact pinned type publication classifies it
as Standard Text with `uri` or `url` format. Match type UID, owner, namespace,
name, version and schema digest. Ignore opaque options, Secured inputs, Parameter
and Secret references; never resolve a value or invoke a provider.

Only an absolute HTTP(S) origin is emitted. Reject userinfo and omit paths,
queries and fragments. Bound input length and use a deterministic ID derived
from the declaring service UID and input ID. Do not merge identical origins
across owners or claim that a historical generation used the current address.

This auxiliary node retains its declaring service's exact authorization identity;
it is not a new persisted resource kind. Its optional `ExternalService` evidence
contains the sanitized origin and declared input ID. Both strict and progressive
queries require binding inspection of the service and its exact type. The
`declared-external-service` edge identifies the current saved declaration. It
does not enter executable impact or reconciliation closure. Existing observation
limits, context checks and fail-closed invalidation apply unchanged.

The renderer presents this semantic evidence as a neutral browser shape with a
cloud icon and dashed border. Styling remains outside graph contracts. Summary
grouping must keep the auxiliary node separate from its managed service despite
the shared authorization UID. Received JSON exports retain the sanitized evidence.

The Explorer uses the shared collection template for independently searchable,
filterable, paginated Resources and Links inventories over received metadata.
These local totals do not claim global completeness. The graph remains bounded.
Selection opens an adjacent, internally scrollable inspector; narrow screens
use a floating panel. Link endpoints select their corresponding resource preview.

Console composition adapts selected current definitions into the existing neutral
`ConsoleResourcePreview` host. The renderer does not reference family Preview or
Summary components. Exact actor, owner, namespace, UID and saved generation/ETag
remain distinct. Historical or unproven versions and external nodes retain
metadata inspection rather than substituting a current family definition.
Fullscreen uses the common modal with parent-owned selection and list state.

## Consequences

Explicitly typed public HTTP origins become observable to callers authorized to
inspect both declarations. This is a narrow addition to the prior metadata-only
coverage; arbitrary provider endpoints and credentials remain excluded. An
origin may still identify a private host, so Discover alone cannot expose it.
Non-HTTP addresses, dynamic values and untyped URLs remain unknown.

External nodes have no managed-resource commands or invented versions. Their
inspection can select the declaring service. No network availability, deployment,
credential validity or successful execution is inferred. Reusable UX scenarios
remain gated by maintainer validation and merge under [#1201](https://github.com/gbaudrit/agentstration/issues/1201).
