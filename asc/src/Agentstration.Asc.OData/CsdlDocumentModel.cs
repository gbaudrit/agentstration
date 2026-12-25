using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Microsoft.OData.Edm;
using Microsoft.OData.Edm.Csdl;
using Microsoft.OData.Edm.Validation;

namespace Agentstration.Asc.OData;

/// <summary>The supported native shape for the first CSDL-backed document profile.</summary>
public sealed class CsdlDocumentModel
{
    public const string Format = "csdl-json";
    public const string Dialect = "4.01";
    public static AscProfileReference Ingestion { get; } = new("json-schema-to-csdl/1", "1", "json");

    public IEdmEntitySet EntitySet { get; }
    public ODataDocumentProfile Query { get; }

    private readonly AscStructuredIngestionLimits limits;
    private readonly JsonElement historicalDefaults;

    public CsdlDocumentModel(AscModelBinding binding, AscStructuredIngestionLimits? ingestionLimits = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        limits = ingestionLimits ?? new();
        AscStructuredEvidence.ValidateDefinition(binding.Model, limits.MaximumDefinitionBytes);
        AscValidation.Require(binding.Model.Format == Format && binding.Model.Dialect == Dialect
            && binding.Model.Content.ValueKind == JsonValueKind.Object
            && binding.Model.Content.TryGetProperty("$Version", out var version) && version.ValueKind == JsonValueKind.String
            && version.GetString() == Dialect && !binding.Model.Content.TryGetProperty("$Reference", out _),
            "unsupported_model", "A standalone CSDL JSON 4.01 definition is required.");
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(binding.Model.Content.GetRawText()));
        if (!CsdlReader.TryParse(ref reader, out var model, out var parseErrors))
            throw InvalidModel(parseErrors);
        if (!model.Validate(EdmConstants.EdmVersion401, out var validationErrors))
            throw InvalidModel(validationErrors);
        EntitySet = model.EntityContainer?.FindEntitySet(binding.EntitySetName)
            ?? throw new AscException("unsupported_model", "The exact entity set is unavailable.");
        AscValidation.Require(EntitySet.EntityType.Key().Take(2).Count() == 1, "unsupported_model", "A single-property key is required.");
        var navigations = EntitySet.EntityType.NavigationProperties().Take(2).ToArray();
        AscValidation.Require(navigations.Length <= 1, "unsupported_relation", "This profile permits one required outbound navigation per entity set.");
        foreach (var navigation in navigations)
            _ = RequiredReference(navigation.Name);
        historicalDefaults = JsonSerializer.SerializeToElement(CheckType(EntitySet.EntityType, 0));
        Query = new(binding.Model.Content, model, EntitySet, limits);
    }

    private static AscException InvalidModel(IEnumerable<EdmError> errors) =>
        new("invalid_model", "The CSDL model is invalid: " + string.Join(", ", errors.Take(4).Select(error => error.ErrorCode)));

    /// <summary>Checks that existing storage values retain their type and meaning in a later model.</summary>
    public void EnsureAdditiveFrom(CsdlDocumentModel previous)
    {
        var before = previous.EntitySet.EntityType;
        var after = EntitySet.EntityType;
        var oldKey = before.Key().Single();
        var newKey = after.Key().Single();
        AscValidation.Require(oldKey.Name == newKey.Name && HaveSameDefault(oldKey, newKey),
            "incompatible_model", "An adopted entity key cannot change.");
        EnsureProperties(before, after);
        var beforeNavigation = before.NavigationProperties().SingleOrDefault();
        var afterNavigation = after.NavigationProperties().SingleOrDefault();
        AscValidation.Require(beforeNavigation?.Name == afterNavigation?.Name
            && (beforeNavigation is null || previous.RequiredReference(beforeNavigation.Name) == RequiredReference(beforeNavigation.Name)),
            "incompatible_model", "An adopted relationship cannot change.");
    }

    private static void EnsureProperties(IEdmStructuredType previous, IEdmStructuredType next)
    {
        foreach (var oldProperty in previous.StructuralProperties())
        {
            AscValidation.Require(next.FindProperty(oldProperty.Name) is IEdmStructuralProperty,
                "incompatible_model", "An adopted property cannot be removed.");
            var newProperty = (IEdmStructuralProperty)next.FindProperty(oldProperty.Name);
            // The read revision owns its validated default. Retain the strategy for
            // missing values so an earlier valid record cannot become unreadable.
            AscValidation.Require((oldProperty.DefaultValueString is null) == (newProperty.DefaultValueString is null),
                "incompatible_model", "An existing property must retain its default strategy.");
            EnsureType(oldProperty.Type, newProperty.Type);
        }
        foreach (var newProperty in next.StructuralProperties().Where(property => previous.FindProperty(property.Name) is null))
        {
            AscValidation.Require(newProperty.Type.IsNullable || newProperty.DefaultValueString is not null,
                "incompatible_model", "A new property must allow missing historical values.");
        }
    }

    private static void EnsureType(IEdmTypeReference previous, IEdmTypeReference next)
    {
        AscValidation.Require(previous.IsNullable == next.IsNullable && previous.TypeKind() == next.TypeKind(),
            "incompatible_model", "An adopted property type, cardinality or nullability cannot change.");
        if (previous.IsCollection())
            EnsureType(previous.AsCollection().ElementType(), next.AsCollection().ElementType());
        else if (previous.IsComplex())
            EnsureProperties(previous.AsComplex().ComplexDefinition(), next.AsComplex().ComplexDefinition());
        else
            AscValidation.Require(previous.IsEquivalentTo(next), "incompatible_model", "An adopted property type or facet cannot change.");
    }

    /// <summary>Bounded shape used by the provider to apply effective values without modifying retained data.</summary>
    public JsonElement HistoricalDefaults() => historicalDefaults;

    private static Dictionary<string, object> CheckType(IEdmStructuredType type, int depth)
    {
        AscValidation.Require(depth <= 8 && type.BaseType is null && !type.IsOpen
            && (depth == 0 || !type.NavigationProperties().Any()) && type.StructuralProperties().Take(65).Count() <= 64,
            "unsupported_model", "The selected model contains unsupported shape or navigation.");
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in type.StructuralProperties())
        {
            var reference = property.Type.IsCollection() ? property.Type.AsCollection().ElementType() : property.Type;
            AscValidation.Require(property.DefaultValueString is null || property.Type.IsPrimitive(),
                "unsupported_model", "Only scalar properties support defaults.");
            if (reference.IsComplex())
            {
                result.Add(property.Name, new
                {
                    fields = CheckType(reference.AsComplex().ComplexDefinition(), depth + 1),
                    array = property.Type.IsCollection(),
                    missing = property.Type.IsNullable
                });
                continue;
            }

            AscValidation.Require(reference.PrimitiveKind() is EdmPrimitiveTypeKind.String or EdmPrimitiveTypeKind.Boolean
                or EdmPrimitiveTypeKind.Int64 or EdmPrimitiveTypeKind.Int32 or EdmPrimitiveTypeKind.Decimal or EdmPrimitiveTypeKind.Guid
                or EdmPrimitiveTypeKind.Date or EdmPrimitiveTypeKind.DateTimeOffset, "unsupported_model", "The selected model contains an unsupported scalar.");
            if (property.DefaultValueString is { } literal)
                result.Add(property.Name, new { value = ReadDefault(literal, property.Type), missing = true });
            else if (property.Type.IsNullable)
                result.Add(property.Name, new { missing = true });
        }
        return result;
    }

    /// <summary>Compares effective defaults across native and legacy JSON representations.</summary>
    public static bool HaveSameDefault(IEdmStructuralProperty previous, IEdmStructuralProperty next)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);
        if (previous.DefaultValueString == next.DefaultValueString) return true;
        return previous.DefaultValueString is { } before && next.DefaultValueString is { } after
            && JsonElement.DeepEquals(ReadDefault(before, previous.Type), ReadDefault(after, next.Type));
    }

    private static JsonElement ReadDefault(string literal, IEdmTypeReference type)
    {
        try
        {
            // CsdlReader exposes the raw JSON token. Earlier CsdlWriter output also
            // quoted Boolean and numeric defaults. Only these types need a second parse.
            var value = JsonElement.Parse(literal);
            if (value.ValueKind == JsonValueKind.String && type.PrimitiveKind() is EdmPrimitiveTypeKind.Boolean
                or EdmPrimitiveTypeKind.Int32 or EdmPrimitiveTypeKind.Int64 or EdmPrimitiveTypeKind.Decimal)
                value = JsonElement.Parse(value.GetString()!);
            // RFC 3339 permits lowercase time and UTC designators. Normalize only
            // the effective date-time default for the strict System.Text.Json reader.
            if (value.ValueKind == JsonValueKind.String && type.PrimitiveKind() == EdmPrimitiveTypeKind.DateTimeOffset)
                value = JsonSerializer.SerializeToElement(value.GetString()!.ToUpperInvariant());
            AscValidation.Require(value.ValueKind != JsonValueKind.Null, "unsupported_model", "Omit a null default on a nullable property.");
            var result = Value(value, type, [], 0);
            AscValidation.Require(FitsDefaultFacets(result, type), "unsupported_model", "A default exceeds a declared type facet.");
            return result;
        }
        catch (Exception error) when (error is JsonException or AscException { Code: "invalid_input" })
        {
            throw new AscException("unsupported_model", "A default cannot be represented exactly by the target type.");
        }
    }

    private static bool FitsDefaultFacets(JsonElement value, IEdmTypeReference type)
    {
        if (type is IEdmStringTypeReference { MaxLength: { } limit })
            return value.GetString()!.EnumerateRunes().Count() <= limit;
        if (type is IEdmTemporalTypeReference { Precision: { } precision } && type.IsDateTimeOffset())
            return precision >= 7 || value.GetDateTimeOffset().Ticks % (long)Math.Pow(10, 7 - precision) == 0;
        if (type is not IEdmDecimalTypeReference number) return true;

        // Value has already checked exact decimal conversion. A fixed scale reserves
        // fractional places, including those omitted by a shorter literal.
        var text = value.GetDecimal().ToString(CultureInfo.InvariantCulture).AsSpan().TrimStart('-');
        var point = text.IndexOf('.');
        var fraction = point < 0 ? 0 : text[(point + 1)..].TrimEnd('0').Length;
        var whole = (point < 0 ? text : text[..point]).TrimStart('0').Length;
        return (number.Scale is null || fraction <= number.Scale)
            && (number.Precision is null || whole <= number.Precision - (number.Scale ?? fraction));
    }

    public (string ParentSet, string ForeignKey) RequiredReference(string name)
    {
        var navigation = EntitySet.EntityType.FindProperty(name) as IEdmNavigationProperty
            ?? throw new AscException("unsupported_relation", "The adopted model has no matching navigation.");
        var target = EntitySet.FindNavigationTarget(navigation) as IEdmEntitySet;
        var pair = navigation.ReferentialConstraint?.PropertyPairs.Take(2).ToArray();
        AscValidation.Require(!navigation.ContainsTarget && !navigation.Type.IsNullable && !navigation.Type.IsCollection()
            && target is not null && target.Name != EntitySet.Name && pair is { Length: 1 }
            && target.EntityType.Key().Take(2).Count() == 1 && target.EntityType.Key().Single() == pair[0].PrincipalProperty
            && !pair[0].DependentProperty.Type.IsNullable && pair[0].DependentProperty.Type.IsEquivalentTo(pair[0].PrincipalProperty.Type),
            "unsupported_relation", "A relation needs a required scalar foreign key to a distinct set's simple key.");
        return (target.Name, pair[0].DependentProperty.Name);
    }

    public IReadOnlyList<AscDocumentInput> Materialize(AscDocumentContext context, AscStructuredIngest input, CancellationToken ct)
    {
        var binding = context.ModelBinding!;
        AscValidation.Require(!EntitySet.EntityType.NavigationProperties().Any() || binding.RelatedSet is not null,
            "unsupported_relation", "This entity set requires atomic related publication.");
        AscValidation.Require(binding.IngestionProfile == Ingestion && binding.Source is { Format: "json-schema" }
            && binding.Mapping?.Content.ValueKind == JsonValueKind.Object,
            "unsupported_capability", "The CSDL profile requires a JSON Schema source and a structural mapping.");
        DocumentModel.Validate(binding.Source.Content, input.LogicalData, limits: limits);
        var definition = AscValidation.Parse<Mapping>(binding.Mapping!.Content);
        AscValidation.Require(definition.TargetEntitySet == EntitySet.Name && definition.Key is not null
            && definition.Properties is { Count: > 0 and <= 256 }, "invalid_mapping", "The structural mapping does not match the adopted set.");
        var key = EntitySet.EntityType.Key().Single();
        AscValidation.Require(definition.Key.TargetName == key.Name && definition.Key.Kind is 0 or 1
            && (definition.Key.Kind == 0 ? !string.IsNullOrEmpty(definition.Key.SourceName)
                : definition.Key.SourceName is null && key.Type.PrimitiveKind() == EdmPrimitiveTypeKind.Guid),
            "invalid_mapping", "The mapping has an incompatible key supply rule.");

        var root = Select(input.LogicalData, definition.SourcePointer);
        var count = root.ValueKind == JsonValueKind.Array ? root.GetArrayLength() : 1;
        if (count > limits.MaximumRecordsPerPublication)
            throw limits.PublicationCountExceeded(count, "Store mapping");
        var items = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : [root];
        var result = new List<AscDocumentInput>(items.Length);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var projected = Project(item, EntitySet.EntityType, definition.Properties, definition.Key.Kind == 1 ? key.Name : null, 0);
            if (definition.Key.Kind == 1)
            {
                var bytes = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    context.Store,
                    context.Selection.Target!.StoreUid,
                    context.Selection.Target.EntitySetId,
                    input.PublicationId,
                    Ordinal = result.Count
                }, AscContract.JsonOptions));
                bytes[6] = (byte)((bytes[6] & 15) | 0x80);
                bytes[8] = (byte)((bytes[8] & 63) | 0x80);
                projected.Add(key.Name, JsonSerializer.SerializeToElement(new Guid(bytes.AsSpan(0, 16), bigEndian: true)));
            }
            else AscValidation.Require(definition.Properties.Any(property => property.TargetName == key.Name
                && property.SourceName == definition.Key.SourceName && item.TryGetProperty(property.SourceName, out _)),
                "invalid_input", "A required business key is missing.");
            AscValidation.Require(projected.TryGetValue(key.Name, out var value) && value.ValueKind != JsonValueKind.Null,
                "invalid_input", "A materialized record requires its key.");
            var id = AscStructuredEvidence.Digest(value);
            result.Add(new(id, JsonSerializer.SerializeToElement(projected)));
        }
        return result;
    }

    public AscDocumentInput ValidateTargetRecord(JsonElement input)
    {
        var value = JsonSerializer.SerializeToElement(Project(input, EntitySet.EntityType, WritableFields(input, EntitySet.EntityType), null, 0));
        var key = EntitySet.EntityType.Key().Single();
        AscValidation.Require(value.TryGetProperty(key.Name, out var identity) && identity.ValueKind != JsonValueKind.Null,
            "invalid_input", "A mutable record requires an explicit adopted key.");
        return new(AscStructuredEvidence.Digest(identity), value);
    }

    private static IReadOnlyList<Field> WritableFields(JsonElement input, IEdmStructuredType type)
    {
        AscValidation.Require(input.ValueKind == JsonValueKind.Object, "invalid_input", "A record object is required.");
        var fields = new List<Field>();
        foreach (var member in input.EnumerateObject())
        {
            var property = type.FindProperty(member.Name) as IEdmStructuralProperty
                ?? throw new AscException("invalid_input", "A supplied property does not belong to the adopted model.");
            var target = property.Type.IsCollection() ? property.Type.AsCollection().ElementType() : property.Type;
            IReadOnlyList<Field> children = [];
            if (target.IsComplex() && member.Value.ValueKind == JsonValueKind.Object)
                children = WritableFields(member.Value, target.AsComplex().ComplexDefinition());
            else if (target.IsComplex() && member.Value.ValueKind == JsonValueKind.Array)
                throw new AscException("unsupported_value", "Mutable writes do not accept arrays of complex values.");
            fields.Add(new(member.Name, member.Name, children));
        }
        return fields;
    }

    private static JsonElement Select(JsonElement data, string path)
    {
        if (path == "") return data;
        AscValidation.Require(path is { Length: > 0 and <= 2048 } && path.StartsWith('/'), "invalid_mapping", "The source pointer is invalid.");
        foreach (var token in path[1..].Split('/'))
        {
            var name = token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            AscValidation.Require(data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out data),
                "invalid_input", "The mapped source value is unavailable.");
        }
        return data;
    }

    private static Dictionary<string, JsonElement> Project(JsonElement source, IEdmStructuredType type,
        IReadOnlyList<Field> fields, string? generatedKey, int depth)
    {
        AscValidation.Require(source.ValueKind == JsonValueKind.Object && fields is { Count: > 0 and <= 64 } && depth <= 8,
            "invalid_input", "A bounded mapped object is required.");
        var selected = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            AscValidation.Require(field is not null && field.TargetName != generatedKey && known.Add(field.TargetName)
                && type.FindProperty(field.TargetName) is IEdmStructuralProperty, "invalid_mapping", "A mapped field is invalid or duplicated.");
            if (!source.TryGetProperty(field.SourceName, out var value))
                continue;
            var target = (IEdmStructuralProperty)type.FindProperty(field.TargetName);
            selected.Add(field.TargetName, Value(value, target.Type, field.Children, depth));
        }
        foreach (var property in type.StructuralProperties())
            AscValidation.Require(property.Name == generatedKey || selected.ContainsKey(property.Name)
                || property.Type.IsNullable || property.DefaultValueString is not null,
                "invalid_input", "A required target property is missing.");
        return selected;
    }

    private static JsonElement Value(JsonElement value, IEdmTypeReference target, IReadOnlyList<Field> children, int depth)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            AscValidation.Require(target.IsNullable, "invalid_input", "The target field does not allow null.");
            return value;
        }
        if (target.IsCollection())
        {
            AscValidation.Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 1024,
                "invalid_input", "The target collection requires a bounded array.");
            return JsonSerializer.SerializeToElement(value.EnumerateArray().Select(item => Value(item, target.AsCollection().ElementType(), children, depth + 1)).ToArray());
        }
        if (target.IsComplex())
            return JsonSerializer.SerializeToElement(Project(value, target.AsComplex().ComplexDefinition(), children, null, depth + 1));
        AscValidation.Require(children is { Count: 0 }, "invalid_mapping", "A scalar property cannot have children.");
        switch (target.PrimitiveKind())
        {
            case EdmPrimitiveTypeKind.String when value.ValueKind == JsonValueKind.String:
            case EdmPrimitiveTypeKind.Boolean when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                return value;
            case EdmPrimitiveTypeKind.Int32 when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var integer):
                return JsonSerializer.SerializeToElement(integer);
            case EdmPrimitiveTypeKind.Int64 when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number):
                return JsonSerializer.SerializeToElement(number);
            case EdmPrimitiveTypeKind.Decimal when value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var fraction)
                && JsonElement.DeepEquals(value, JsonSerializer.SerializeToElement(fraction)):
                return JsonSerializer.SerializeToElement(fraction);
            case EdmPrimitiveTypeKind.Guid when value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out var uuid):
                return JsonSerializer.SerializeToElement(uuid);
            case EdmPrimitiveTypeKind.Date when value.ValueKind == JsonValueKind.String
                && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _):
            case EdmPrimitiveTypeKind.DateTimeOffset when value.ValueKind == JsonValueKind.String
                && ValidateDateTime(value):
                return value;
            default:
                throw new AscException("invalid_input", "A value cannot be represented exactly by the target type.");
        }
    }

    private static bool ValidateDateTime(JsonElement value)
    {
        var text = value.GetString()!;
        var offset = text.EndsWith('Z') || text.Length > 6 && (text[^6] is '+' or '-') && text[^3] == ':';
        var fraction = text.IndexOf('.', StringComparison.Ordinal);
        return offset && (fraction < 0 || text.Length - fraction - (text.EndsWith('Z') ? 2 : 7) <= 7)
            && value.TryGetDateTimeOffset(out _);
    }

    private sealed record Mapping(string SourcePointer, string TargetEntitySet, IReadOnlyList<Field> Properties, MappingKey Key);
    private sealed record Field(string SourceName, string TargetName, IReadOnlyList<Field> Children);
    private sealed record MappingKey(string TargetName, int Kind, string? SourceName);
}
