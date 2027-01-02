using System.Data;
using System.Text.Json;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

public sealed partial class PostgreSqlResourceStore : IPackDefinitionRemovalStore
{
    public async Task<StoredResource<PackDeploymentResource>> RecordBorrowedDefinitionAsync(PackDeploymentResource deployment,
        string expectedETag, ResourceIdentitySnapshot native, CancellationToken cancellationToken)
    {
        var scope = deployment.ScopeRef ?? throw new ResourceConcurrencyException("The Pack deployment must have an exact scope.");
        if (native.ScopeRef != scope || scope.Kind != ResourceScopeKind.Workspace || native.Version is not null
            || native.Kind is not (SchemaResourceKinds.Schema or ToolResourceKinds.ToolCategory
                or StorageResourceKinds.Storage or StoreProfileKinds.Definition))
            return await PutExactAsync(scope, deployment, expectedETag, false, cancellationToken);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            (await PutExactCoreAsync(scope, deployment, expectedETag, false, null, token, borrowedDefinition: native)).Resource,
            cancellationToken);
    }

    private static async Task RequireBorrowableDefinitionAsync(ResourceManagementDbContext context, long scopeId,
        ResourceIdentitySnapshot native, CancellationToken cancellationToken)
    {
        var row = await ReadDefinitionForWriteAsync(context, scopeId, native.Kind, native.Uid, cancellationToken);
        if (row is null || row.ETag != native.ETag || row.Name != native.Name || row.Namespace != native.Namespace.Value)
            throw new ResourceConcurrencyException("The borrowed Pack definition has changed.");
        var definition = DeserializeRemovalDefinition(row);
        if (definition.Generation != native.Generation)
            throw new ResourceConcurrencyException("The borrowed Pack definition has changed.");
    }

    public async Task CommitDefinitionRemovalAsync(PackIdentity identity, PackDefinitionRemovalReceipt receipt,
        ResourceGovernance expectedGovernance, Func<IDisposable> enterDeploymentAuthority, CancellationToken cancellationToken)
    {
        await using var strategyContext = await contextFactory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(token => CommitDefinitionRemovalCoreAsync(identity, receipt, expectedGovernance,
                enterDeploymentAuthority, token), cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ResourceConcurrencyException("The Pack deletion's native read set changed.");
        }
    }

    private async Task CommitDefinitionRemovalCoreAsync(PackIdentity identity, PackDefinitionRemovalReceipt receipt,
        ResourceGovernance expectedGovernance, Func<IDisposable> enterDeploymentAuthority, CancellationToken cancellationToken)
    {
        var native = receipt.Native;
        var schemaDraft = native.Kind == SchemaResourceKinds.Schema;
        var usesStorageProof = native.Kind is StorageResourceKinds.Storage or StoreProfileKinds.Definition;
        if (native.ScopeRef.Kind != ResourceScopeKind.Workspace || !schemaDraft && !usesStorageProof && native.Kind != ToolResourceKinds.ToolCategory
            || native.Namespace != identity.Namespace || native.Version is not null)
            throw new ResourceConcurrencyException("The approved Pack definition target is invalid.");
        var address = new ScopedResourceAddress(native.ScopeRef, native.Namespace, native.Kind, native.Name);
        var deploymentAddress = new ScopedResourceAddress(native.ScopeRef, ResourceNamespace.Default,
            PackDeploymentResource.ResourceKind, identity.ResourceName);

        EnsureCanWrite(native.ScopeRef);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var scope = await RequireScopeAsync(context, native.ScopeRef, cancellationToken);
        var definition = await ReadDefinitionForWriteAsync(context, scope.Id, native.Kind, native.Uid, cancellationToken);
        var registry = await context.Documents.Include(row => row.Scope)
            .Where(row => row.ScopeId == scope.Id && row.Kind == PackDeploymentResource.ResourceKind)
            .ToListAsync(cancellationToken);
        var deploymentRow = registry.SingleOrDefault(row => row.Name == deploymentAddress.Name
            && row.Namespace == deploymentAddress.Namespace.Value && row.Uid == receipt.DeploymentUid)
            ?? throw new ResourceConcurrencyException("The approved Pack deployment has changed.");
        var deployment = Deserialize<PackDeploymentResource>(deploymentRow);
        if (deployment.Value.Governance != ResourceGovernance.Core("packs.deployment"))
            throw new ResourceConcurrencyException("The approved Pack deployment authority has changed.");
        using (enterDeploymentAuthority())
            await EnsureManagedMutationAsync(deploymentAddress, deployment.Value.Governance, cancellationToken);
        if (deployment.Value.Definition.GetRemovalReceipts().SingleOrDefault(item =>
                item.ApplicationUid == receipt.ApplicationUid && item.ActionKey == receipt.ActionKey) is { } recorded)
        {
            if (!recorded.MatchesApproval(receipt))
                throw new ResourceConcurrencyException("The Pack deletion receipt has changed.");
            return;
        }

        if (registry.Any(row => DeserializeValue<PackDeploymentResource>(row).Definition.Borrows(address)))
            throw new PackDefinitionInUseException();
        if (definition is null || definition.Uid != native.Uid || definition.ETag != native.ETag
            || definition.Name != native.Name || definition.Namespace != native.Namespace.Value)
            throw new ResourceConcurrencyException("The approved Pack definition revision has changed.");
        var target = DeserializeRemovalDefinition(definition);
        if (target.Generation != native.Generation || target.Governance != expectedGovernance)
            throw new ResourceConcurrencyException("The approved Pack definition revision has changed.");
        await EnsureManagedMutationAsync(address, target.Governance, cancellationToken);
        if (schemaDraft)
        {
            var publications = context.Documents.AsNoTracking().Where(row => row.ScopeId == scope.Id
                && row.Kind == SchemaResourceKinds.SchemaVersion).AsAsyncEnumerable();
            await foreach (var publication in publications.WithCancellation(cancellationToken))
                if (SchemaManagementService.BelongsToDraft(DeserializeValue<SchemaVersionResource>(publication), native))
                    throw new PackDefinitionInUseException();
        }

        if (usesStorageProof)
        {
            var impact = await InspectStorageRemovalAsync(context, scope.Id, definition, native, cancellationToken);
            if (!impact.NativeProofComplete)
                throw new ResourceConcurrencyException("The native reverse impact of the approved Pack definition changed.");
            if (impact.InUse || impact.Consumers.Count != 0)
                throw new PackDefinitionInUseException();
        }

        var accessPolicy = await context.ResourceAccessPolicies.SingleOrDefaultAsync(row => row.ResourceUid == definition.Uid, cancellationToken);
        if (accessPolicy is not null) context.ResourceAccessPolicies.Remove(accessPolicy);
        var etag = NewETag();
        var next = receipt.RemoveFrom(deployment, identity, etag);
        deploymentRow.Payload = JsonSerializer.Serialize(ApplySystemState(next, deploymentRow.Uid, native.ScopeRef, etag), JsonOptions);
        deploymentRow.ETag = etag;
        deploymentRow.UpdatedAt = timeProvider.GetUtcNow();
        context.Documents.Remove(definition);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await AuditReconciliationAsync(target.Governance, cancellationToken);
    }

    private static Resource DeserializeRemovalDefinition(ControlPlaneDocument row) => row.Kind switch
    {
        SchemaResourceKinds.Schema => DeserializeValue<SchemaResource>(row),
        StorageResourceKinds.Storage => DeserializeValue<StorageResource>(row),
        StoreProfileKinds.Definition => DeserializeValue<StoreProfileDefinitionResource>(row),
        _ => DeserializeValue<ToolCategoryResource>(row)
    };
}
