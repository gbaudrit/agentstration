using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<ResourceManifestBindingKind>))]
public enum ResourceManifestBindingKind
{
    [JsonStringEnumMemberName("string")] Text,
    [JsonStringEnumMemberName("integer")] WholeNumber,
    [JsonStringEnumMemberName("number")] DecimalNumber,
    [JsonStringEnumMemberName("boolean")] Logical,
    [JsonStringEnumMemberName("resource")] Resource,
    [JsonStringEnumMemberName("secretReference")] SecretReference
}

public sealed record ResourceManifestBindingReference(
    ResourceScopeRef ScopeRef, ResourceNamespace Namespace, string Kind, string Name, string? Version = null)
{
    [JsonIgnore]
    public ScopedResourceAddress Address => new(ScopeRef, Namespace, Kind, Name);
}

public sealed record ResourceManifestBindingValue(JsonElement? Literal = null, ResourceManifestBindingReference? Reference = null);

public sealed record ResourceManifestBindingSlot
{
    public required string Name { get; init; }
    public required ResourceManifestBindingKind Kind { get; init; }
    public string? TargetKind { get; init; }
    public bool Required { get; init; } = true;
    public ResourceManifestBindingValue? Default { get; init; }
}

public sealed record ResourceManifestBindingSelection(string Name, ResourceManifestBindingValue Value);

/// <summary>One use of a slot at a JSON pointer relative to the native definition.</summary>
public sealed record ResourceManifestBindingUse(string Path, ResourceManifestBindingSlot Slot);

/// <summary>Validates an immutable template before any operator value or resource is resolved.</summary>
public interface IResourceManifestBindingTemplateValidator : IResourceManifestDefinitionValidator
{
    IReadOnlyList<ResourceManifestDefinitionIssue> ValidateTemplate(
        JsonElement definition, IReadOnlyList<ResourceManifestBindingUse> bindings);

    /// <summary>Encodes an authorized exact reference using the owning family's native field shape.</summary>
    JsonElement WriteReference(ResourceManifestBindingUse binding, ResourceManifestBindingReference reference) => default;
}
