using System.Text.Json;
using System.Text.RegularExpressions;
using Agentstration.Schemas;

namespace Agentstration.Flows.Application;

/// <summary>Conservative compatibility for the bounded JSON contracts used by sequential composition.</summary>
public static class FlowCompositionSchema
{
    public const int MaximumParametersLength = 65_536;

    public static bool IsAssignable(JsonElement output, JsonElement input, int depth = 0)
    {
        if (depth > 12) return false;
        if (input.ValueKind == JsonValueKind.Object && output.ValueKind == JsonValueKind.Object
            && input.GetRawText().Length <= DataContracts.MaximumSchemaCharacters && JsonElement.DeepEquals(output, input))
        {
            try { _ = DataContracts.Declared(input, "composition-identity"); return true; }
            catch (DataContractException) { return false; }
        }
        if (input.ValueKind == JsonValueKind.Object && !input.EnumerateObject().Any()) return output.ValueKind == JsonValueKind.Object;
        // A root type guarantee is sufficient for a receiver without narrower constraints.
        // Nested unions or format annotations cannot invalidate that type implication.
        if (IsSupported(input) && input.TryGetProperty("type", out var expectedType) && expectedType.ValueKind == JsonValueKind.String
            && input.EnumerateObject().All(property => property.Name is "type" or "title" or "description" or "$schema" or "default" or "examples")
            && output.ValueKind == JsonValueKind.Object && output.TryGetProperty("type", out var actual) && actual.ValueKind == JsonValueKind.String)
        {
            var expected = expectedType.GetString();
            return actual.GetString() == expected || actual.GetString() == "integer" && expected == "number";
        }
        return FlowSchemaCompatibility.IsAssignable(output, input, depth);
    }
    public static void ValidateValue(JsonElement schema, JsonElement value, int depth = 0, Func<JsonElement, bool>? isProtectedString = null, bool allowDynamicSchema = false,
        int maximumValueBytes = FlowContentOptions.DefaultMaximumValueBytes)
    {
        if (depth > 12 || !allowDynamicSchema && !IsSupported(schema)) throw Invalid();
        if (JsonSerializer.SerializeToUtf8Bytes(value).Length > maximumValueBytes)
            throw new FlowValidationException("flow_composition_value_too_large", "The composition value exceeds its bounded payload budget.")
            { ContractFailure = new("composition-input", "composition", "$", "value_size", "bounded value", "oversized", Code: "flow_composition_value_too_large") };
        try { DataContracts.Validate(DataContracts.Declared(schema, "composition"), value, "composition-input", isProtectedString: isProtectedString); }
        catch (DataContractException exception)
        { throw new FlowValidationException("flow_composition_value_invalid", exception.Message) { ContractFailure = exception.Failure }; }
    }
    public static bool IsSupported(JsonElement schema, int depth = 0) => FlowSchemaCompatibility.IsSupported(schema, depth);

    private static FlowValidationException Invalid() => new("flow_composition_value_invalid", "A composition value does not satisfy its bounded contract.");
}
