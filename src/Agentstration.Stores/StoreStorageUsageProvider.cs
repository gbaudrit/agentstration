using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.Stores;

public sealed class StoreStorageUsageProvider(IResourceStore resources, IRequestContextScopeFactory requestScopes) : IStorageUsageProvider
{
    public async Task<IReadOnlyList<StorageUsage>> GetUsagesAsync(ScopedResourceAddress storage, CancellationToken cancellationToken = default) =>
        (await resources.ListAllAsync<StoreResource>(StoreResourceKinds.Store, cancellationToken))
            .Select(stored => stored.Value)
            .Where(space => space.Status.ProvisioningState != ProvisioningState.Canceled && space.Definition.Storage.Storage == storage)
            .Select(space => new StorageUsage(space.Kind, space.Name, space.Definition.DisplayName,
                $"/stores/{Uri.EscapeDataString(space.Name)}?scopeRef={Uri.EscapeDataString(space.ScopeRef!.Value.Value)}&namespace={Uri.EscapeDataString(space.Namespace.Value)}"))
            .ToArray();

    public async Task<bool> IsInUseAsync(ScopedResourceAddress storage, CancellationToken cancellationToken)
    {
        using var trusted = requestScopes.PushSystem();
        const int pageSize = 100;
        for (var skip = 0; ; skip += pageSize)
        {
            var page = await resources.ListAsync<StoreResource>(StoreResourceKinds.Store, skip, pageSize, cancellationToken);
            if (page.Any(resource => resource.Value.Status.ProvisioningState != ProvisioningState.Canceled
                && resource.Value.Definition.Storage.Storage == storage))
                return true;
            if (page.Count < pageSize)
                return false;
        }
    }
}
