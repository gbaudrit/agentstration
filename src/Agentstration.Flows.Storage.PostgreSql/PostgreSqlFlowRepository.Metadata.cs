using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.Flows.Storage.PostgreSql;

public sealed partial class PostgreSqlFlowRepository
{
    // A replacement at the same address must not inherit the previous owner's tags or write token.
    private static string MetadataKey(FlowResource resource) =>
        $"{DefinitionKey(resource.ScopeRef, resource.Id)}:metadata:{resource.Uid:N}";

    private async Task<StoredFlow> WithMetadataAsync(FlowDbContext context, StoredFlow owner, CancellationToken cancellationToken)
    {
        var key = MetadataKey(owner.Value);
        var metadata = await context.Documents.AsNoTracking().SingleOrDefaultAsync(row => row.Key == key, cancellationToken);
        return WithMetadata(owner, metadata);
    }

    private StoredFlow WithMetadata(StoredFlow owner, FlowDocument? document)
    {
        if (document is null) throw MetadataConflict();
        var value = owner.Value with { ResourceMetadata = Deserialize<ResourceMetadata>(document), MetadataETag = document.ETag };
        FlowValidator.ValidateIdentity(value);
        return owner with { Value = value };
    }

    private async Task<FlowPage> ToFlowPageAsync(FlowDbContext context, FlowDocument[] documents, int take,
        CancellationToken cancellationToken)
    {
        if (documents.Length == 0) return new FlowPage([], false);
        var owners = documents.Take(take).Select(ToFlow).ToArray();
        var keys = owners.Select(owner => MetadataKey(owner.Value)).ToArray();
        var metadata = await context.Documents.AsNoTracking().Where(row => keys.Contains(row.Key))
            .ToDictionaryAsync(row => row.Key, cancellationToken);
        return new FlowPage(owners.Select(owner => WithMetadata(owner, metadata.GetValueOrDefault(MetadataKey(owner.Value)))).ToArray(),
            documents.Length > take);
    }

    public async Task<StoredFlow> UpdateMetadataAsync(FlowResource resource, string expectedMetadataETag,
        CancellationToken cancellationToken)
    {
        FlowValidator.ValidateIdentity(resource);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var ownerKey = DefinitionKey(resource.ScopeRef, resource.Id);
        var key = MetadataKey(resource);
        var documents = await context.Documents.Where(row => row.Key == ownerKey || row.Key == key)
            .ToArrayAsync(cancellationToken);
        var owner = ToFlow(documents.SingleOrDefault(row => row.Key == ownerKey) ?? throw new FlowNotFoundException(resource.Id));
        var metadata = documents.SingleOrDefault(row => row.Key == key);
        if (owner.Value.Uid != resource.Uid || metadata is null || metadata.ETag != expectedMetadataETag)
            throw MetadataConflict();

        metadata.Payload = Serialize(resource.ResourceMetadata);
        metadata.ETag = NewETag();
        metadata.UpdatedAt = timeProvider.GetUtcNow();
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { throw MetadataConflict(); }
        return WithMetadata(owner, metadata);
    }

    private static FlowValidationException MetadataConflict() =>
        new("flow_metadata_conflict", "The descriptive metadata of the Flow has changed.");
}
