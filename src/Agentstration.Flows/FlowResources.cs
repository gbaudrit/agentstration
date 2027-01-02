using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Flows;

public static class FlowResourceKinds
{
    public const string Flow = "Flow";
}

public sealed record FlowResource(
    ResourceScopeRef ScopeRef,
    FlowId Id,
    string Name,
    string? Description,
    string Version,
    bool Enabled,
    string? ActiveVersion,
    FlowDefinition Definition,
    IReadOnlyDictionary<string, string> Metadata,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? DisplayName = null,
    FlowGraphDefinition? Graph = null)
{
    public Guid Uid { get; init; } = Guid.NewGuid();

    // Joined at read time. Neither field belongs in the executable definition document.
    [JsonIgnore]
    public ResourceMetadata ResourceMetadata { get; init; } = new() { Name = Id.Value, Namespace = Id.Namespace };
    [JsonIgnore]
    public string MetadataETag { get; init; } = string.Empty;
    public ResourceGovernance Governance { get; init; } = ResourceGovernance.User;
}

public sealed record FlowVersion(
    ResourceScopeRef ScopeRef,
    FlowId FlowId,
    string Version,
    string? Description,
    FlowDefinition Definition,
    IReadOnlyDictionary<string, string> Metadata,
    DateTimeOffset PublishedAt,
    FlowGraphDefinition? Graph = null,
    string? DefinitionHash = null,
    string? ReleaseNotes = null,
    IReadOnlyDictionary<string, SchemaBindingSnapshot>? SchemaBindings = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ResourceUid { get; init; }
    public ResourceGovernance Governance { get; init; } = ResourceGovernance.User;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowPackVariantPublication? PackVariantPublication { get; init; }
}

public sealed record FlowPackVariantPublication(Guid ApplicationId, string ActionKey, string SourceVersion, string SourceETag);
