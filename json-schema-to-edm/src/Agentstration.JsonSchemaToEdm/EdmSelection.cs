using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.OData.Edm;

namespace Agentstration.JsonSchemaToEdm;

public static partial class JsonSchemaConverter
{
    private sealed partial class Conversion
    {
        private readonly EdmCoreModel primitives = EdmCoreModel.Instance;

        private ReadOnlyCollection<PropertyMapping> BuildProperties(
            EdmStructuredType target, SchemaNode schema, IReadOnlyList<PropertySelection>? selections, string targetPath, int depth)
        {
            if (depth > MaximumDepth || selections is null || selections.Count == 0)
            {
                Error("invalid_property_selection", schema.Pointer, "Provide a bounded, nonempty selection for each object.");
                return ReadOnlyCollection<PropertyMapping>.Empty;
            }

            var sourceNames = new HashSet<string>(StringComparer.Ordinal);
            var targetNames = new HashSet<string>(StringComparer.Ordinal);
            var mappings = new List<PropertyMapping>();
            foreach (var selection in selections)
            {
                if (++propertyCount > MaximumProperties)
                {
                    Error("selection_limit", schema.Pointer, "The selection exceeds the supported number of properties.");
                    break;
                }

                if (selection is null || string.IsNullOrEmpty(selection.SourceName)
                    || !sourceNames.Add(selection.SourceName) || Property(schema, selection.SourceName) is not { } property)
                {
                    Error("invalid_property_selection", schema.Pointer, $"Select a declared property once: '{selection?.SourceName}'.");
                    continue;
                }

                var targetName = selection.TargetName ?? selection.SourceName;
                if (!IsIdentifier(targetName) || !targetNames.Add(targetName))
                {
                    Error("invalid_property_name", property.Pointer, "Provide a valid, unique target EDM property name.");
                    continue;
                }

                var type = BuildType(property, selection.Children, targetPath + "/" + targetName, depth + 1,
                    optional: !IsRequired(schema, selection.SourceName));
                if (type is not { } converted)
                    continue;

                var defaultValue = ConvertDefault(converted.Node, converted.Type);
                target.AddStructuralProperty(targetName, converted.Type, defaultValue);
                mappings.Add(new(selection.SourceName, targetName, converted.Mappings));
            }
            return mappings.AsReadOnly();
        }

        private readonly record struct ConvertedType(IEdmTypeReference Type, SchemaNode Node, IReadOnlyList<PropertyMapping> Mappings);

        private ConvertedType? BuildType(SchemaNode schema, IReadOnlyList<PropertySelection>? children, string path, int depth, bool optional)
        {
            if (depth > MaximumDepth)
            {
                Error("selection_limit", schema.Pointer, "The selection exceeds the supported depth.");
                return null;
            }
            if (Dereference(schema) is not { } node || Shape(node) is not { } shape)
                return null;

            ReportRetainedConstraints(node);
            if (shape.Type == "array")
            {
                if (shape.Nullable)
                {
                    Error("nullable_collection", node.Pointer, "A null collection container cannot be represented in CSDL.");
                    return null;
                }
                if (Item(node) is not { } item || BuildType(item, children, path, depth + 1, optional: false) is not { } element)
                    return null;
                if (element.Type.IsCollection())
                {
                    Error("nested_collection_type", node.Pointer, "CSDL cannot represent a collection whose elements are collections.");
                    return null;
                }
                return new(new EdmCollectionTypeReference(new EdmCollectionType(element.Type)), node, element.Mappings);
            }

            var nullable = shape.Nullable || optional;
            if (shape.Type == "object")
            {
                var hash = ConvertPath(path);
                var complex = new EdmComplexType(options.Namespace, options.EntityType + "_Complex_" + hash);
                model.AddElement(complex);
                var mappings = BuildProperties(complex, node, children, path, depth);
                return new(new EdmComplexTypeReference(complex, nullable), node, mappings);
            }

            if (children is { Count: > 0 })
            {
                Error("invalid_property_selection", node.Pointer, "Only objects and object collections can have selected child properties.");
                return null;
            }

            var primitive = PrimitiveType(shape.Type, node, nullable);
            return primitive is null ? null : new(primitive, node, []);
        }

