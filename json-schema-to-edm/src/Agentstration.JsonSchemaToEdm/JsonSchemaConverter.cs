using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Microsoft.OData.Edm;
using Microsoft.OData.Edm.Csdl;
using Microsoft.OData.Edm.Validation;

namespace Agentstration.JsonSchemaToEdm;

/// <summary>Generates an entity set for a selected object or collection of objects.</summary>
public static partial class JsonSchemaConverter
{
    public const string Draft202012 = "https://json-schema.org/draft/2020-12/schema";
    public const string Draft7 = "http://json-schema.org/draft-07/schema#";
    public const string Csdl401 = "4.01";
    public const string Profile = "json-schema-to-csdl/1";

    public static ConversionResult Convert(JsonElement schema, StructuralSelection selection, ConversionOptions options)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(options);
        return new Conversion(schema, options).Run(selection);
    }

    private sealed partial class Conversion(JsonElement source, ConversionOptions options)
    {
        private const int MaximumDepth = 32;
        private const int MaximumProperties = 256;
        private readonly EdmModel model = new();
        private readonly List<ConversionDiagnostic> diagnostics = [];
        private int propertyCount;

        internal ConversionResult Run(StructuralSelection selection)
        {
            ValidateInput();
            if (HasErrors)
                return Failure();

            var node = ResolveSelection(selection.SourcePointer);
            if (node is null)
                return Failure();
            var selected = Shape(node.Value);
            if (selected is { Type: "array", Nullable: false } && Item(node.Value) is { } item)
            {
                node = Dereference(item);
                selected = node is { } resolved ? Shape(resolved) : null;
            }

            if (selected is not { Type: "object", Nullable: false } || node is null)
            {
                Error("materialization_node", node?.Pointer ?? "", "Select an object or a homogeneous collection of non-null objects.");
                return Failure();
            }

            model.SetEdmVersion(EdmConstants.EdmVersion401);
            var entity = new EdmEntityType(options.Namespace, options.EntityType);
            model.AddElement(entity);
            var container = new EdmEntityContainer(options.Namespace, options.EntityType + "Container");
            model.AddElement(container);
            container.AddEntitySet(options.EntitySet, entity);

            var mappings = BuildProperties(entity, node.Value, selection.Properties, "", 0);
            var key = BuildKey(entity, node.Value, mappings);
            if (HasErrors || key is null)
                return Failure();

            if (!model.Validate(EdmConstants.EdmVersion401, out var validation))
            {
                foreach (var error in validation)
                    Error("invalid_edm_model", node.Value.Pointer, error.ErrorMessage);
                return Failure();
            }

            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                if (!CsdlWriter.TryWriteCsdl(model, writer, out var errors))
                {
                    foreach (var error in errors)
                        Error("invalid_csdl", node.Value.Pointer, error.ErrorMessage);
                    return Failure();
                }
            }

            return new(model, WriteTypedDefaults(buffer.WrittenSpan), new(selection.SourcePointer, options.EntitySet, mappings, key), diagnostics.AsReadOnly());
        }

        private JsonElement WriteTypedDefaults(ReadOnlySpan<byte> content)
        {
            // CsdlWriter 8.4 writes DefaultValueString as a JSON string for every EDM type.
            // Restore only the validated number and Boolean literals, including nested complex types.
            JsonNode? csdl = null;
            foreach (var element in model.SchemaElements)
            {
                if (element is not IEdmStructuredType type)
                    continue;
                foreach (var property in type.DeclaredProperties.OfType<IEdmStructuralProperty>())
                {
                    if (property.DefaultValueString is not { } literal || property.Type.PrimitiveKind()
                        is not (EdmPrimitiveTypeKind.Int64 or EdmPrimitiveTypeKind.Decimal or EdmPrimitiveTypeKind.Boolean))
                        continue;
                    csdl ??= JsonNode.Parse(content)!;
                    csdl[element.Namespace]![element.Name]![property.Name]!["$DefaultValue"] = JsonNode.Parse(literal);
                }
            }
            return csdl is null ? JsonElement.Parse(content) : JsonSerializer.SerializeToElement(csdl);
        }

        private void ValidateInput()
        {
            if (options.SourceDialect is not (Draft202012 or Draft7))
                Error("unsupported_source_dialect", "", "Select JSON Schema 2020-12 or Draft 7.");
            if (!string.Equals(options.DestinationDialect, Csdl401, StringComparison.Ordinal))
                Error("unsupported_destination_dialect", "", "The destination dialect must be CSDL 4.01.");
            if (string.IsNullOrEmpty(options.Namespace) || !options.Namespace.Split('.').All(IsIdentifier)
                || !IsIdentifier(options.EntityType) || !IsIdentifier(options.EntitySet)
                || (options.BusinessKeySourceName is null && !IsIdentifier(options.GeneratedKeyName)))
                Error("invalid_identifier", "", "The namespace, entity type, entity set and generated key must be EDM identifiers.");
            if (source.ValueKind != JsonValueKind.Object)
            {
                Error("invalid_schema", "", "The source JSON Schema must be an object.");
                return;
            }

            if (source.TryGetProperty("$schema", out var declared) && (declared.ValueKind != JsonValueKind.String
                || !string.Equals(declared.GetString()?.TrimEnd('#'), options.SourceDialect.TrimEnd('#'), StringComparison.Ordinal)))
                Error("dialect_mismatch", "/$schema", "The declared JSON Schema dialect differs from the selected dialect.");

            if (HasErrors)
                return;
            try
            {
                _ = JsonSchema.FromText(source.GetRawText());
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
            {
                Error("invalid_schema", "", ex.Message);
            }
        }

        private bool HasErrors => diagnostics.Any(d => d.Severity == ConversionDiagnosticSeverity.Error);
        private ConversionResult Failure() => new(null, null, null, diagnostics.AsReadOnly());

        private void Error(string code, string pointer, string message) =>
            diagnostics.Add(new(ConversionDiagnosticSeverity.Error, code, pointer, message));

        private void Warning(string code, string pointer, string message) =>
            diagnostics.Add(new(ConversionDiagnosticSeverity.Warning, code, pointer, message));

        private static bool IsIdentifier(string? value) => !string.IsNullOrEmpty(value)
            && (char.IsAsciiLetter(value[0]) || value[0] == '_')
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }
}
