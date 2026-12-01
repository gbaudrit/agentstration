# ADR-0286: CSDL conversion declares entity shape and key supply

## Status

Accepted

## Context

[#1455](https://github.com/gbaudrit/agentstration/issues/1455) establishes the autonomous JSON Schema to EDM converter. The earlier OData adapter builds a query type directly from JSON Schema. A reusable model needs a declared CSDL dialect, an explicit key, and a mapping that can be replayed by ingestion.

## Decision

The initial destination dialect is CSDL 4.01. The supported subset includes `EntityType`, `EntitySet`, `ComplexType`, common primitive types, collections of primitives and complex values, nullability, native defaults, and single-property keys. A selected collection becomes independent entities. Nested collections remain embedded. JSON Schema `$ref` retains its schema-reference meaning. Composite keys, relationships, navigation properties, inheritance, and open types are extension points.

The converter declares the supported source JSON Schema dialect and documents numeric and temporal conversions for its supported types. The numeric rules state permitted ranges and precision, including the distinction between integers and fractional values. The temporal rules state accepted formats, precision, and offset handling. A value or schema constraint that cannot be represented faithfully produces a diagnostic identifying its path and the limitation. Rounding, truncation, and loss of offset information cannot occur silently. An unsupported construction must also identify the affected path and construct. Native CSDL defaults are emitted when representable and valid for the target property.

Every generated entity type has a simple key. The model declares the key property and type. The mapping declares how ingestion supplies it.

- An explicitly selected business key maps from a required, non-nullable source property with an EDM-compatible key type. The key must be unique within its entity set in the initial immutable publication. Invalid or duplicate keys cause rejection before publication.
- The default is a generated technical key of type `Edm.Guid`. For the same accepted ingestion and logical member, retry or recovery reuses the same generated key. Distinct members in the entity set have distinct keys.

## Consequences

The independent SDK produces the model, mapping and diagnostics at design time. Ingestion uses the saved model and mapping and verifies key constraints. Model, mapping, provider capabilities and contract revisions remain independently identified. Generic Agentstration and ASC contracts carry open format and profile identifiers and remain independent of EDM and physical storage.
