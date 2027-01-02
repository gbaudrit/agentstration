# ADR-0366 — Governed Tools declare opaque continuations

## Status

Proposed in [#3078](https://github.com/gbaudrit/agentstration/issues/3078).
This evolves [ADR-0319](0319-core-shortens-knowledge-query-continuations.md).

## Context

Knowledge Agent Tools already use short handles for large provider cursors.
The Core owns governed Immediate and Deferred Tool dispatch. AWP workers
persist the model's calls in protected checkpoints and resume with the
Core's protected results. Repeating a call after an uncertain outcome
requires evidence about the exact operation and selection.

## Decision

An immutable ToolDefinition publication may declare a versioned continuation.
Version 1 identifies an input string and a result string through JSON
Pointers over named object properties. The contract declares either a result
expiry field or a maximum lifetime for cursors whose provider guarantees that
lifetime. Publication validates the pointers against the effective public
schemas, including the caller-facing projection of a relay. Core rehydrates
the descriptor from the exact published Tool during admission. Publication
controls opt-in and Core controls replay safety. Relays
can expose native operations and MCP or AEP sources under the same published
contract. Flow and collection traversal keep their own contracts.

Core resolves handles before the Tool pipeline and replaces only the declared
result field after it returns. Current Tool and target authorization still
applies on the actual invocation. Each mapping belongs to the exact execution
scope, Run, Tenant, Workspace, principal, logical consumer, Agent revision,
participant, durable assignment and execution occurrence, physical Flow
step and Tool/provider publication. AWP can open a new Turn on resumption. For a
generic continuation the other arguments must equal those that produced the
cursor. Knowledge preserves its supported wrappers and uses its protected
Query cursor to bind the original selection. Existing Knowledge handles
remain readable under their original isolation and expiry rules.

Core uses the existing Data Protection key ring and Runtime execution state
store. It commits an immutable, protected mapping before exposing its handle.
The 24-character handle contains a random component and a slot within a
bounded Run partition. Slot creation uses the same atomic insert on SQLite
and PostgreSQL. Expired and unreferenced slots remain reserved until existing
Run cleanup. A duplicate dispatch can produce a second handle without
invalidating the first. A full partition, unavailable state or expired
continuation fails explicitly. Transient runs use a bounded in-process
cache and can use Immediate Tools.

Deferred result publication uses the existing assignment and attempt fences.
Only authority-owned replay verification can permit recovery of an uncertain
attempt. An admitted exact Knowledge Snapshot Query continuation can be
replayed if Core can still resolve the handle and the normal invocation
reauthorizes and reads that same selection. Replays always resolve the
original cursor with its original expiry. Replay authorization is reserved
for authority-owned verification.

Keep raw Tool argument/result diagnostics distinct from the Core result
after transformation and the Tool messages captured at the model client
boundary. All captures use the existing bounded retention and authorization
policies. Provider token accounting and raw result size estimates represent
different measurements.

## Consequences

The standalone Data Source Query API and MCP contract keep provider cursors.
The AWP Immediate Tool request can carry an optional model call identity
for correlation with the actual model messages. The authority continues to
use the physical call and invocation identifiers to govern execution.
The Core supports continuations wherever its governed Agent Tool gateway is used. A new
Deferred execution path can share that gateway when its checkpoint and
assignment lifecycle are supported.
