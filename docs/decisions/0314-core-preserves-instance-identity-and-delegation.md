# ADR-0314 — Core preserves instance identity and delegation

## Status

Accepted

On 2026-12-14 the maintainer settled the V1 scope of
[ADR-0310](0310-initiators-isolate-knowledge-and-store-instances.md) for
[#1570](https://github.com/gbaudrit/agentstration/issues/1570). This record
supersedes its assumption that Workers need only bound references. It
extends [ADR-0070](0070-personal-access-tokens-are-revocable-workspace-delegations.md)
to new protected accesses and result delivery after suspension.

## Context

Two installations can use the same provider. One KnowledgeInstance can serve
several Agents for a single user. One invocation can resume on another Worker
after a protected refresh waits for approval. The original launch, the
installation, the Agent's private resources and the current authority must
remain distinguishable across these boundaries.

## Decision

### Persist one installation namespace

Management initializes one immutable `InstallationUid` as installation
metadata. Concurrent starters must converge on the committed value before
resolution or recovery. Keep it independent of the system Tenant, Workspace,
host and startup lease. Both Store and KnowledgeInstance keys use it.
Block dependent operations on existing state with missing or conflicting
evidence. Never regenerate the value silently.

A restart or restoration of the same installation retains the UID. An
independent clone needs a distinct UID and isolated provider bindings before
use. A database copy alone cannot distinguish these intentions. Start
independent development and test installations empty and reseed. This
decision introduces no data migration or automatic provider cleanup.

### Share Knowledge and isolate private Stores

V1 supports only `Shared` KnowledgeInstances. Sharing allows one or more
authorized Agents to use a common binding. Each participant still needs
permission. The binding can isolate Knowledge by initiator or occurrence.
Reject a private Knowledge request before allocation without widening it.

An Agent's private memory uses a private Store, directly or alongside its
Agent–Knowledge binding. Its stable Agent UID and binding identify the
private owner. Other Agents gain no rights to it through Knowledge.
The [matrix](../contributing/knowledge-memory-initiators.md#complete-instantiation-matrix)
therefore has 15 Knowledge and 30 Store combinations. Each visibility
has five lifetime and scope choices and three isolation modes.

### Send verified origin over versioned AWP in V1

Introduce a new AWP version in
[#1588](https://github.com/gbaudrit/agentstration/issues/1588) for the first
release of this feature. Direct Agent and Flow execution material must carry
the typed `InitiatorIdentity` and `InitiatorRun` verified by Core. Negotiate
protocol support and compatible execution material independently as in
[ADR-0168](0168-runtime-execution-is-placed-on-independent-awp-workers.md).
Only eligible Workers may claim or resume these assignments. Never drop
origin to permit an older Worker to take the work.

Bind the pair to the protected admission evidence and immutable material
digest. Recover both values unchanged across authorized children, retries,
approval waits and Worker replacement. Reject missing, altered or conflicting
evidence. Workers receive only the scoped identity coordinates needed by the
contract. Keep them out of prompts, public Tool inputs, ordinary logs and
extension arguments. No PAT secret or provider locator travels with them.

Core remains authoritative. Verify assignment ownership, lineage, participant,
exact exposure, operation and target against the protected record at dispatch
and recovery. A Worker cannot choose the partition, replace the origin or
grant access. Preserve [Tool exposure identity](0312-agents-bind-tool-exposures-at-admission.md)
and [preparation progress](0313-store-producers-govern-context-freshness.md)
independently of the Worker.

### Revalidate delegated authority

For a personal access token (PAT), retain a protected reference to the
delegation and the admitted permission ceiling. Never retain the bearer
secret. For each new protected read, effect or release of retained data,
including on resume, require a valid delegation and intersect its admitted
limits with current token permissions, principal permissions, Workspace,
resource and operation grants. An approver or retry actor cannot supply
replacement rights.

Expiry or revocation blocks further protected access and result delivery
under that delegation. Preserve the outcome of an effect already executed.
For example, if a refresh committed before revocation, do not repeat or undo
it. Withhold its result from the resumed invocation.

## Consequences

- #1575 and #1582 must prove namespace stability in both Management stores.
  #1581 and #1587 enforce the visibility boundary. #1593 reseeds fresh
  installations with their own identities.
- #1588 must demonstrate negotiation, round trips, integrity and revocation
  on actual AWP assignments. #1589 and #1594 must cover a Worker change
  while waiting for approval, including refusal to release retained data.
- Review the exact version identifiers, wire layout, internal type locations,
  uniqueness representation and admission receipts against the
  [baseline](../contributing/knowledge-memory-initiators.md#technical-choices-for-maintainer-review)
  before changing Runtime. No new identity service or generic machine
  authentication surface is required.
