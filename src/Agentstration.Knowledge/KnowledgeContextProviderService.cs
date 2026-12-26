using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Knowledge;

public sealed class KnowledgeContextProviderService(KnowledgeBindingService bindings, IKnowledgeUnitOperationTools tools,
    IResourceScopeOperations scopes, IResourceStore resources, TimeProvider clock)
{
    public async Task<KnowledgeContextProviderPublication> PublishAsync(ScopedResourceAddress address,
        KnowledgeContextProviderDefinition definition, string? etag, CancellationToken ct)
    {
        var stored = await bindings.GetAsync(address, ct);
        if (etag is null || stored.ETag != etag)
            throw new ResourceConcurrencyException("Refresh the Knowledge binding before publishing a Context Provider.");
        var binding = stored.Value;
        return await scopes.WriteAsync(binding, address.ScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var compiled = await CompileAsync(binding, definition, token);
            if (binding.ContextProviderPublications.SingleOrDefault(item => item.Digest == compiled.Digest) is { } retained)
                return retained;
            if (binding.ContextProviderPublications.Count >= 128)
                throw Invalid("The binding reached its retained Context Provider limit.");
            await resources.PutExactAsync(address.ScopeRef, binding with
            { ContextProviderPublications = [.. binding.ContextProviderPublications, compiled] }, etag, false, token);
            return compiled;
        }, ct);
    }

    public async Task<KnowledgeContextProviderPublication> ResolveAsync(KnowledgeBindingResource binding, string digest, CancellationToken ct)
    {
        var published = binding.ContextProviderPublications.SingleOrDefault(item => item.Digest == digest && item.BindingGeneration == binding.Generation)
            ?? throw Invalid("The exact Context Provider publication is unavailable.");
        var current = await CompileAsync(binding, published.Definition, ct);
        return current.Digest == published.Digest ? published : throw Invalid("The Context Provider operation changed after publication.");
    }

    private async Task<KnowledgeContextProviderPublication> CompileAsync(KnowledgeBindingResource binding,
        KnowledgeContextProviderDefinition definition, CancellationToken ct)
    {
        if (definition is null || !KnowledgeToolNames.ValidName(definition.Name) || definition.Operation is null
            || definition.Arguments.ValueKind != JsonValueKind.Object || definition.MaximumBytes is < 1 or > 65_536
            || Encoding.UTF8.GetByteCount(definition.Arguments.GetRawText()) > ToolRelayArguments.MaximumPayloadLength)
            throw Invalid("Choose a bounded mapping for one governed operation.");
        var unit = binding.Definition.Units.SingleOrDefault(item => item.UnitUid == definition.UnitUid);
        if (unit is null || !unit.Operations.Contains(definition.Operation)
            || unit.DataSource is not null && definition.Operation.Operation == "acquire"
            || definition.Operation.Profile == "asc.store/1"
            || definition.Operation.Operation.StartsWith("store.", StringComparison.Ordinal))
            throw Invalid("The selected operation is not allowed for this Knowledge unit.");
        var (version, _) = await bindings.ValidateAsync(binding, ct);
        var source = await tools.DescribeAsync(binding, unit, definition.Operation, ct)
            ?? throw Invalid("The exact Context Provider source is unavailable.");
        ValidateMappings(definition, source.CallerSchema, source.OutputSchema);
        var adopted = KnowledgeDefinitionService.Reference(version);
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { binding.Uid, binding.Generation, adopted, definition, source }, JsonSerializerOptions.Web)));
        return new(digest, binding.Generation, adopted, definition, source, clock.GetUtcNow());
    }

    public static void ValidateMappings(KnowledgeContextProviderDefinition definition, JsonElement input, JsonElement? output)
    {
        try
        {
            ToolRelayArguments.ValidateCaller(definition.Arguments, []);
            ToolInputSchemaValidator.Validate(input, definition.Arguments);
            if (output is not { ValueKind: JsonValueKind.Object } schema || definition.OutputPointer is null)
                throw Invalid("A declared output schema is required for a Context Provider.");
            if (definition.OutputPointer.Length != 0)
                foreach (var segment in ToolRelayArguments.Segments(definition.OutputPointer))
                {
                    if (Reserved(segment)
                        || !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object
                        || !properties.TryGetProperty(segment, out schema) || schema.ValueKind != JsonValueKind.Object
                        || schema.TryGetProperty("writeOnly", out var writeOnly) && writeOnly.ValueKind == JsonValueKind.True)
                        throw Invalid("Select a declared, readable content output.");
                }
            if (!schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || type.GetString() is not ("string" or "array" or "object"))
                throw Invalid("The selected context output must be declared content.");
        }
        catch (Exception exception) when (exception is ToolInputValidationException or ToolDefinitionValidationException)
        { throw Invalid("The supplied mapping does not satisfy the public operation schema."); }
    }

    public static string Project(KnowledgeContextProviderDefinition definition, JsonElement result) =>
        Project(definition.OutputPointer, definition.MaximumBytes, result);

    public static string Project(string outputPointer, int maximumBytes, JsonElement result)
    {
        if (outputPointer.Length != 0)
            foreach (var segment in ToolRelayArguments.Segments(outputPointer))
            {
                if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty(segment, out result))
                    throw Invalid("A required context contribution is missing.");
            }
        if (HasProtectedOutput(result, 0))
            throw Invalid("A context contribution includes protected resource material.");
        var text = result.ValueKind switch
        {
            JsonValueKind.String => result.GetString(),
            JsonValueKind.Array or JsonValueKind.Object => result.GetRawText(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > maximumBytes)
            throw Invalid("A required context contribution is missing or exceeds its bound.");
        return text;
    }

    private static bool HasProtectedOutput(JsonElement element, int depth) => depth > 16 || (element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(property => Reserved(property.Name) || HasProtectedOutput(property.Value, depth + 1)),
        JsonValueKind.Array => element.EnumerateArray().Any(item => HasProtectedOutput(item, depth + 1)),
        _ => false
    });

    private static bool Reserved(string member) => member is "storeUid" or "storageUid" or "locator" or "physicalReference"
        or "bindingToken" or "lease" or "credentials";

    private static KnowledgeProjectionException Invalid(string message) => new("knowledge_context_provider_invalid", message);
}
