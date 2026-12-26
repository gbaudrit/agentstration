using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Tools;

public sealed record ToolResourceInput(string Path, string Role, string Kind);
public sealed record ToolBoundResource(ScopedResourceAddress Address, Guid Uid);

/// <summary>Projects resource-supplied values using the same rules as published Relay inputs.</summary>
public static class BoundToolArguments
{
    public static JsonElement PublicSchema(JsonElement source, IReadOnlyList<ToolResourceInput> inputs) =>
        ToolRelayArguments.PublicSchema(source, inputs.Select(input =>
            (ToolArgumentBinding)new LiteralToolArgumentBinding { Path = input.Path, Value = JsonSerializer.SerializeToElement(Guid.Empty) }).ToArray());

    public static JsonElement Bind(JsonElement caller, JsonElement source, IReadOnlyList<ToolResourceInput> inputs,
        IReadOnlyDictionary<string, ToolBoundResource> roles)
    {
        var bound = new List<ToolArgumentBinding>(inputs.Count);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            if (!roles.TryGetValue(input.Role, out var resource) || resource.Address.Kind != input.Kind || resource.Uid == Guid.Empty)
                throw new ToolDefinitionValidationException("tool_binding_target_unavailable",
                    "The operation requires an authorized resource for each protected input role.");
            var value = JsonSerializer.SerializeToElement(resource.Uid);
            if (!values.TryAdd(input.Path, value))
                throw new ToolDefinitionValidationException("tool_definition_binding_invalid", "Protected input paths must be unique.");
            bound.Add(new LiteralToolArgumentBinding { Path = input.Path, Value = value });
        }
        return ToolRelayArguments.Reconstruct(caller, bound, values, source);
    }
}
