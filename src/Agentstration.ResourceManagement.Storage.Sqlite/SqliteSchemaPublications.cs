using Agentstration.Schemas;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.Sqlite;

public sealed partial class SqliteResourceStore : ISchemaPublicationStore
{
    public Task<StoredResource<SchemaVersionResource>> CreateSchemaVersionAsync(StoredResource<SchemaResource> draft,
        SchemaVersionResource publication, CancellationToken cancellationToken)
    {
        if (publication.ScopeRef != draft.Value.ScopeRef || publication.SchemaUid != draft.Value.Uid
            || publication.SchemaGeneration != draft.Value.Generation || publication.SchemaNamespace != draft.Value.Namespace
            || publication.SchemaName != draft.Value.Name)
            throw new ResourceConcurrencyException("The Schema publication does not match the reviewed draft.");
        return CreateImmutableCoreAsync(publication, draft, cancellationToken);
    }

    private static async Task RequirePublicationDraftAsync(ResourceManagementDbContext context, long scopeId,
        StoredResource<SchemaResource> draft, CancellationToken cancellationToken)
    {
        var row = await ReadDefinitionForWriteAsync(context, scopeId, SchemaResourceKinds.Schema, draft.Value.Uid, cancellationToken);
        if (row is null || row.ETag != draft.ETag || row.Name != draft.Value.Name || row.Namespace != draft.Value.Namespace.Value
            || DeserializeValue<SchemaResource>(row).Generation != draft.Value.Generation)
            throw new ResourceConcurrencyException("The reviewed Schema draft changed before publication.");
    }

    // Publication, borrowing and Pack removal synchronize on the exact native definition.
    private static async Task<ControlPlaneDocument?> ReadDefinitionForWriteAsync(ResourceManagementDbContext context,
        long scopeId, string kind, Guid uid, CancellationToken cancellationToken)
    {
        return await context.Documents.SingleOrDefaultAsync(row => row.ScopeId == scopeId
            && row.Kind == kind && row.Uid == uid, cancellationToken);
    }
}
