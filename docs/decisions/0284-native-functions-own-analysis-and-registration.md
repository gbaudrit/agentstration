# ADR-0284: Native functions own analysis and builtin registration

## Status

Proposed

## Context

The maintainer requested that the function and Flow core contain no rules selected
by concrete native function identities. The implementation of #1373 and PR #1453
already dispatches execution through INativeTransformationFunction, but sequence
analysis, compilation, XML declaration exposure, preview eligibility and catalog
provisioning still know particular implementations. This decision refines the
implementation placement described by ADR-0260, ADR-0281 and ADR-0283 without
rewriting their historical decisions or changing published resource contracts.

## Decision

Keep the existing Functions.Builtins project and consolidate native algorithms,
contract derivation, XML mapping format validation and standard catalog metadata
there. Provide AddBuiltinTransformationFunctions as an idempotent DI extension.
Retain existing singleton lifetimes, IDs, versions, invocation descriptors and
native descriptor digests. The generic registry remains registered by the host.
Builtin implementations may consume the existing Artifact use-case and durable
content contracts through constructor injection; they must not reference
Infrastructure. The original governed content reader and operational scope checks
move with the implementations, rather than introducing another storage adapter.

Consolidate INativeTransformationFunction, its descriptor, capabilities and neutral
analysis DTOs in Functions.Contracts, which already consumes Schema contracts.
Functions.Abstractions retains schema-independent helpers. This avoids a reverse
reference from the lightweight package to the richer contracts. The invocation
context exposes host-owned identity and accepted Schema snapshots through its
interface; the implementation and AsyncLocal lifetime remain in Functions.

Every implementation may analyze declared input contracts and authored configuration
without executing content, accessing a sample, resolving resources or performing
I/O. Static functions have a conservative declared-output analysis. Dynamic functions
own their property/collection choices, normalized binding proposals, output contract,
compatibility diagnostics and exact derivation evidence. Generic content-carrier
inspection and identity hashing remain shared; property projection and collection
expansion algorithms do not remain in the core. UI configuration reducers belong
to the shared Designer editor assembly, not to the Flow domain.

The host resolves authorized exact function references, analyzes configuration,
accepts proposed bindings through the existing SchemaBinding resolver and analyzes
again against accepted snapshots. The configuration must be stable after binding
acceptance. The host retains configuration validation, payload/count bounds,
compatibility composition, disabled-step pass-through and immutable publication.
Functions and Flow core reference no builtin implementation assembly or identifiers.

Preview requires an explicit registered capability instead of an ID/version
allowlist. New native implementations default to unsupported preview. Existing
linear-Flow structural restrictions, resource authorization, shared deadlines,
intermediate budgets and prohibition of preview publication remain unchanged.
Declaration-capable engines publish format and validator requirements as metadata;
the host still resolves and validates exact dependencies for owner and consumer.
Only the implementation prepares its native rule arguments and translates its
format-specific validation diagnostics. No concrete XML engine is selected by core.

## Consequences

- No database migration, reseed or rewrite of immutable versions. Existing descriptor
  and resource hashes are preserved; prototype native C# integrations must update
  their namespace/reference to Functions.Contracts and recompile.
- Existing Source, Knowledge and Designer transport properties remain compatible;
  legacy derivation receipt fields continue to carry their original evidence.
- A new compiled function can provide dynamic analysis without modifying the core.
  Tests exercise a previously unknown identity in both Source and graph analysis,
  DI idempotence, default-denied preview and dependency/source architecture guards.
- Analysis and execution remain in the same trusted process. This decision does not
  add custom DLL loading, scripts, process isolation or an arbitrary Flow preview.
- UX remains the existing journey; child #1374 stays gated on explicit implemented-UX
  validation and merge. Existing browser regression and RSS implementation smoke
  remain required.
