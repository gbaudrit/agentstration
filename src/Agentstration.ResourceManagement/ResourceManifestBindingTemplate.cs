using System.Globalization;
using System.Text;
using System.Text.Json;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.ResourceManagement;

internal static class ResourceManifestBindingTemplate
{
    internal const int MaximumSlots = 128;
    private const int MaximumLiteralBytes = 64 * 1024;
    private const string SecretKind = "Secret";

    internal static IReadOnlyList<ResourceManifestBindingUse> ReadUses(
        JsonElement definition, IReadOnlyList<ResourceManifestBindingSlot>? slots)
    {
        if (slots is null || slots.Count is < 1 or > MaximumSlots)
            throw Invalid("manifest_binding_declarations_invalid", "A template must declare a bounded set of named bindings.");
        var declarations = new Dictionary<string, ResourceManifestBindingSlot>(StringComparer.Ordinal);
        foreach (var slot in slots)
        {
            if (slot is null || !Identifier(slot.Name) || !Enum.IsDefined(slot.Kind)
                || (slot.Kind == ResourceManifestBindingKind.Resource
                    ? !Identifier(slot.TargetKind) || slot.TargetKind == SecretKind
                    : slot.TargetKind is not null)
                || !declarations.TryAdd(slot.Name, slot))
                throw Invalid("manifest_binding_declarations_invalid", "Binding declarations must have unique names and compatible types.");
            if (slot.Default is not null) ValidateValue(slot, slot.Default);
        }

        var uses = new List<ResourceManifestBindingUse>();
        Collect(definition, string.Empty, declarations, uses);
        if (uses.Select(use => use.Slot.Name).Distinct(StringComparer.Ordinal).Count() != declarations.Count)
            throw Invalid("manifest_binding_unused", "Every declared binding must be used by the native definition.");
        return uses.AsReadOnly();
    }

    internal static void ValidateValue(ResourceManifestBindingSlot slot, ResourceManifestBindingValue? value)
    {
        var valid = slot.Kind switch
        {
            ResourceManifestBindingKind.Resource => ExactReference(value, slot.TargetKind!),
            ResourceManifestBindingKind.SecretReference => ExactReference(value, SecretKind) && value!.Reference!.Version is null,
            _ => value is { Reference: null, Literal: { } literal } && ValidScalar(slot.Kind, literal)
        };
        if (!valid)
            throw Invalid("manifest_binding_value_invalid", $"Binding '{slot.Name}' requires a value of its declared type.");
    }

    private static bool ExactReference(ResourceManifestBindingValue? value, string kind) =>
        value is { Literal: null, Reference: { } reference }
        && reference.ScopeRef != default && reference.Kind == kind && Identifier(reference.Name)
        && (reference.Version is null || Identifier(reference.Version));

    private static bool ValidScalar(ResourceManifestBindingKind kind, JsonElement literal)
    {
        var matches = kind switch
        {
            ResourceManifestBindingKind.Text => literal.ValueKind == JsonValueKind.String,
            ResourceManifestBindingKind.WholeNumber => literal.ValueKind == JsonValueKind.Number && literal.TryGetInt64(out _),
            ResourceManifestBindingKind.DecimalNumber => literal.ValueKind == JsonValueKind.Number
                && literal.TryGetDouble(out var number) && double.IsFinite(number),
            ResourceManifestBindingKind.Logical => literal.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => false
        };
        return matches && Encoding.UTF8.GetByteCount(literal.GetRawText()) <= MaximumLiteralBytes;
    }

    private static void Collect(JsonElement value, string path, IReadOnlyDictionary<string, ResourceManifestBindingSlot> slots,
        List<ResourceManifestBindingUse> uses)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("binding", out var marker) && !value.EnumerateObject().Skip(1).Any())
            {
                if (path.Length == 0 || marker.ValueKind != JsonValueKind.String || marker.GetString() is not { } name
                    || !slots.TryGetValue(name, out var slot))
                    throw Invalid("manifest_binding_use_invalid", "A whole-value binding must identify a declared native field.");
                if (uses.Count == MaximumSlots)
                    throw Invalid("manifest_binding_use_limit", "The manifest exceeds its limit of native binding positions.");
                uses.Add(new(path, slot));
                return;
            }
            foreach (var property in value.EnumerateObject())
                Collect(property.Value, ChildPath(path, property.Name), slots, uses);
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
                Collect(item, ChildPath(path, index++), slots, uses);
        }
    }

    internal static string ChildPath(string path, string name) =>
        path + "/" + name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    internal static string ChildPath(string path, int index) => path + "/" + index.ToString(CultureInfo.InvariantCulture);

    private static bool Identifier(string? value) =>
        value is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(value[0])
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '+');

    private static ResourceValidationException Invalid(string code, string message) =>
        ResourceManifestCatalogReader.Invalid(code, message);
}
