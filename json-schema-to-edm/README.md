# Agentstration.JsonSchemaToEdm

An autonomous .NET 10 SDK for converting a declared JSON Schema and a recursive structural selection to a CSDL 4.01 EDM model and an explicit structural mapping. The result includes the model, its JSON CSDL representation, the mapping and diagnostics with source schema pointers.

```csharp
var selection = new StructuralSelection("/items",
[
    new("title"),
    new("author", [new("name")])
]);
var result = JsonSchemaConverter.Convert(
    sourceSchema, selection, new(JsonSchemaConverter.Draft202012));
```

The instance pointer `/items` selects a collection of entities. Nested arrays stay embedded in the resulting entity. Select child properties explicitly for objects and object collections. Use the empty pointer to select the root. Paths use RFC 6901 escaping, while diagnostic paths point into the schema. Local schema references resolve structurally. The SDK rejects cycles, external references and unsupported structural constructs.

The default key is an `Edm.Guid` whose supply rule is recorded in the mapping. The ingestion implementation uses the accepted ingestion and member identity to generate or recover the same value on retry. An explicitly selected business key must be a selected, required, non-nullable valid EDM primitive property. Ingestion enforces uniqueness within the entity set and publication.

JSON Schema 2020-12 and Draft 7 are supported for the declared subset. Integers map to signed 64-bit integers. Fractional numbers map to exact decimals within the .NET decimal range and precision. Date values use ISO calendar dates. Date-time values require an explicit offset and at most seven fractional digits in the initial profile. Source `time` carries an offset and the profile rejects it because `Edm.TimeOfDay` would discard it. Out-of-domain values must be rejected during ingestion. The original source schema remains the validation authority for constraints that CSDL cannot express. Diagnostics identify these constraints and any unsupported default, type, or conversion.

CSDL JSON defaults preserve the scalar type. Microsoft.OData.Edm 8.4 writes
every structural default as a string. The converter restores JSON numbers for
`Edm.Int64` and `Edm.Decimal` and JSON booleans for `Edm.Boolean`, including
properties of complex types. Strings, UUIDs, dates and date-times stay JSON
strings. The Microsoft JSON reader exposes `DefaultValueString` as a raw JSON
literal, including string quotes and escapes. Parse that literal as JSON once
before reading its typed value. For a nullable property with a null default,
the converter omits `$DefaultValue` and reports `source_null_default`.

```sh
dotnet test --solution JsonSchemaToEdm.slnx
dotnet pack src/Agentstration.JsonSchemaToEdm -c Release
```

Licensed under Apache-2.0.
