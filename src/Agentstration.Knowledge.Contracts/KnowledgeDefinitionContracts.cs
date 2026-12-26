using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Knowledge.Contracts;

public static class KnowledgeKinds
{
    public const string Knowledge = "Knowledge";
    public const string Version = "KnowledgeVersion";
    public const string Binding = "KnowledgeBinding";
    public const string Instance = "KnowledgeInstance";
}

public sealed record KnowledgeUnitRequirements(IReadOnlyList<StoreOperationRequirement> Operations,
    InitiatorIsolationMode? RequiredIsolation = null, StoreDeletionGuarantee MinimumRemoval = StoreDeletionGuarantee.None);

public sealed record KnowledgeUnitDefinition(string Key, string Description, bool Required, KnowledgeUnitRequirements Requirements);
public sealed record KnowledgeDefinition(string DisplayName, IReadOnlyList<KnowledgeUnitDefinition> Units, string? Description = null, bool Enabled = true)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KnowledgeReleaseManifest? Manifest { get; init; }
}
public sealed record KnowledgeUnit(Guid Uid, KnowledgeUnitDefinition Definition);
public sealed record CreateKnowledgeRequest(string Name, KnowledgeDefinition Definition, ResourceScopeRef? ScopeRef = null,
    ResourceNamespace? Namespace = null)
{
    public IReadOnlyDictionary<string, string>? Tags { get; init; }
}

public sealed record KnowledgeResource : Resource
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<int, KnowledgeMajorState>? MajorStates { get; init; }
    public required KnowledgeDefinition Definition { get; init; }
    public IReadOnlyDictionary<string, Guid> UnitIdentities { get; init; } = new Dictionary<string, Guid>();
}

public sealed record KnowledgeVersionResource : Resource, IImmutableResource
{
    public required ScopedResourceAddress Knowledge { get; init; }
    public required Guid KnowledgeUid { get; init; }
    public required string Version { get; init; }
    public required string Digest { get; init; }
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public required IReadOnlyList<KnowledgeUnit> Units { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KnowledgeReleaseManifest? Manifest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<KnowledgeReleaseComponent>? Components { get; init; }
    public required DateTimeOffset PublishedAt { get; init; }
}

public sealed record KnowledgeVersionReference(ScopedResourceAddress Address, Guid Uid, string Digest);