        private static string ConvertPath(string path) =>
            System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));

        private IEdmPrimitiveTypeReference? PrimitiveType(string kind, SchemaNode node, bool nullable)
        {
            var format = node.Value.TryGetProperty("format", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            if (format is not null && kind != "string")
            {
                Error("unsupported_format", node.Pointer, $"The format '{format}' on {kind} has no supported representation.");
                return null;
            }

            switch (kind, format)
            {
                case ("integer", null):
                    Warning("numeric_domain", node.Pointer, "The target is Edm.Int64. Values outside its range must be rejected during ingestion.");
                    return primitives.GetInt64(nullable);
                case ("number", null):
                    Warning("numeric_domain", node.Pointer, "The target is Edm.Decimal. Values outside the supported exact decimal range or precision must be rejected during ingestion.");
                    return primitives.GetDecimal(nullable);
                case ("boolean", null):
                    return primitives.GetBoolean(nullable);
                case ("string", null):
                    return primitives.GetString(nullable);
                case ("string", "uuid"):
                    return primitives.GetGuid(nullable);
                case ("string", "date"):
                    return primitives.GetDate(nullable);
                case ("string", "date-time"):
                    Warning("temporal_domain", node.Pointer, "Edm.DateTimeOffset requires an explicit offset and at most seven fractional digits in the initial profile.");
                    return primitives.GetTemporal(EdmPrimitiveTypeKind.DateTimeOffset, 7, nullable);
                default:
                    Error("unsupported_format", node.Pointer, format == "time"
                        ? "JSON Schema time has an offset. Mapping it to Edm.TimeOfDay would lose that offset."
                        : $"No supported EDM type represents '{kind}' with format '{format}'.");
                    return null;
            }
        }

        private void ReportRetainedConstraints(SchemaNode node)
        {
            foreach (var property in node.Value.EnumerateObject())
            {
                if (property.Name is "type" or "properties" or "items" or "required" or "format" or "default"
                    or "$schema" or "$id" or "$defs" or "definitions" or "$comment" or "title" or "description"
                    or "examples" or "deprecated" or "readOnly" or "writeOnly")
                    continue;
                Warning("source_constraint", node.Child(property.Name, default).Pointer,
                    $"'{property.Name}' is enforced by validating the original logical input against the pinned source schema.");
            }
        }

        private KeySupply? BuildKey(EdmEntityType entity, SchemaNode schema, IReadOnlyList<PropertyMapping> mappings)
        {
            if (options.BusinessKeySourceName is not { } sourceKey)
            {
                if (entity.FindProperty(options.GeneratedKeyName) is not null)
                {
                    Error("key_name_collision", schema.Pointer, "The generated key collides with a selected property. Specify a distinct key name.");
                    return null;
                }
                var key = entity.AddStructuralProperty(options.GeneratedKeyName, primitives.GetGuid(false));
                entity.AddKeys(key);
                return new(options.GeneratedKeyName, KeySupplyKind.GeneratedGuid, null);
            }

            var mapping = mappings.SingleOrDefault(p => p.SourceName == sourceKey);
            if (mapping is null || entity.FindProperty(mapping.TargetName) is not IEdmStructuralProperty property
                || property.Type.IsNullable || !property.Type.IsPrimitive())
            {
                Error("invalid_business_key", Property(schema, sourceKey)?.Pointer ?? schema.Pointer,
                    "Select a required, non-nullable primitive source property as the business key.");
                return null;
            }
            entity.AddKeys(property);
            return new(mapping.TargetName, KeySupplyKind.SourceProperty, sourceKey);
        }

        private string? ConvertDefault(SchemaNode node, IEdmTypeReference type)
        {
            if (!node.Value.TryGetProperty("default", out var value))
                return null;
            if (value.ValueKind == JsonValueKind.Null && type.IsNullable)
            {
                Warning("source_null_default", node.Pointer + "/default", "The null default remains in the source schema; the target permits null.");
                return null;
            }

            var kind = type.PrimitiveKind();
            string? result = kind switch
            {
                EdmPrimitiveTypeKind.String when value.ValueKind == JsonValueKind.String => value.GetString(),
                EdmPrimitiveTypeKind.Guid when value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out _) => value.GetString(),
                EdmPrimitiveTypeKind.Date when value.ValueKind == JsonValueKind.String
                    && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) => value.GetString(),
                EdmPrimitiveTypeKind.DateTimeOffset when value.ValueKind == JsonValueKind.String
                    && value.GetString() is { } time && DateTimePattern().IsMatch(time)
                    && DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) => time.ToUpperInvariant(),
                EdmPrimitiveTypeKind.Boolean when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                EdmPrimitiveTypeKind.Int64 when ExactNumber.TryParse(value, out var integer)
                    && integer.TryGetInt64(out var number) => number.ToString(CultureInfo.InvariantCulture),
                EdmPrimitiveTypeKind.Decimal when ExactNumber.TryParse(value, out var decimalNumber)
                    && decimalNumber.IsExactDecimal(value) => value.GetRawText(),
                _ => null
            };

            if (result is null)
                Error("unsupported_default", node.Pointer + "/default", "The declared default cannot be represented exactly by the target property.");
            return result;
        }

        [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:[Zz]|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
        private static partial Regex DateTimePattern();
    }
}
