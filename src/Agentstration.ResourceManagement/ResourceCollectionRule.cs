using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.ResourceManagement;

public interface IResourceCollectionRuleStore
{
    Task<StoredResourceCollectionRule?> GetAsync(ResourceAccessIdentity parent, CancellationToken cancellationToken);
    Task<StoredResourceCollectionRule> PutAsync(ResourceCollectionRule rule, string? ifMatch, CancellationToken cancellationToken);
}

/// <summary>Effective activation for runtime paths. Explicit local state wins over collection defaults.</summary>
public sealed class ResourceOperationalStateResolver(IResourceIdentityCatalog identities, IResourceOperationalStateStore states)
{
    public async Task<bool> IsEnabledAsync(ResourceAccessIdentity resource, bool declared, CancellationToken token)
    {
        if (await states.GetAsync(resource, token) is { } state) return state.Enabled;
        if (identities is IResourceAccessGraphReader reader && await reader.GetAccessGraphAsync(resource.Uid, token) is { } graph
            && graph.Documents.TryGetValue(resource.Uid, out var document) && ResourceAccessGraph.Matches(resource, document.Identity))
            return graph.Describe(resource.Uid).Enabled ?? declared;
        return declared;
    }
}
