using System.Text;
using System.Text.Json;
using Microsoft.OData.Edm;
using Microsoft.OData.Edm.Csdl;
using Microsoft.OData.Edm.Validation;

namespace Agentstration.Schemas;

/// <summary>Validates standalone CSDL. Provider adoption determines the executable subset.</summary>
public sealed class BuiltinCsdlJsonFormatHandler : ISchemaFormatHandler
{
    public const string Dialect = "4.01";
    public SchemaFormatDescriptor Descriptor { get; } = new(
        SchemaFormatIds.CsdlJson, "CSDL JSON", new("builtin/csdl-json", "1.0"), [Dialect],
        SchemaFormatCapabilities.ValidateDefinition, IsDefault: true);

    public ValueTask<SchemaFormatValidationResult> ValidateDefinitionAsync(
        JsonElement definition, string? dialect, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Parse(definition, dialect, cancellationToken, out _));

    public ValueTask<SchemaFormatValidationResult> ValidateInstanceAsync(
        JsonElement definition, JsonElement instance, string? dialect, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Invalid("$", "csdl_instance_provider_required",
            "CSDL instance validation is part of the selected storage profile."));
    }

    public static SchemaFormatValidationResult Parse(
        JsonElement definition, string? dialect, CancellationToken cancellationToken, out IEdmModel? model)
    {
        cancellationToken.ThrowIfCancellationRequested();
        model = null;
        if (dialect != Dialect)
            return Invalid("$.$Version", "csdl_dialect_unsupported", "An explicit CSDL 4.01 dialect is required.");
        if (definition.ValueKind != JsonValueKind.Object)
            return Invalid("$", "csdl_object_required", "CSDL JSON must be an object.");
        var json = definition.GetRawText();
        if (Encoding.UTF8.GetByteCount(json) > DataContracts.MaximumSchemaCharacters)
            return Invalid("$", "csdl_definition_too_large", "The CSDL definition is too large.");
        if (!definition.TryGetProperty("$Version", out var version) || version.ValueKind != JsonValueKind.String
            || version.GetString() != Dialect)
            return Invalid("$.$Version", "csdl_dialect_mismatch", "The CSDL document version must match the resource dialect.");
        if (definition.TryGetProperty("$Reference", out _))
            return Invalid("$.$Reference", "csdl_external_reference_unsupported", "Publish a standalone model with no external references.");
        if (!ContainsUniqueNames(definition, 0))
            return Invalid("$", "csdl_invalid_shape", "The CSDL document contains duplicate names or exceeds its depth bound.");

        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
            if (!CsdlReader.TryParse(ref reader, out var parsed, out var parseIssues))
                return Diagnostics(parseIssues);
            if (!parsed.Validate(EdmConstants.EdmVersion401, out var validationIssues))
                return Diagnostics(validationIssues);
            cancellationToken.ThrowIfCancellationRequested();
            model = parsed;
            return SchemaFormatValidationResult.Valid;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            return Invalid("$", "csdl_definition_invalid", "The CSDL definition could not be parsed.");
        }
    }

    private static bool ContainsUniqueNames(JsonElement node, int depth)
    {
        if (depth > 32)
            return false;
        if (node.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            return node.EnumerateObject().All(property => names.Add(property.Name) && ContainsUniqueNames(property.Value, depth + 1));
        }
        return node.ValueKind != JsonValueKind.Array || node.EnumerateArray().All(item => ContainsUniqueNames(item, depth + 1));
    }

    private static SchemaFormatValidationResult Diagnostics(IEnumerable<EdmError> errors) =>
        new(errors.Take(16).Select(error => new SchemaFormatValidationIssue(
            error.ErrorLocation?.ToString() ?? "$", "csdl_definition_invalid", error.ErrorMessage)).ToArray());

    private static SchemaFormatValidationResult Invalid(string path, string code, string message) =>
        new([new(path, code, message)]);
}
