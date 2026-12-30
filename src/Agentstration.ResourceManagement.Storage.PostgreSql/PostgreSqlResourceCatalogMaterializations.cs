using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

internal sealed class ResourceCatalogMaterializationReceiptRow
{
    public required string OwnerScopeRef { get; set; }
    public required string Fingerprint { get; set; }
    public required string Payload { get; set; }
}

public sealed partial class PostgreSqlResourceStore
{
    public async Task<ResourceCatalogMaterializationReceipt?> FindCatalogMaterializationAsync(
        ResourceScopeRef owner, string fingerprint, CancellationToken cancellationToken)
    {
        EnsureCanWrite(owner);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.ResourceCatalogMaterializationReceipts.AsNoTracking().SingleOrDefaultAsync(
            value => value.OwnerScopeRef == owner.Value && value.Fingerprint == fingerprint, cancellationToken);
        if (row is null) return null;
        var receipt = JsonSerializer.Deserialize<ResourceCatalogMaterializationReceipt>(row.Payload, JsonOptions);
        if (receipt is null || receipt.Native.ScopeRef != owner || receipt.Proof.Fingerprint() != fingerprint)
            throw new InvalidOperationException("The stored resource catalogue materialization receipt is invalid.");
        return receipt;
    }

    public async Task<ResourceCatalogMaterializationReceipt> CreateWithCatalogMaterializationAsync<T>(
        ResourceScopeRef owner, T resource, ResourceCatalogMaterializationProof proof, CancellationToken cancellationToken) where T : Resource
    {
        proof.ValidateCreation(resource, owner);
        var created = await PutExactCoreAsync(owner, resource, null, true, proof, cancellationToken);
        return created.Receipt!;
    }
}
