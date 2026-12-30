using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement;

/// <summary>Resolves exact native metadata after authorizing use from the consumer. Missing and denied references return null.</summary>
public interface IResourceManifestBindingReferenceResolver
{
    Task<ResourceIdentitySnapshot?> ResolveAsync(
        ScopedResourceAddress consumer, ResourceManifestBindingReference reference, CancellationToken cancellationToken);
}

/// <summary>Authorizes the use of an exact declaration already verified for a proposed target.</summary>
public interface IResourceManifestBindingDeclarationResolver
{
    Task<bool> IsDeclaredAsync(ScopedResourceAddress consumer, ResourceManifestBindingReference reference,
        CancellationToken cancellationToken);
}

public sealed record ResourceManifestBindingEvidence(string Name, ResourceManifestBindingKind Kind,
    JsonElement? Literal = null, ResourceIdentitySnapshot? Native = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResourceManifestBindingReference? DeclaredReference { get; init; }
}

public sealed record PreparedResourceManifestBindings(
    BootstrapResourceDocument Document, ScopedResourceAddress Target,
    IReadOnlyList<ResourceManifestBindingEvidence> Bindings, string EvidenceDigest);

public sealed record PreparedSymbolicManifestBindings(BootstrapResourceDocument Document, string EvidenceDigest);

