using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Bootstrap;

internal static class RuntimeReferenceBootstrapManifest
{
    internal const string DefaultsKind = "RuntimeReferenceDefaults";
    internal const string RuleKind = "RuntimeReferenceRule";
    internal const string PolicyKind = "RuntimeReferencePolicy";

    internal static BuiltinsDefaults Defaults(BootstrapResourceDocument document)
    {
        ValidateNamespace(document);
        Properties(document.Definition, "builtins");
        if (!document.Definition.TryGetProperty("builtins", out var builtins))
            throw Invalid();
        Properties(builtins, "defaultEnabled", "enabled");
        var defaults = Boolean(builtins, "defaultEnabled");
        var enforced = Boolean(builtins, "enabled");
        if (defaults.HasValue && enforced.HasValue) throw Invalid();
        return new(defaults ?? true, enforced);
    }

    internal static ReferenceRuleDefinition Rule(BootstrapResourceDocument document)
    {
        ValidateNamespace(document);
        Properties(document.Definition, "displayName", "detector", "priority");
        var id = Identifier(document.Metadata.Name);
        if (id.StartsWith("builtin.", StringComparison.OrdinalIgnoreCase))
            throw new BootstrapReferenceException("bootstrap_reference_reserved_id", id);
        if (!document.Definition.TryGetProperty("detector", out var detector))
            throw Invalid(id);
        Properties(detector, "type", "pattern");
        if (String(detector, "type") != "regex") throw Invalid(id);
        var priority = 100;
        if (document.Definition.TryGetProperty("priority", out var configured)
            && (configured.ValueKind != JsonValueKind.Number || !configured.TryGetInt32(out priority)))
            throw Invalid(id);
        return new(id, String(document.Definition, "displayName"), String(detector, "pattern"), priority);
    }

    internal static ReferenceRulePolicy Policy(BootstrapResourceDocument document)
    {
        ValidateNamespace(document);
        Properties(document.Definition, "ruleId", "enabled", "contexts");
        var id = Identifier(String(document.Definition, "ruleId"));
        var activation = Boolean(document.Definition, "enabled");
        if (!document.Definition.TryGetProperty("contexts", out var contexts)) return new(id, activation);
        Properties(contexts, "toolResults", "knowledge", "contextProviders", "flowInputs", "userMessages", "history");
        var choices = new Dictionary<ReferenceOrigin, bool>();
        foreach (var context in contexts.EnumerateObject())
        {
            if (!Enum.TryParse<ReferenceOrigin>(context.Name, ignoreCase: true, out var origin)
                || context.Value.ValueKind != JsonValueKind.String)
                throw Invalid(id);
            switch (context.Value.GetString())
            {
                case "enforce": choices.Add(origin, true); break;
                case "exclude": choices.Add(origin, false); break;
                case "inherit": break;
                default: throw Invalid(id);
            }
        }
        return new(id, activation, choices);
    }

    private static void Properties(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!names.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw Invalid();
    }

    private static bool? Boolean(JsonElement element, string property) =>
        !element.TryGetProperty(property, out var value) ? null : value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Invalid()
        };

    private static string String(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text : throw Invalid();

    private static string Identifier(string value) =>
        value.Length is > 0 and <= 128 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_')
            ? value : throw Invalid();

    private static void ValidateNamespace(BootstrapResourceDocument document)
    {
        if (document.Metadata.Namespace != ResourceNamespace.Default) throw Invalid();
    }

    private static BootstrapReferenceException Invalid(string? ruleId = null) =>
        new("bootstrap_reference_manifest_invalid", ruleId);
}

internal sealed record BuiltinsDefaults(bool DefaultEnabled, bool? Enabled)
{
    internal string Fingerprint() => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));

    internal bool Matches(ReferencePolicyLayer layer) =>
        layer.BuiltinsDefaultEnabled == DefaultEnabled && layer.BuiltinsEnabled == Enabled;

    internal ReferencePolicyLayer Apply(ReferencePolicyLayer layer) => layer with
    {
        BuiltinsDefaultEnabled = DefaultEnabled,
        BuiltinsEnabled = Enabled
    };
}

internal sealed class BootstrapReferenceException(string code, string? ruleId = null, ResourceScopeRef? owner = null)
    : InvalidOperationException(string.Join(":", new[] { code, ruleId, owner?.Value }.Where(value => value is not null)))
{
    internal string Code { get; } = code;
}
