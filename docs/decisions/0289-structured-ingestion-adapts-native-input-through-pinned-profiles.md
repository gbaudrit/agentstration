# ADR-0289: Structured ingestion adapts native input through pinned profiles

## Status

Accepted

## Context

[#1459](https://github.com/gbaudrit/agentstration/issues/1459) and [#1460](https://github.com/gbaudrit/agentstration/issues/1460) deliver model-driven structured ingestion. RSS arrives as native XML, while authors select structure using a declared logical JSON Schema. [ADR-0260](0260-transformation-schemas-have-explicit-function-exposure.md) provides reusable conversion declarations and explicit Transformation Function exposure. [ADR-0261](0261-acquisition-text-content-is-selected-at-admission.md) distinguishes acquired native content from its transport envelope. Neither requires ordinary ingestion to expose a conversion as an authored workflow step.

## Decision

The structured ingestion boundary accepts authorized native content. It applies the declared technical-to-logical adaptation and passes the resulting logical data through the structural mapping to materialize the adopted DataSpace model. Acquisition preserves the native representation and its provenance. Authoring starts from the declared logical source schema and supports either proposing a model for a new DataSpace or mapping to the exact model already adopted by an existing DataSpace. A proposed change to an existing model requires separate explicit adoption.

Keep the technical representation (such as media type, encoding and transfer mode), logical source contract, adaptation profile, structural mapping, and target model independently identified. Where conversion is required, resolve and pin its declaration, version, digest and effective engine or profile revision at design time. Admission verifies those pins and the allowed capabilities. Execution and recovery use the accepted evidence across inline, progressive and authorized reference input modes. Missing or incompatible profiles produce bounded refusals. Receipt evidence links the original input to the adaptation, logical validation and materialization evidence.

Reuse the bounded XML/XSD and declarative XML-to-JSON mechanisms, including their operator limits and cancellation behavior from [ADR-0262](0262-xml-processing-uses-operator-content-settings.md). The RSS case is a configured fixture exercising that standard path. Providers may consume validated logical input through a shared adapter boundary. Each provider can declare the combinations it actually supports. Generic ASC contracts are independent of EDM and physical storage. Explicit business transformations remain available.

[#1459](https://github.com/gbaudrit/agentstration/issues/1459) owns the implementation decision on adapter placement and invocation. It must compare reuse at the shared ingestion boundary with existing governed extension or hosted execution paths. Preserve authorized access, size and parsing limits, cancellation, recovery and atomic publication regardless of placement.

## Consequences

The RSS authoring journey requires neither a manually configured XML-to-JSON Transformation Function nor collection projection or explosion steps. Conversion, selection and model generation remain distinct responsibilities. Runtime uses saved profiles, mappings and model revisions. Future formats such as CSV, Excel and YAML can be added through negotiated adaptation support. The first release requires no implementation for those formats and introduces no RSS-specific rule in Core or a provider.

This decision complements [ADR-0286](0286-csdl-conversion-declares-entity-shape-and-key-supply.md), [ADR-0287](0287-dataspaces-replace-storage-owned-document-collections.md) and [ADR-0288](0288-compatible-model-reads-pin-historical-defaults.md). The existing unreleased ASC contract versions remain in use.
