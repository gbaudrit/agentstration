using System.Text.Json;
using Microsoft.OData.Edm;

namespace Agentstration.JsonSchemaToEdm;

/// <summary>A property in the logical source value. Children are relative to its object or collection element.</summary>
public sealed record PropertySelection(
    string SourceName,
    IReadOnlyList<PropertySelection>? Children = null,
    string? TargetName = null);

/// <summary>SourcePointer is an RFC 6901 pointer in the instance, with an empty pointer selecting the root.</summary>
public sealed record StructuralSelection(string SourcePointer, IReadOnlyList<PropertySelection> Properties);

public sealed record MaterializationCandidate(StructuralSelection Selection, bool IsCollection);

public sealed record MaterializationRecommendation(
    IReadOnlyList<MaterializationCandidate> Candidates,
    StructuralSelection? Recommended,
    IReadOnlyList<ConversionDiagnostic> Diagnostics);

public sealed record ConversionOptions(
    string SourceDialect,
    string DestinationDialect = JsonSchemaConverter.Csdl401,
    string Namespace = "Structured",
    string EntityType = "Record",
    string EntitySet = "Records",
    string? BusinessKeySourceName = null,
    string GeneratedKeyName = "Id");

public enum ConversionDiagnosticSeverity
{
    Warning,
    Error
}

public sealed record ConversionDiagnostic(
    ConversionDiagnosticSeverity Severity,
    string Code,
    string SchemaPointer,
    string Message);

public enum KeySupplyKind
{
    SourceProperty,
    GeneratedGuid
}

public sealed record KeySupply(string TargetName, KeySupplyKind Kind, string? SourceName);

public sealed record PropertyMapping(string SourceName, string TargetName, IReadOnlyList<PropertyMapping> Children);

/// <summary>Cardinality and type information live in the source and destination models.</summary>
public sealed record StructuralMapping(
    string SourcePointer,
    string TargetEntitySet,
    IReadOnlyList<PropertyMapping> Properties,
    KeySupply Key);

public sealed record ConversionResult(
    IEdmModel? Model,
    JsonElement? Csdl,
    StructuralMapping? Mapping,
    IReadOnlyList<ConversionDiagnostic> Diagnostics)
{
    public bool Succeeded => Model is not null;
}
