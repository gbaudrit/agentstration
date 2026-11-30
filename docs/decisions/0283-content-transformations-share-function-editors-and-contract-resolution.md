# ADR-0283: Content transformations share function editors and contract resolution

## Status

Proposed

## Context

The maintainer clarified [#1373](https://github.com/gbaudrit/agentstration/issues/1373)
after implementation PR #1375: a Data Source function sequence is a shortcut for
creating a reusable transformation Flow. The Designer must offer the same guided
function configuration. The acquired RSS response supplies a string; RSS is its
content contract, not another XML conversion engine. The unreleased transformation
Flow template can change. An invocation envelope is not the content contract.

## Decision

Initialize new transformation Flows with the declared content input directly.
Mark these authored graphs as content transformations so business properties named
`value` and `parameters` cannot accidentally select an invocation protocol.
Function configuration belongs to each authored Transform node, outside the Flow
input data. The server compiler adapts that data and static configuration to the
existing native function invocation. It emits the same governed function steps
used by Source composition. Strip the authoring marker before executable hashing;
no new Worker message or Storage publication protocol is introduced. Existing
general Flow composition behavior is preserved, without generating new enveloped
transformation templates or rewriting immutable publications.

Extract declared sequence analysis into the application-owned SourceSequenceAnalyzer.
Source shortcuts and Flow graph analysis both reuse it. The graph service resolves
unique upstream declarations, exact bindings and function configuration; it carries
unknown or ambiguous inputs explicitly. Publication repeats this resolution and
rejects invalid configuration, incompatibility and stale derivation evidence.
Keep exact derived output snapshots in the existing published Schema snapshot map,
including Artifact content contracts. Neither observations nor sample values become
schema authority. Bound authoring graphs and propagate cancellation to resolution.

Use one Razor editor per native function: XmlToJsonEditor, JsonSelectEditor,
JsonExplodeEditor, JsonProjectEditor, CollectionFilterEditor,
CollectionDistinctEditor and ArtifactExplodeEditor. Shared controls and content
contract viewers are composed by those editors and used in Source cards and the
Designer inspector. XML conversion continues to use the existing generic
xml.to_json engine and exact transformation Schema declaration. RSS remains a
published XSD/JSON mapping choice; no RSS-specific component or conversion engine
is added. Keep business resolution and execution outside Razor components.

Present the input/output contracts of the content. Record and Artifact carriers
remain executable contracts internally; inspection projects their declared content
shape without modifying stored snapshots or losing provenance. Literal business
properties are preserved. The conversion engine retains the exact XML input and
JSON output validation declared by its transformation Schema.

Preview may flatten an exact authorized transformation Flow only when its graph is
a bounded linear chain of content-function nodes with identity data connections.
Reuse the existing permitted native engines, exact resource/function permissions,
shared deadline and cumulative intermediate-value budget. Do not invoke the Flow
runtime or execute arbitrary Tools, Agents, branches, nested Flows or side effects
through preview. Production still uses normal governed Flow execution and the
existing protected publication pipeline. Preview never calls acquisition again,
publishes results or changes freshness or Snapshot activation.

## Consequences

- No relational migration or automatic reset. Recreate or deliberately edit
  unreleased prototype transformation Flows with the new direct content signature;
  existing immutable versions are not mutated.
- A foreign logical context cannot request graph analysis on behalf of another
  consumer. Function and Schema resolution retain their existing use checks.
- The operation content-contract panel uses the shared non-collapsible form section.
  Acquisition rows show Artifact counts and on-demand inspection instead of an
  unbounded list of identifiers.
- Tests cover shared guided editing, raw string Flow input, reserved-looking business
  field names, exact derived contracts, the preview boundary and RSS conversion
  through a reusable Flow into independent structured Storage Artifacts.
- The extended reusable journey remains in native child #1374, blocked until explicit
  implemented-UX approval and merge. Existing regression and offline lanes and
  desktop/mobile implementation smoke remain required.
