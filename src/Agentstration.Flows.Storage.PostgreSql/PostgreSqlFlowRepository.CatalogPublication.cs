using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.Flows.Storage.PostgreSql;

public sealed partial class PostgreSqlFlowRepository
{
    private const string CatalogPublicationReceiptKind = "catalogPublicationReceipt";

    public async Task<FlowCatalogPublicationReceipt?> FindCatalogPublicationAsync(ResourceScopeRef owner, FlowId flow, string version,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var key = CatalogPublicationReceiptKey(owner, flow, version);
        var row = await context.Documents.AsNoTracking().SingleOrDefaultAsync(document => document.Key == key, cancellationToken);
        if (row is null) return null;
        var receipt = Deserialize<FlowCatalogPublicationReceipt>(row);
        if (row.Kind != CatalogPublicationReceiptKind || receipt.Owner != owner || receipt.Flow != flow || receipt.PublishedVersion != version)
            throw new InvalidOperationException("The stored Flow catalogue publication receipt is invalid.");
        return receipt;
    }

    public async Task<FlowCatalogPublicationReceipt> CreateCatalogPublicationAsync(FlowResource definition, FlowVersion publication,
        FlowLocalCatalogEvidence evidence, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var owner = definition.ScopeRef;
        var id = definition.Id;
        var now = timeProvider.GetUtcNow();
        var version = Document(owner, VersionKey(owner, id, publication.Version), VersionKind, id, publication.Version, publication, now);
        var receipt = FlowCatalogPublicationReceipt.FromPublication(definition, publication, evidence, version.ETag);
        FlowValidator.ValidateIdentity(definition);
        context.Documents.AddRange(
            Document(owner, DefinitionKey(owner, id), DefinitionKind, id, null, definition, now),
            Document(owner, MetadataKey(definition), MetadataKind, id, null, definition.ResourceMetadata, now),
            version);
        context.Documents.Add(Document(owner, CatalogPublicationReceiptKey(owner, id, publication.Version), CatalogPublicationReceiptKind,
            id, publication.Version, receipt, now));
        // SaveChanges commits the initial definition, descriptive metadata, immutable version and receipt in one transaction.
        await SaveCreateAsync(context, cancellationToken);
        return receipt;
    }

    private static string CatalogPublicationReceiptKey(ResourceScopeRef owner, FlowId id, string version) =>
        $"{FlowPrefix(owner, id)}:catalog-publication:{version}";
}
