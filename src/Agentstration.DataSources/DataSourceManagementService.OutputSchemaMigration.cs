using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Security.Contracts;

namespace Agentstration.DataSources;

public sealed partial class DataSourceManagementService
{
    internal async Task<DataSourceOutputSchemaMigrationReceipt> ApplyOutputSchemaMigrationAsync(
        DataSourceOutputSchemaMigrationProof proof, CancellationToken cancellationToken)
    {
        proof.Validate();
        if (store is not IDataSourceOutputSchemaMigrationStore receipts || datasets is null)
            throw Error("data_source_schema_migration_unavailable", "Output Schema migration is unavailable.");

        return await scopeOperations.WriteAsync(proof.Consumer.Kind, proof.Consumer.ScopeRef, AuthorizationPermissions.ResourcesWrite, async ct =>
        {
            var source = await store.GetExactAsync<DataSourceResource>(proof.Consumer, ct);
            if (source is null || source.ETag != proof.ConsumerETag || source.Value.Generation != proof.ConsumerGeneration
                || !proof.MatchesConsumer(source.Value, proof.Previous))
                throw new ResourceConcurrencyException("The approved Data Source output Schema or revision has changed.");

            await RequireMigrationPublicationAsync(proof.Previous, null, ct);
            await RequireMigrationPublicationAsync(proof.Successor, proof.ApplicationId, ct);
            var snapshot = await datasets.ResolveOutputSchemaAsync(source.Value, proof.Successor.Binding(), ct)
                ?? throw Error("data_source_schema_migration_unavailable", "The successor output Schema could not be resolved.");
            var updated = proof.Update(source, snapshot);
            _ = await ValidateAndResolveAsync(updated, false, ct);

            await receipts.ApplyOutputSchemaMigrationWithReceiptAsync(proof, snapshot, ct);
            await AuditAsync(SecurityAuditActions.DataSourceUpdated, proof.Consumer.ScopeRef, proof.Consumer.Name, ct);
            return await receipts.FindOutputSchemaMigrationAsync(proof, ct)
                ?? throw new ResourceConcurrencyException("The approved Data Source update has no matching native receipt.");
        }, cancellationToken);
    }

    internal Task<DataSourceOutputSchemaMigrationReceipt?> FindOutputSchemaMigrationAsync(
        DataSourceOutputSchemaMigrationProof proof, CancellationToken cancellationToken)
    {
        proof.Validate();
        return store is not IDataSourceOutputSchemaMigrationStore receipts
            ? Task.FromResult<DataSourceOutputSchemaMigrationReceipt?>(null)
            : scopeOperations.WriteAsync(proof.Consumer.Kind, proof.Consumer.ScopeRef, AuthorizationPermissions.ResourcesWrite,
                ct => receipts.FindOutputSchemaMigrationAsync(proof, ct), cancellationToken);
    }

    private async Task RequireMigrationPublicationAsync(DataSourceOutputSchemaPublication proof, Guid? applicationId, CancellationToken ct)
    {
        var parent = await store.GetExactAsync<SchemaResource>(proof.Schema, ct);
        var stored = await store.GetExactAsync<SchemaVersionResource>(proof.PublicationAddress(), ct);
        if (parent is null || parent.Value.Uid != proof.SchemaUid || parent.Value.Governance.IsManaged
            || stored is not { Value: var version } || stored.ETag != proof.ETag || version.Uid != proof.PublicationUid
            || version.SchemaUid != proof.SchemaUid || version.SchemaGeneration != proof.SchemaGeneration
            || version.SchemaName != proof.Schema.Name || version.SchemaNamespace != proof.Schema.Namespace || version.Version != proof.Version
            || version.Format != SchemaFormatIds.JsonSchema || version.Dialect is not (null or BuiltinJsonSchemaFormatHandler.Draft202012)
            || version.DefinitionHash != proof.DefinitionHash || version.Content.ValueKind == JsonValueKind.Undefined
            || JsonSchemaSelection.DefinitionHash(version.Format, version.Dialect, version.Content, published: true) != proof.DefinitionHash
            || version.Governance.IsManaged || applicationId is { } approved && (version.Governance.AppliedBy is not { } applied
                || applied.ApplicationId != approved || applied.TargetScope != proof.Schema.ScopeRef))
            throw new ResourceConcurrencyException("An approved output Schema publication has changed.");
    }
}
