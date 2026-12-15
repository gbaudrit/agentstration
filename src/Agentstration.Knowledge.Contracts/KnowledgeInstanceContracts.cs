using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Knowledge.Contracts;

public sealed record KnowledgeInstanceUnit(Guid UnitUid, KnowledgeUnitReadiness TargetKind, bool Ready,
    KnowledgeDataSourceReference? DataSource = null, BorrowedStoreReference? Store = null,
    StoreProfileVersionReference? StoreProfile = null);

public sealed record KnowledgeInstanceResource : Resource
{
    public required ScopedResourceAddress Binding { get; init; }
    public required long BindingGeneration { get; init; }
    public required KnowledgeBindingDefinition Configuration { get; init; }
    public required InstanceResolutionKey ResolutionKey { get; init; }
    public IReadOnlyList<KnowledgeInstanceUnit> Units { get; init; } = [];
    public IReadOnlyList<BorrowedStoreReference> PendingReferenceReleases { get; init; } = [];
}

public sealed record KnowledgeInstanceView(Guid Uid, ScopedResourceAddress Address, KnowledgeVersionReference Version,
    ProvisioningState State, IReadOnlyList<KnowledgeInstanceUnit> Units);
