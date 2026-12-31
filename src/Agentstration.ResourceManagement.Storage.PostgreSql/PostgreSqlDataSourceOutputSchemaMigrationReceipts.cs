using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Schemas.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

public sealed partial class PostgreSqlResourceStore : IDataSourceOutputSchemaMigrationStore
{
    async Task<StoredResource<DataSourceResource>> IDataSourceOutputSchemaMigrationStore.ApplyOutputSchemaMigrationWithReceiptAsync(
        DataSourceOutputSchemaMigrationProof proof, SchemaBindingSnapshot successor, CancellationToken cancellationToken)
    {
        proof.Validate();
        var current = await GetExactAsync<DataSourceResource>(proof.Consumer, cancellationToken)
            ?? throw new ResourceConcurrencyException("The approved Data Source is unavailable.");
        var updated = proof.Update(current, successor);
        return (await PutExactCoreAsync(proof.Consumer.ScopeRef, updated, proof.ConsumerETag, false, null,
            cancellationToken, outputSchemaMigration: proof)).Resource;
    }

    async Task<DataSourceOutputSchemaMigrationReceipt?> IDataSourceOutputSchemaMigrationStore.FindOutputSchemaMigrationAsync(
        DataSourceOutputSchemaMigrationProof proof, CancellationToken cancellationToken)
    {
        proof.Validate();
        var address = proof.Consumer;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var scope = await RequireScopeAsync(context, address.ScopeRef, cancellationToken);
        await EnsureCanReadAsync(context, scope, cancellationToken);
        var document = await context.Documents.AsNoTracking().Include(value => value.Scope).SingleOrDefaultAsync(value => value.ScopeId == scope.Id
            && value.Namespace == address.Namespace.Value && value.Kind == address.Kind && value.Name == address.Name && value.Uid == proof.ConsumerUid,
            cancellationToken);
        return document is null || !await CanDiscoverAsync(context, document, cancellationToken) ? null
            : DataSourceOutputSchemaMigrationReceiptDocument.Read(document.Payload, Deserialize<DataSourceResource>(document), proof, JsonOptions);
    }
}
