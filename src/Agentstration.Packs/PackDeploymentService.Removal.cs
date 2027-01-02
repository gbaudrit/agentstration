using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Packs;

public sealed partial class PackDeploymentService
{
    public bool SupportsDefinitionRemoval => store is IPackDefinitionRemovalStore;

    public Task<PackDefinitionRemovalImpact> ReadDefinitionRemovalImpactAsync(ResourceIdentitySnapshot target, CancellationToken cancellationToken) =>
        store is IPackDefinitionRemovalImpactStore impact
            ? scopes.WriteAsync(target.Kind, target.ScopeRef, AuthorizationPermissions.ResourcesDelete,
                token => impact.ReadDefinitionRemovalImpactAsync(target, token), cancellationToken)
            : Task.FromResult(new PackDefinitionRemovalImpact(NativeProofComplete: false, InUse: false, Consumers: []));

    public Task<bool> IsBorrowedAsync(ScopedResourceAddress address, CancellationToken cancellationToken) =>
        scopes.WriteAsync(PackDeploymentResource.ResourceKind, address.ScopeRef, AuthorizationPermissions.ResourcesRead,
            async token =>
            {
                const int pageSize = 100;
                for (var offset = 0; ; offset += pageSize)
                {
                    var page = await store.ListExactAsync<PackDeploymentResource>(address.ScopeRef,
                        PackDeploymentResource.ResourceKind, offset, pageSize, token);
                    if (page.Any(resource => resource.Value.Definition.Borrows(address))) return true;
                    if (page.Count < pageSize) return false;
                }
            }, cancellationToken);

    public Task RemoveDefinitionAsync(PackIdentity identity, PackDefinitionRemovalReceipt receipt,
        ResourceGovernance expectedGovernance, CancellationToken cancellationToken)
    {
        var native = receipt.Native;
        var resource = new ScopedResourceAddress(native.ScopeRef, native.Namespace, native.Kind, native.Name);
        var deployment = Address(native.ScopeRef, identity);
        var manager = ResourceGovernance.Pack($"{native.ScopeRef.Value}/{deployment.Kind}/{receipt.DeploymentUid:N}/{receipt.ProfileUid:N}",
            identity.ToString(), expectedGovernance.Origin.Version ?? string.Empty);
        if (expectedGovernance.ManagedBy?.Kind != manager.ManagedBy?.Kind || expectedGovernance.ManagedBy?.Reference != manager.ManagedBy?.Reference
            || expectedGovernance.Origin.Kind != manager.Origin.Kind || expectedGovernance.Origin.Reference != manager.Origin.Reference)
            throw Invalid("pack_deployment_authority_mismatch", "The definition is not managed by the selected Pack profile.");
        if (store is not IPackDefinitionRemovalStore removals)
            throw Invalid("bootstrap_delete_unavailable", "The control-plane store cannot commit an attributed Pack deletion.");

        return scopes.WriteAsync(resource.Kind, native.ScopeRef, AuthorizationPermissions.ResourcesDelete, async token =>
        {
            using var resourceAuthority = governance.PushExact(expectedGovernance, resource);
            await removals.CommitDefinitionRemovalAsync(identity, receipt, expectedGovernance,
                () => governance.PushExact(Authority, deployment), token);
            return true;
        }, cancellationToken);
    }
}
