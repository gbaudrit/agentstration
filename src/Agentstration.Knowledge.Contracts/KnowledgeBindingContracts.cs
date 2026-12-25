using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Knowledge.Contracts;

public sealed record KnowledgeDataSourceReference(ScopedResourceAddress Address, Guid Uid, long Generation);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record KnowledgeUnitBinding(Guid UnitUid, IReadOnlyList<StoreOperationRequirement> Operations,
    KnowledgeDataSourceReference? DataSource = null, BorrowedStoreReference? ExistingStore = null,
    StoreProfileVersionReference? StoreProfile = null, StoreBindingPolicy? StorePolicy = null,
    ResourceReference? PublishedQueryTool = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResourceReference? PublishedDiscoveryTool { get; init; }
}

public sealed record KnowledgeBindingDefinition(KnowledgeVersionReference Version, StoreBindingPolicy Policy,
    IReadOnlyList<KnowledgeUnitBinding> Units);

public sealed record CreateKnowledgeBindingRequest(string Name, KnowledgeBindingDefinition Definition,
    ResourceScopeRef? ScopeRef = null, ResourceNamespace? Namespace = null);

public sealed record KnowledgeBindingResource : Resource
{
    public required KnowledgeBindingDefinition Definition { get; init; }
    public string? ActiveToolOffer { get; init; }
    public IReadOnlyList<KnowledgeToolOfferPublication> ToolOfferPublications { get; init; } = [];
    public IReadOnlyList<KnowledgeContextProviderPublication> ContextProviderPublications { get; init; } = [];
}

public enum KnowledgeUnitReadiness { Unbound, Direct, Borrowed, NeedsProvisioning }
public sealed record KnowledgeBindingUnitStatus(Guid UnitUid, string Key, bool Required, KnowledgeUnitReadiness Readiness);
public sealed record KnowledgeBindingStatus(bool CanInstantiate, IReadOnlyList<KnowledgeBindingUnitStatus> Units);
