using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Knowledge;

public interface IProjectionStoreProducerRebindStore
{
    Task<StoredResource<ProjectionResource>> RebindProducerAsync(ScopedResourceAddress projection, StoredResource<ProjectionResource> previous,
        ProjectionResource successor, ProjectionStoreProducerPin pin, CancellationToken cancellationToken);
}

public static class ProjectionStoreProducerRebind
{
    public static StoreResource Prepare(ScopedResourceAddress address, ProjectionResource previous, ProjectionResource successor,
        StoreResource store, ProjectionStoreProducerPin pin, ResourceBootstrapApplication? application)
    {
        if (address.ScopeRef.Kind != ResourceScopeKind.Workspace || address.Kind != ProjectionKinds.Projection
            || previous.Address != address.Address || successor.Address != previous.Address
            || previous.ScopeRef != address.ScopeRef || successor.ScopeRef != address.ScopeRef || previous.Uid != successor.Uid
            || previous.Generation >= long.MaxValue || successor.Generation != previous.Generation + 1
            || previous.Governance.ManagedBy is not { Kind: ResourceManagementAuthorityKind.PackInstallation } manager
            || successor.Governance != previous.Governance || store.Governance.ManagedBy != manager
            || store.Governance.Origin != previous.Governance.Origin
            || application is null || application.TargetScope != address.ScopeRef || application.ApplicationId == Guid.Empty
            || successor.PackVariantReceipt is not { StoreProducer: null } receipt || receipt.ApplicationId != application.ApplicationId
            || receipt.PreviousETag != previous.ETag || string.IsNullOrWhiteSpace(receipt.ActionKey)
            || previous.Definition.ProjectionFlow is not { UseActiveVersion: false } source || source.Version == receipt.FlowVersion
            || !KnowledgeDefinitionSemantics.ExecutionEquals(successor.Definition,
                previous.Definition with { ProjectionFlow = source with { Version = receipt.FlowVersion } })
            || previous.Definition.StructuredOutput is not { } target || target.Destination.Address != pin.Address
            || store.Uid != pin.StoreUid || store.Generation != pin.StoreGeneration)
            throw new ResourceConcurrencyException("The approved Projection Store producer evidence has changed.");

        return StoreProducerPolicy.RebindProjection(store, pin.BindingUid, new(address, previous.Uid, previous.Generation),
            new(address, successor.Uid, successor.Generation), target);
    }
}
