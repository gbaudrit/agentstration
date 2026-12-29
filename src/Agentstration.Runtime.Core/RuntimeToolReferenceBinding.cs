using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public static class RuntimeToolReferenceBinding
{
    public static bool IsDeferredPlaceholder(JsonElement schema, JsonElement value) =>
        value.ValueKind == JsonValueKind.String && TryGetAlias(value.GetString()!, out _) && AcceptsReference(schema);

    public static async Task<RuntimeToolResolvedInput> ResolveAsync(
        RuntimeReferenceRegistry? registry, RuntimeReferenceRun run, RuntimeExecutionToolMaterial tool,
        JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (arguments is not { } input || !MayContainReference(input.GetRawText()))
            return new(arguments, []);

        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        var output = await RuntimeReferenceJson.MapStringsAsync(input, tool.InputSchema,
            async (text, schema, _, token) =>
            {
                if (!HasReferenceSyntax(text)) return text;
                if (registry is null || !TryGetAlias(text, out var alias) || !AcceptsReference(schema))
                    throw Unavailable();

                if (!resolved.TryGetValue(alias, out var value))
                {
                    value = await registry.ResolveAsync(run, alias, token) ?? throw Unavailable();
                    resolved.Add(alias, value);
                }
                return value;
            }, cancellationToken);
        if (output.GetRawText().Length > 2 * 1024 * 1024)
            throw new RuntimeGovernedOperationException("reference_input_limit", "The resolved Tool input exceeds the allowed size.");
        return new(output, resolved.Values.Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray());
    }

    private static bool AcceptsReference(JsonElement? schema) =>
        RuntimeReferenceJson.Property(schema, "x-agentstration.acceptReference") is { ValueKind: JsonValueKind.True }
        && (RuntimeReferenceJson.ReadString(schema, "type") == "string"
            || RuntimeReferenceJson.Property(schema, "type") is { ValueKind: JsonValueKind.Array } types
                && types.EnumerateArray().Any(type => type.ValueKind == JsonValueKind.String && type.GetString() == "string"));

    private static bool TryGetAlias(string text, out string alias)
    {
        alias = "";
        if (text.Length != 38 || !text.StartsWith("[[v:", StringComparison.Ordinal)
            || !text.EndsWith("]]", StringComparison.Ordinal) || !Guid.TryParseExact(text.AsSpan(4, 32), "N", out _))
            return false;
        alias = text[4..^2];
        return true;
    }

    private static bool HasReferenceSyntax(string text) => text.Contains("[[v:", StringComparison.Ordinal)
        || text.Contains("[[p:", StringComparison.Ordinal) || text.Contains("[[s:", StringComparison.Ordinal)
        || text.Contains("[[d:", StringComparison.Ordinal);

    private static bool MayContainReference(string text) => HasReferenceSyntax(text)
        || text.Contains("\\u005B", StringComparison.OrdinalIgnoreCase);

    private static RuntimeGovernedOperationException Unavailable() =>
        new("reference_not_allowed", "The Tool argument contains an unavailable or disallowed reference.");
}

public sealed class RuntimeToolResolvedInput
{
    private readonly string[] resolvedValues;

    internal RuntimeToolResolvedInput(JsonElement? arguments, string[] resolvedValues)
    {
        Arguments = arguments;
        this.resolvedValues = resolvedValues;
    }

    public JsonElement? Arguments { get; }
    public bool Resolved => resolvedValues.Length != 0;

    public async Task<JsonElement?> ProtectOutputAsync(JsonElement? output, CancellationToken cancellationToken)
    {
        if (!Resolved || output is not { } value) return output;
        return await RuntimeReferenceJson.MapStringsAsync(value, null,
            (text, _, _, token) =>
            {
                foreach (var resolved in resolvedValues)
                {
                    token.ThrowIfCancellationRequested();
                    text = text.Replace(resolved, RuntimeReferenceDelivery.UnavailableValue, StringComparison.Ordinal);
                }
                return ValueTask.FromResult(text);
            }, cancellationToken);
    }
}
