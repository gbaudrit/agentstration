using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.OData.Edm;

namespace Agentstration.JsonSchemaToEdm;

public static partial class JsonSchemaConverter
{
    public static MaterializationRecommendation Recommend(JsonElement schema, ConversionOptions options, IEdmEntitySet? target = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new Conversion(schema, options).Recommend(target);
    }

    private sealed partial class Conversion
    {
        internal MaterializationRecommendation Recommend(IEdmEntitySet? target)
        {
            ValidateInput();
            if (HasErrors)
                return new([], null, diagnostics.AsReadOnly());

            var candidates = new List<MaterializationCandidate>();
            var budget = MaximumProperties;
            var root = new SchemaNode(source, "");
            var fields = Discover(root, "", 0, candidates, ref budget);
            if (target is not null)
            {
                var key = target.EntityType.Key().Take(2).ToArray();
                var generatedKey = options.BusinessKeySourceName is null && key is [{ } single] && single.Type.PrimitiveKind() == EdmPrimitiveTypeKind.Guid
                    ? single.Name : null;
                candidates = candidates.Select(candidate => candidate with
                {
                    Selection = candidate.Selection with { Properties = MatchNames(candidate.Selection.Properties, target.EntityType, generatedKey) }
                }).Where(candidate => candidate.Selection.Properties.Count > 0).ToList();
            }
            if (budget <= 0)
                Warning("selection_limit", "", "The recommendation reached the supported schema traversal limit.");
            if (candidates.Count == 0 && fields.Count == 0)
                Error("materialization_node", "", "No supported object or object collection could be recommended.");

            var collections = candidates.Where(candidate => candidate.IsCollection).Take(2).ToArray();
            var recommended = collections.Length switch
            {
                1 => collections[0].Selection,
                0 => candidates.FirstOrDefault(candidate => candidate.Selection.SourcePointer.Length == 0)?.Selection,
                _ => null
            };
            return new(candidates.AsReadOnly(), recommended, diagnostics.Distinct().ToArray());
        }

        private static List<PropertySelection> MatchNames(IReadOnlyList<PropertySelection> properties,
            IEdmStructuredType target, string? generatedKey)
        {
            var matches = new List<PropertySelection>();
            foreach (var property in properties)
            {
                if (property.SourceName == generatedKey || target.FindProperty(property.SourceName) is not IEdmStructuralProperty expected)
                    continue;
                var type = expected.Type.IsCollection() ? expected.Type.AsCollection().ElementType() : expected.Type;
                if (type.Definition is IEdmStructuredType complex && property.Children is { Count: > 0 } children)
                {
                    var nested = MatchNames(children, complex, null);
                    if (nested.Count > 0)
                        matches.Add(property with { Children = nested });
                }
                else if (type.Definition is not IEdmStructuredType && property.Children is not { Count: > 0 })
                    matches.Add(property);
            }
            return matches;
        }

        private ReadOnlyCollection<PropertySelection> Discover(SchemaNode initial, string pointer, int depth,
            List<MaterializationCandidate>? candidates, ref int budget)
        {
            if (depth >= MaximumDepth || budget-- <= 0 || Dereference(initial) is not { } node || Shape(node) is not { } shape)
                return ReadOnlyCollection<PropertySelection>.Empty;

            var collection = shape.Type == "array";
            if (collection)
            {
                if (shape.Nullable || Item(node) is not { } item || Dereference(item) is not { } element || Shape(element) is not { } itemShape)
                    return ReadOnlyCollection<PropertySelection>.Empty;
                node = element;
                shape = itemShape;
            }

            if (shape.Type != "object" || !node.Value.TryGetProperty("properties", out var declared) || declared.ValueKind != JsonValueKind.Object)
                return ReadOnlyCollection<PropertySelection>.Empty;

            var properties = new List<PropertySelection>();
            foreach (var property in declared.EnumerateObject())
            {
                if (budget <= 0)
                    break;
                var name = property.Name;
                var field = node.Child("properties", declared).Child(name, property.Value);
                var children = Discover(field, pointer + "/" + Escape(name), depth + 1,
                    collection || shape.Nullable ? null : candidates, ref budget);
                if (!IsIdentifier(name))
                {
                    Warning("invalid_property_name", field.Pointer, "Provide a valid target EDM property name to include this field.");
                    continue;
                }

                var probe = new Conversion(source, options);
                var converted = probe.BuildType(field, children, pointer + "/" + Escape(name), depth + 1, optional: !IsRequired(node, name));
                if (converted is null || probe.HasErrors)
                {
                    diagnostics.AddRange(probe.diagnostics.Select(issue => issue with { Severity = ConversionDiagnosticSeverity.Warning }));
                    continue;
                }
                properties.Add(new(name, children.Count == 0 ? null : children));
            }

            if (properties.Count > 0 && !shape.Nullable)
                candidates?.Add(new(new(pointer, properties.AsReadOnly()), collection));
            return properties.AsReadOnly();
        }
    }
}
