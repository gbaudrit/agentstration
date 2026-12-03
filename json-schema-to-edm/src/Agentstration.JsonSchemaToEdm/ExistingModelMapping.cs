using System.Text.Json;
using Microsoft.OData.Edm;

namespace Agentstration.JsonSchemaToEdm;

public sealed record ExistingModelMappingResult(StructuralMapping? Mapping, IReadOnlyList<ConversionDiagnostic> Diagnostics);

public static partial class JsonSchemaConverter
{
    /// <summary>Validates correspondences against an existing entity set without changing its model.</summary>
    public static ExistingModelMappingResult MapToExisting(
        JsonElement schema, StructuralSelection selection, ConversionOptions options, IEdmEntitySet target)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(target);
        return new Conversion(schema, options).MapToExisting(selection, target);
    }

    private sealed partial class Conversion
    {
        internal ExistingModelMappingResult MapToExisting(StructuralSelection selection, IEdmEntitySet target)
        {
            ValidateInput();
            if (HasErrors)
                return new(null, diagnostics.AsReadOnly());
            var selected = ResolveSelection(selection.SourcePointer);
            if (selected is { } sourceRoot && Shape(sourceRoot) is { Type: "array", Nullable: false } && Item(sourceRoot) is { } item)
                selected = Dereference(item);
            if (selected is not { } node || Shape(node) is not { Type: "object", Nullable: false })
            {
                Error("materialization_node", selected?.Pointer ?? "", "Select an object or a homogeneous collection of non-null objects.");
                return new(null, diagnostics.AsReadOnly());
            }

            var targetKeys = target.EntityType.Key().Take(2).ToArray();
            if (targetKeys.Length != 1)
            {
                Error("unsupported_target_key", node.Pointer, "The adopted entity set requires exactly one key property.");
                return new(null, diagnostics.AsReadOnly());
            }

            var targetKey = targetKeys[0];
            var sourceType = new EdmComplexType(options.Namespace, "SelectedSource");
            var mappings = BuildProperties(sourceType, node, selection.Properties, "", 0);
            var keyMapping = mappings.SingleOrDefault(mapping => mapping.TargetName == targetKey.Name);
            KeySupply? key = keyMapping is not null && options.BusinessKeySourceName == keyMapping.SourceName
                && sourceType.FindProperty(keyMapping.TargetName)?.Type.IsNullable == false
                    ? new(targetKey.Name, KeySupplyKind.SourceProperty, keyMapping.SourceName)
                    : keyMapping is null && options.BusinessKeySourceName is null && targetKey.Type.PrimitiveKind() == EdmPrimitiveTypeKind.Guid
                        ? new(targetKey.Name, KeySupplyKind.GeneratedGuid, null)
                        : null;
            if (key is null)
                Error("invalid_business_key", node.Pointer, "Supply the adopted key from a selected required property or use an unmapped GUID key.");

            MatchProperties(sourceType, target.EntityType, node, mappings, key?.Kind == KeySupplyKind.GeneratedGuid ? key.TargetName : null);
            return new(HasErrors || key is null ? null : new(selection.SourcePointer, target.Name, mappings, key), diagnostics.AsReadOnly());
        }

        private void MatchProperties(IEdmStructuredType inferred, IEdmStructuredType expected, SchemaNode schema,
            IReadOnlyList<PropertyMapping> mappings, string? generated)
        {
            var targetNames = mappings.Select(mapping => mapping.TargetName).ToHashSet(StringComparer.Ordinal);
            foreach (var target in expected.StructuralProperties())
            {
                if (target.Name == generated || targetNames.Contains(target.Name) || target.DefaultValueString is not null
                    || target.Type.IsNullable && !target.Type.IsCollection())
                    continue;
                Error("unmapped_required_target", schema.Pointer, $"The required target property '{target.Name}' needs a mapping.");
            }

            foreach (var mapping in mappings)
            {
                var value = Property(schema, mapping.SourceName);
                if (value is not { } property || Dereference(property) is not { } sourceSchema)
                    continue;
                if (expected.FindProperty(mapping.TargetName) is not IEdmStructuralProperty target)
                {
                    Error("unknown_target_property", property.Pointer, $"The adopted model has no property '{mapping.TargetName}'.");
                    continue;
                }
                var source = (IEdmStructuralProperty)inferred.FindProperty(mapping.TargetName);
                var sourceShape = Shape(sourceSchema);
                if (sourceShape is { Nullable: true } && !target.Type.IsNullable
                    || !IsRequired(schema, mapping.SourceName) && !target.Type.IsNullable && target.DefaultValueString is null)
                {
                    Error("incompatible_nullability", property.Pointer, $"'{mapping.TargetName}' requires a value the source cannot guarantee.");
                    continue;
                }
                var sourceType = source.Type;
                var targetType = target.Type;
                if (sourceType.IsCollection() != targetType.IsCollection())
                {
                    Error("incompatible_cardinality", property.Pointer, $"'{mapping.TargetName}' has different collection cardinality.");
                    continue;
                }
                if (sourceType.IsCollection())
                {
                    sourceType = sourceType.AsCollection().ElementType();
                    targetType = targetType.AsCollection().ElementType();
                    if (sourceType.IsNullable && !targetType.IsNullable)
                    {
                        Error("incompatible_nullability", property.Pointer, "The target collection does not allow null members.");
                        continue;
                    }
                    if (Item(sourceSchema) is not { } item || Dereference(item) is not { } resolvedItem)
                        continue;
                    sourceSchema = resolvedItem;
                }
                if (sourceType.IsComplex() && targetType.IsComplex())
                {
                    MatchProperties(sourceType.AsComplex().ComplexDefinition(), targetType.AsComplex().ComplexDefinition(),
                        sourceSchema, mapping.Children, generated: null);
                }
                else if (sourceType.PrimitiveKind() == EdmPrimitiveTypeKind.None || sourceType.PrimitiveKind() != targetType.PrimitiveKind())
                {
                    Error("incompatible_type", property.Pointer, $"The source type cannot be mapped to '{mapping.TargetName}' without a conversion rule.");
                }
            }
        }
    }
}
