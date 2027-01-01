using System.Data;
using System.Text.Json;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

public sealed partial class PostgreSqlResourceStore : IPackToolCategoryRemovalStore
{
    public async Task CommitToolCategoryRemovalAsync(PackIdentity identity, PackToolCategoryRemovalReceipt receipt,
        ResourceGovernance expectedGovernance, Func<IDisposable> enterDeploymentAuthority, CancellationToken cancellationToken)
    {
        await using var strategyContext = await contextFactory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(token => CommitToolCategoryRemovalCoreAsync(identity, receipt, expectedGovernance,
                enterDeploymentAuthority, token), cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ResourceConcurrencyException("The Pack deletion's native read set changed.");
        }
    }

    private async Task CommitToolCategoryRemovalCoreAsync(PackIdentity identity, PackToolCategoryRemovalReceipt receipt,
        ResourceGovernance expectedGovernance, Func<IDisposable> enterDeploymentAuthority, CancellationToken cancellationToken)
    {
        var native = receipt.Native;
        if (native.ScopeRef.Kind != ResourceScopeKind.Workspace || native.Kind != ToolResourceKinds.ToolCategory
            || native.Namespace != identity.Namespace || native.Version is not null)
            throw new ResourceConcurrencyException("The approved Pack Tool Category target is invalid.");
        var address = new ScopedResourceAddress(native.ScopeRef, native.Namespace, native.Kind, native.Name);
        var deploymentAddress = new ScopedResourceAddress(native.ScopeRef, ResourceNamespace.Default,
            PackDeploymentResource.ResourceKind, identity.ResourceName);

        EnsureCanWrite(native.ScopeRef);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var scope = await RequireScopeAsync(context, native.ScopeRef, cancellationToken);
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
        if (deployment.Value.Definition.ToolCategoryRemovals?.SingleOrDefault(item =>
                item.ApplicationUid == receipt.ApplicationUid && item.ActionKey == receipt.ActionKey) is { } recorded)
        {
            if (recorded != receipt) throw new ResourceConcurrencyException("The Pack deletion receipt has changed.");
            return;
        }

        if (registry.Any(row => DeserializeValue<PackDeploymentResource>(row).Definition.Borrows(address)))
            throw new PackToolCategoryInUseException();
        var next = receipt.RemoveFrom(deployment, identity);
        var category = await context.Documents.SingleOrDefaultAsync(row => row.ScopeId == scope.Id
            && row.Kind == address.Kind && row.Namespace == address.Namespace.Value && row.Name == address.Name, cancellationToken);
        if (category is null || category.Uid != native.Uid || category.ETag != native.ETag
            || DeserializeValue<ToolCategoryResource>(category) is not { Governance: { } authority } target
            || target.Generation != native.Generation || authority != expectedGovernance)
            throw new ResourceConcurrencyException("The approved Pack Tool Category revision has changed.");
        await EnsureManagedMutationAsync(address, authority, cancellationToken);

        var accessPolicy = await context.ResourceAccessPolicies.SingleOrDefaultAsync(row => row.ResourceUid == category.Uid, cancellationToken);
        if (accessPolicy is not null) context.ResourceAccessPolicies.Remove(accessPolicy);
        var etag = NewETag();
        deploymentRow.Payload = JsonSerializer.Serialize(ApplySystemState(next, deploymentRow.Uid, native.ScopeRef, etag), JsonOptions);
        deploymentRow.ETag = etag;
        deploymentRow.UpdatedAt = timeProvider.GetUtcNow();
        context.Documents.Remove(category);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await AuditReconciliationAsync(authority, cancellationToken);
    }
}
