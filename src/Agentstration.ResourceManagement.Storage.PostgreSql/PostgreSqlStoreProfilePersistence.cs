using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

public sealed partial class PostgreSqlResourceStore : IStoreProfilePersistence
{
    public async Task<StoredResource<StoreProfileDefinitionResource>> PutStoreProfileDefinitionAsync(StoreProfileDefinitionResource definition,
        string? expectedETag, CancellationToken cancellationToken)
    {
        var scope = ResolveWriteScopeRef(definition);
        var storage = definition.Definition.Storage;
        if (storage.Storage.ScopeRef.Kind != ResourceScopeKind.Workspace)
            return await PutExactAsync(scope, definition, expectedETag, expectedETag is null, cancellationToken);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            (await PutExactCoreAsync(scope, definition, expectedETag, expectedETag is null, null, token,
                storageDependency: storage)).Resource, cancellationToken);
    }

    public Task<StoredResource<StoreProfileVersionResource>> CreateStoreProfileVersionAsync(StoredResource<StoreProfileDefinitionResource> draft,
        StoreProfileVersionResource publication, CancellationToken cancellationToken)
    {
        var definition = draft.Value;
        if (definition.ScopeRef is not { } scope || publication.ScopeRef != scope || publication.DefinitionUid != definition.Uid
            || publication.Definition != new ScopedResourceAddress(scope, definition.Namespace, definition.Kind, definition.Name)
            || publication.Snapshot.Storage != definition.Definition.Storage)
            throw new ResourceConcurrencyException("The Store profile publication does not match the reviewed draft.");
        return CreateImmutableCoreAsync(publication, null, cancellationToken, storeProfileDraft: draft);
    }

    private static async Task RequireStoreProfileDraftAsync(ResourceManagementDbContext context, long scopeId,
        StoredResource<StoreProfileDefinitionResource> draft, CancellationToken cancellationToken)
    {
        var definition = draft.Value;
        var storage = definition.Definition.Storage;
        if (storage.Storage.ScopeRef.Kind == ResourceScopeKind.Workspace)
            await RequireProfileStorageAsync(context, storage, cancellationToken);
        var row = await ReadDefinitionForWriteAsync(context, scopeId, StoreProfileKinds.Definition, definition.Uid, cancellationToken);
        if (row is null || row.ETag != draft.ETag || row.Name != definition.Name || row.Namespace != definition.Namespace.Value
            || DeserializeValue<StoreProfileDefinitionResource>(row).Generation != definition.Generation)
            throw new ResourceConcurrencyException("The Store profile draft changed before publication.");
    }

    private static async Task RequireProfileStorageAsync(ResourceManagementDbContext context,
        StorageRevisionReference reference, CancellationToken cancellationToken)
    {
        var address = reference.Storage;
        var scope = await RequireScopeAsync(context, address.ScopeRef, cancellationToken);
        var row = await ReadDefinitionForWriteAsync(context, scope.Id, StorageResourceKinds.Storage, reference.StorageUid, cancellationToken);
        if (row is null || row.Name != address.Name || row.Namespace != address.Namespace.Value
            || DeserializeValue<StorageResource>(row) is not { Definition.Enabled: true } native
            || native.Generation != reference.Generation || StorageDigests.Binding(native.Definition) != reference.BindingDigest)
            throw new ResourceConcurrencyException("The Storage revision changed before the Store profile was written.");
    }
}
