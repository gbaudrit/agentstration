using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public static class RuntimeToolReferenceBinding
{
    public static bool IsDeferredPlaceholder(JsonElement schema, JsonElement value) =>
        value.ValueKind == JsonValueKind.String && TryGetAlias(value.GetString()!, out _) && ReferencePresentationSchema.AcceptsReference(schema);

    public static async Task<RuntimeToolResolvedInput> ResolveAsync(
        RuntimeReferenceRegistry? registry, RuntimeReferenceRun run, RuntimeExecutionToolMaterial tool,
        JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (arguments is not { } input || !MayContainReference(input.GetRawText()))
            return new(arguments, []);

        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        var hasSymbolicInputs = false;
        var output = await RuntimeReferenceJson.MapStringsAsync(input, tool.InputSchema,
            async (text, schema, _, token) =>
            {
                if (!HasReferenceSyntax(text)) return text;
                if (RuntimeSymbolicToolBinding.HasSyntax(text))
                {
                    if (!tool.SupportsSymbolicToolBindings || !RuntimeSymbolicToolBinding.Accepts(schema, text))
                        throw Unavailable();
                    hasSymbolicInputs = true;
                    return text;
                }
                if (registry is null || !TryGetAlias(text, out var alias) || !ReferencePresentationSchema.AcceptsReference(schema))
                    throw Unavailable();

                if (text.StartsWith("[[d:", StringComparison.Ordinal))
                {
                    if (tool.Uid is not { } destination || destination == Guid.Empty) throw Unavailable();
                    var fragment = await registry.ResolveDocumentAsync(run, alias, run.PrincipalId, destination, token)
                        ?? throw Unavailable();
                    // Never cache permission to disclose a second fragment.
                    resolved[alias] = fragment;
                    return fragment;
                }
                if (!resolved.TryGetValue(alias, out var value))
                {
                    value = await registry.ResolveAsync(run, alias, token) ?? throw Unavailable();
                    resolved.Add(alias, value);
                }
                return value;
            }, cancellationToken);
        if (output.GetRawText().Length > 2 * 1024 * 1024)
            throw new RuntimeGovernedOperationException("reference_input_limit", "The resolved Tool input exceeds the allowed size.");
        return new(output, resolved.Values.Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray(), hasSymbolicInputs);
    }

    private static bool TryGetAlias(string text, out string alias)
    {
        alias = "";
        if (text.Length is >= 40 and <= 103 && text.StartsWith("[[d:", StringComparison.Ordinal)
            && text.EndsWith("]]", StringComparison.Ordinal) && text[36] == '/'
            && Guid.TryParseExact(text.AsSpan(4, 32), "N", out _))
        {
            alias = text[4..^2];
            return true;
        }
        if (text.Length != 38 || !text.StartsWith("[[v:", StringComparison.Ordinal)
            || !text.EndsWith("]]", StringComparison.Ordinal) || !Guid.TryParseExact(text.AsSpan(4, 32), "N", out _))
            return false;
        alias = text[4..^2];
        return true;
    }

    private static bool HasReferenceSyntax(string text) => text.Contains("[[v:", StringComparison.Ordinal)
        || RuntimeSymbolicToolBinding.HasSyntax(text)
        || text.Contains("[[d:", StringComparison.Ordinal);

    private static bool MayContainReference(string text) => HasReferenceSyntax(text)
        || text.Contains("\\u005B", StringComparison.OrdinalIgnoreCase);

    private static RuntimeGovernedOperationException Unavailable() =>
        new("reference_not_allowed", "The Tool argument contains an unavailable or disallowed reference.");
}

public sealed class RuntimeToolResolvedInput
{
    private readonly string[] resolvedValues;
    private readonly bool hasSymbolicInputs;

    internal RuntimeToolResolvedInput(JsonElement? arguments, string[] resolvedValues, bool hasSymbolicInputs = false)
    {
        Arguments = arguments;
        this.resolvedValues = resolvedValues;
        this.hasSymbolicInputs = hasSymbolicInputs;
    }

    public JsonElement? Arguments { get; }
    public bool Resolved => hasSymbolicInputs || resolvedValues.Length != 0;

    public async Task<JsonElement?> ProtectOutputAsync(JsonElement? output, CancellationToken cancellationToken)
    {
        if (resolvedValues.Length == 0 || output is not { } value) return output;
        return await RuntimeReferenceJson.MapStringsAsync(value, null,
            (text, _, _, token) =>
            {
                foreach (var resolved in resolvedValues)
                {
                    token.ThrowIfCancellationRequested();
                    text = text.Replace(resolved, RuntimeReferenceDelivery.UnavailableValue, StringComparison.Ordinal);
                }
                return ValueTask.FromResult(text);
            }, cancellationToken, propertyName => resolvedValues.Any(
                resolved => propertyName.Contains(resolved, StringComparison.Ordinal)));
    }
}
