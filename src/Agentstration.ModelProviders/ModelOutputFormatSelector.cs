using System.Text.Json;
using Agentstration.Models;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Microsoft.Extensions.AI;

namespace Agentstration.ModelProviders;

public static class ModelOutputFormatSelector
{
    public static ModelOutputSelection Apply(ChatOptions options, ResolvedDataContract? contract,
        ModelChatClientMetadata? model, bool streaming, bool hasTools, bool orchestration = false)
    {
        options.ResponseFormat = null;
        options.AdditionalProperties?.Remove("json_schema_strict");
        if (contract is null || !DataContracts.ExpectsJson(contract)) return Result("text");

        // A Tool result can be followed by another Tool call in the same turn.
        if (hasTools) return Result("portable", "toolsAvailable");
        if (orchestration) return Result("portable", "orchestrationTurn");
        if (model?.Specification?.Features.StructuredOutput is not { Support: ModelFeatureSupport.Native } support
            || model.ProviderCapabilities?.StructuredOutput.Support != CapabilitySupport.Native
            || model.AdapterCapabilities?.StructuredOutput.Support != CapabilitySupport.Native)
            return Result("portable", "capabilityUnavailable");

        // Formats below are those mapped by the concrete adapters. An extension's manifest
        // can narrow their availability for a particular model or deployment.
        var objectOnly = contract.Schema is { } objectSchema && SchemaType(objectSchema) == "object";
        if (contract.Schema is { } schema && support.Formats.TryGetValue(ModelStructuredOutputFormat.JsonSchema, out var format))
        {
            var useSchema = model.ContributionId switch
            {
                "llamacpp" => !streaming && Compatible(schema, strict: false),
                "microsoft-foundry" => !streaming && objectOnly && Compatible(schema, strict: format.SupportsStrict == true),
                _ => false
            };
            if (useSchema)
            {
                var strict = model.ContributionId == "microsoft-foundry" && format.SupportsStrict == true;
                options.ResponseFormat = ChatResponseFormat.ForJsonSchema(schema, "agentstration_output");
                if (strict)
                {
                    options.AdditionalProperties ??= [];
                    options.AdditionalProperties["json_schema_strict"] = true;
                }
                return Result("jsonSchema", strict: strict);
            }
        }

        if (objectOnly && model.ContributionId is ("ollama" or "microsoft-foundry")
            && (!streaming || model.ContributionId == "ollama" && model.Specification.Features.Streaming?.Support == ModelFeatureSupport.Native
                && model.ProviderCapabilities.Streaming.Support == CapabilitySupport.Native
                && model.AdapterCapabilities.Streaming.Support == CapabilitySupport.Native)
            && support.Formats.ContainsKey(ModelStructuredOutputFormat.JsonObject))
        {
            options.ResponseFormat = ChatResponseFormat.Json;
            return Result("jsonObject");
        }

        return Result("portable", streaming ? "streamingCompatibility" : "formatCompatibility");

        ModelOutputSelection Result(string format, string? reason = null, bool strict = false) =>
            new(format, reason, contract?.Origin, contract?.Digest, contract?.MediaType, strict);
    }

    private static string? SchemaType(JsonElement schema) => schema.ValueKind == JsonValueKind.Object
        && schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;

    private static bool Compatible(JsonElement schema, bool strict) =>
        schema.GetRawText().Length <= 16_384 && CompatibleNode(schema, strict, 0);

    private static bool CompatibleNode(JsonElement schema, bool strict, int depth)
    {
        if (depth > 8 || SchemaType(schema) is not ("object" or "array" or "string" or "number" or "integer" or "boolean" or "null")) return false;
        foreach (var keyword in schema.EnumerateObject())
        {
            if (keyword.Name is "type" or "title" or "description" or "required" or "enum") continue;
            if (keyword.Name == "additionalProperties" && keyword.Value.ValueKind == JsonValueKind.False) continue;
            if (keyword.Name == "items" && CompatibleNode(keyword.Value, strict, depth + 1)) continue;
            if (keyword.Name == "properties" && keyword.Value.ValueKind == JsonValueKind.Object
                && keyword.Value.EnumerateObject().All(property => CompatibleNode(property.Value, strict, depth + 1))) continue;
            return false;
        }

        if (SchemaType(schema) == "array") return schema.TryGetProperty("items", out _);
        if (!strict || SchemaType(schema) != "object") return true;
        if (!schema.TryGetProperty("additionalProperties", out var additional) || additional.ValueKind != JsonValueKind.False
            || !schema.TryGetProperty("properties", out var properties)) return false;
        return !properties.EnumerateObject().Any() || schema.TryGetProperty("required", out var required)
            && required.ValueKind == JsonValueKind.Array
            && properties.EnumerateObject().All(property => required.EnumerateArray().Any(item => item.GetString() == property.Name));
    }
}