/// <summary>Prepares a verified unit for native validation without updating its catalog proof or applying effects.</summary>
public sealed class ResourceManifestBindingPreparer(
    ResourceManifestCatalogReader reader, IResourceManifestBindingReferenceResolver? references = null)
{
    private const string EvidenceFormat = "agentstration-manifest-bindings-v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<PreparedResourceManifestBindings> PrepareAsync(
        CatalogResourceManifest manifest, ResourceScopeRef target,
        IReadOnlyList<ResourceManifestBindingSelection>? profileOverrides,
        IReadOnlyList<ResourceManifestBindingSelection>? operatorSelections, CancellationToken cancellationToken = default) =>
        PrepareAsync(manifest, target, profileOverrides, operatorSelections, declarations: null, cancellationToken);

    /// <summary>Allows a verified logical dependency in graph preparation while keeping its native identity unresolved.</summary>
    public Task<PreparedResourceManifestBindings> PrepareForGraphAsync(CatalogResourceManifest manifest, ResourceScopeRef target,
        IReadOnlyList<ResourceManifestBindingSelection>? profileOverrides,
        IReadOnlyList<ResourceManifestBindingSelection>? operatorSelections,
        IResourceManifestBindingDeclarationResolver declarations, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        return PrepareAsync(manifest, target, profileOverrides, operatorSelections, declarations, cancellationToken);
    }

    /// <summary>Validates authored choices and emits references without resolving a physical destination or native identity.</summary>
    public PreparedSymbolicManifestBindings PrepareSymbolic(CatalogResourceManifest manifest,
        IReadOnlyList<ResourceManifestBindingSelection>? profileOverrides,
        IReadOnlyList<ResourceManifestBindingSelection>? operatorSelections)
    {
        var resource = reader.ReadForPreparation(manifest, out var uses);
        var chosen = Choose(uses, profileOverrides, operatorSelections);
        var values = chosen.ToDictionary(pair => pair.Slot.Name, pair => pair.Value, StringComparer.Ordinal);
        var replacements = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        foreach (var use in uses)
        {
            var value = values[use.Slot.Name];
            replacements.Add(use.Path, value?.Reference is { } reference ? NativeReference(resource.Kind, use, reference) : value?.Literal);
        }
        resource = ApplyBindings(resource, replacements);
        var digest = ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(
            new { Format = EvidenceFormat, SymbolicTarget = true, Choices = chosen.Select(pair => new { pair.Slot.Name, pair.Slot.Kind, pair.Value }).ToArray() }, Json));
        return new(resource, digest);
    }

    private async Task<PreparedResourceManifestBindings> PrepareAsync(CatalogResourceManifest manifest, ResourceScopeRef target,
        IReadOnlyList<ResourceManifestBindingSelection>? profileOverrides,
        IReadOnlyList<ResourceManifestBindingSelection>? operatorSelections,
        IResourceManifestBindingDeclarationResolver? declarations, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (target == default)
            throw Invalid("manifest_binding_target_required", "Binding preparation requires an exact target scope.");
        var resource = reader.ReadForPreparation(manifest, out var uses);
        var consumer = new ScopedResourceAddress(target, resource.Metadata.Namespace, resource.Kind, resource.Metadata.Name);
        var chosen = Choose(uses, profileOverrides, operatorSelections);

        var evidence = new List<ResourceManifestBindingEvidence>();
        var replacements = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        var bindingsBySlot = uses.ToLookup(use => use.Slot.Name, StringComparer.Ordinal);
        foreach (var (slot, value) in chosen)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value?.Reference is { } reference)
            {
                var native = await ResolveReferenceAsync(consumer, slot, reference, declarations, cancellationToken);
                foreach (var use in bindingsBySlot[slot.Name])
                    replacements.Add(use.Path, NativeReference(resource.Kind, use, reference));
                evidence.Add(new(slot.Name, slot.Kind, Native: native) { DeclaredReference = native is null ? reference : null });
            }
            else
            {
                foreach (var use in bindingsBySlot[slot.Name])
                    replacements.Add(use.Path, value?.Literal);
                if (value?.Literal is { } literal)
                    evidence.Add(new(slot.Name, slot.Kind, literal.Clone()));
            }
        }
        resource = ApplyBindings(resource, replacements);

        var digest = ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(
            new { Format = EvidenceFormat, Target = consumer, Bindings = evidence }, Json));
        return new(resource, consumer, evidence.AsReadOnly(), digest);
    }

    private static IReadOnlyList<(ResourceManifestBindingSlot Slot, ResourceManifestBindingValue? Value)> Choose(
        IReadOnlyList<ResourceManifestBindingUse> uses, IReadOnlyList<ResourceManifestBindingSelection>? profileOverrides,
        IReadOnlyList<ResourceManifestBindingSelection>? operatorSelections)
    {
        var slots = uses.Select(use => use.Slot).DistinctBy(slot => slot.Name, StringComparer.Ordinal)
            .ToDictionary(slot => slot.Name, StringComparer.Ordinal);
        var profiles = IndexSelections(slots, profileOverrides);
        var selections = IndexSelections(slots, operatorSelections);
        var chosen = new List<(ResourceManifestBindingSlot Slot, ResourceManifestBindingValue? Value)>();
        foreach (var slot in slots.Values.OrderBy(slot => slot.Name, StringComparer.Ordinal))
        {
            var value = selections.GetValueOrDefault(slot.Name) ?? profiles.GetValueOrDefault(slot.Name) ?? slot.Default;
            if (value is null && slot.Required)
                throw Invalid("manifest_binding_required", $"Binding '{slot.Name}' requires a selection.");
            chosen.Add((slot, value));
        }

        return chosen;
    }

    private BootstrapResourceDocument ApplyBindings(BootstrapResourceDocument resource, IReadOnlyDictionary<string, JsonElement?> replacements)
    {
        if (replacements.Count > 0)
        {
            var bound = Replace(resource.Definition, string.Empty, replacements);
            resource = resource with { Definition = JsonSerializer.SerializeToElement(bound, Json) };
            reader.ValidateDefinition(resource, []);
        }

        return resource;
    }

    private static Dictionary<string, ResourceManifestBindingValue> IndexSelections(
        IReadOnlyDictionary<string, ResourceManifestBindingSlot> slots, IReadOnlyList<ResourceManifestBindingSelection>? selections)
    {
        var values = new Dictionary<string, ResourceManifestBindingValue>(StringComparer.Ordinal);
        if (selections is null) return values;
        if (selections.Count > ResourceManifestBindingTemplate.MaximumSlots)
            throw Invalid("manifest_binding_selection_limit", "There are too many selections for a unit manifest.");
        foreach (var selection in selections)
        {
            if (selection?.Name is null || !slots.TryGetValue(selection.Name, out var slot))
                throw Invalid("manifest_binding_selection_unknown", "A selection names a binding the unit manifest does not declare.");
            ResourceManifestBindingTemplate.ValidateValue(slot, selection.Value);
            if (!values.TryAdd(slot.Name, selection.Value))
                throw Invalid("manifest_binding_selection_conflict", $"Binding '{slot.Name}' has multiple selections at the same precedence.");
        }
        return values;
    }

    private async Task<ResourceIdentitySnapshot?> ResolveReferenceAsync(
        ScopedResourceAddress consumer, ResourceManifestBindingSlot slot, ResourceManifestBindingReference reference,
        IResourceManifestBindingDeclarationResolver? declarations, CancellationToken cancellationToken)
    {
        var native = references is null ? null : await references.ResolveAsync(consumer, reference, cancellationToken);
        if (native is null && declarations is not null && reference.ScopeRef == consumer.ScopeRef
            && await declarations.IsDeclaredAsync(consumer, reference, cancellationToken))
            return null;
        if (native is null || native.Uid == Guid.Empty || native.Generation < 1 || string.IsNullOrWhiteSpace(native.ETag)
            || native.ScopeRef != reference.ScopeRef || native.Namespace != reference.Namespace
            || native.Kind != reference.Kind || native.Name != reference.Name
            || reference.Version is not null && native.Version != reference.Version)
            throw Invalid("manifest_binding_reference_unavailable", $"Binding '{slot.Name}' has no usable exact reference from the target scope.");
        return native;
    }

    private JsonElement NativeReference(string kind, ResourceManifestBindingUse use, ResourceManifestBindingReference reference)
    {
        var value = use.Slot.Kind == ResourceManifestBindingKind.SecretReference
            ? JsonSerializer.SerializeToElement(new
            {
                Address = new ResourceAddress(reference.Namespace, reference.Kind, reference.Name),
                reference.ScopeRef
            }, Json)
            : reader.TemplateValidator(kind).WriteReference(use, reference);
        return value.ValueKind == JsonValueKind.Object ? value
            : throw Invalid("manifest_binding_native_reference_unsupported", $"Binding '{use.Slot.Name}' has no native reference representation.");
    }

    private static JsonNode? Replace(JsonElement definition, string path, IReadOnlyDictionary<string, JsonElement?> replacements)
    {
        if (replacements.TryGetValue(path, out var value)) return value is { } binding ? JsonNode.Parse(binding.GetRawText()) : null;
        switch (definition.ValueKind)
        {
            case JsonValueKind.Object:
                var result = new JsonObject();
                foreach (var property in definition.EnumerateObject())
                {
                    var child = ResourceManifestBindingTemplate.ChildPath(path, property.Name);
                    if (!replacements.TryGetValue(child, out var replacement) || replacement is not null)
                        result.Add(property.Name, Replace(property.Value, child, replacements));
                }
                return result;
            case JsonValueKind.Array:
                var array = new JsonArray();
                var index = 0;
                foreach (var item in definition.EnumerateArray())
                {
                    var child = ResourceManifestBindingTemplate.ChildPath(path, index++);
                    if (!replacements.TryGetValue(child, out var replacement) || replacement is not null)
                        array.Add(Replace(item, child, replacements));
                }
                return array;
            default:
                return JsonNode.Parse(definition.GetRawText());
        }
    }

    private static ResourceValidationException Invalid(string code, string message) =>
        ResourceManifestCatalogReader.Invalid(code, message);
}
