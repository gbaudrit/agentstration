using System.Data;
using System.Text.Json;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

public sealed partial class PostgreSqlResourceStore : IProjectionStoreProducerRebindStore
{
    public async Task<StoredResource<ProjectionResource>> RebindProducerAsync(ScopedResourceAddress projection,
        StoredResource<ProjectionResource> previous, ProjectionResource successor, ProjectionStoreProducerPin pin,
        CancellationToken cancellationToken)
    {
        await using var strategyContext = await contextFactory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(token => RebindProducerCoreAsync(projection, previous, successor, pin, token), cancellationToken);
    }

    private async Task<StoredResource<ProjectionResource>> RebindProducerCoreAsync(ScopedResourceAddress projection,
        StoredResource<ProjectionResource> previous, ProjectionResource successor, ProjectionStoreProducerPin pin,
        CancellationToken cancellationToken)
    {
        EnsureCanWrite(projection.ScopeRef);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var scope = await RequireScopeAsync(context, projection.ScopeRef, cancellationToken);
        var projectionRow = await ReadDefinitionForWriteAsync(context, scope.Id, projection.Kind, previous.Value.Uid, cancellationToken);
        var storeRow = await ReadDefinitionForWriteAsync(context, scope.Id, pin.Address.Kind, pin.StoreUid, cancellationToken);
        if (projectionRow is null || projectionRow.ETag != previous.ETag || projectionRow.Name != projection.Name
            || projectionRow.Namespace != projection.Namespace.Value || storeRow is null || storeRow.ETag != pin.PreviousETag
            || storeRow.Name != pin.Address.Name || storeRow.Namespace != pin.Address.Namespace.Value)
            throw new ResourceConcurrencyException("The approved Projection or Store revision has changed.");

        var currentProjection = ApplySystemState(DeserializeValue<ProjectionResource>(projectionRow), projectionRow.Uid,
            projection.ScopeRef, projectionRow.ETag);
        var currentStore = ApplySystemState(DeserializeValue<StoreResource>(storeRow), storeRow.Uid, projection.ScopeRef, storeRow.ETag);
        await EnsureManagedMutationAsync(projection, currentProjection.Governance, cancellationToken);
        var rebound = ProjectionStoreProducerRebind.Prepare(projection, currentProjection, successor, currentStore, pin,
            governanceContext.GetBootstrapApplication(projection));
        var storeETag = NewETag();
        var projectionETag = NewETag();
        var updatedAt = timeProvider.GetUtcNow();
        var nextStore = ApplySystemState(rebound, storeRow.Uid, projection.ScopeRef, storeETag);
        var nextProjection = ApplySystemState(successor with
        {
            PackVariantReceipt = successor.PackVariantReceipt! with { StoreProducer = new(pin, storeETag) }
        }, projectionRow.Uid, projection.ScopeRef, projectionETag);
        storeRow.Payload = JsonSerializer.Serialize(nextStore, JsonOptions);
        storeRow.ETag = storeETag;
        storeRow.UpdatedAt = updatedAt;
        projectionRow.Payload = JsonSerializer.Serialize(nextProjection, JsonOptions);
        projectionRow.ETag = projectionETag;
        projectionRow.UpdatedAt = updatedAt;
        await SaveAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await AuditReconciliationAsync(currentProjection.Governance, cancellationToken);
        await AuditReconciliationAsync(currentStore.Governance, cancellationToken);
        return new(nextProjection, projectionETag, updatedAt);
    }
}
