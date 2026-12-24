using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement;

public interface IResourceDeletionGuard
{
    Task ValidateDeleteAsync(ResourceKey key, CancellationToken cancellationToken);
}

public sealed record StoredResource<T>(T Value, string ETag, DateTimeOffset UpdatedAt) where T : Resource;

public sealed record ResourceInventoryEntry(
    Guid Uid,
    ResourceScopeRef ScopeRef,
    ResourceNamespace Namespace,
    string Kind,
    string Name,
    DateTimeOffset UpdatedAt)
{
    public bool IsManaged { get; init; }
}

public sealed record ResourceIdentitySnapshot(
    Guid Uid,
    ResourceScopeRef ScopeRef,
    ResourceNamespace Namespace,
    string Kind,
    string Name,
    long Generation,
    string? Version,
    string ETag)
{
    public ResourceAccessIdentity? AccessPolicySource { get; init; }
}

public interface IResourceIdentityContributor
{
    Task<ResourceIdentitySnapshot?> GetIdentityByUidAsync(Guid uid, CancellationToken cancellationToken);
    Task<IReadOnlyList<ResourceInventoryEntry>> ListExactInventoryAsync(
        ResourceScopeRef scopeRef,
        CancellationToken cancellationToken);
}

public interface IResourceIdentityCatalog
{
    Task<ResourceIdentitySnapshot?> GetIdentityByUidAsync(Guid uid, CancellationToken cancellationToken);
    Task<IReadOnlyList<ResourceInventoryEntry>> ListExactInventoryAsync(
        ResourceScopeRef scopeRef,
        CancellationToken cancellationToken);
}

public sealed class ResourceIdentityCatalog(
    IResourceStore resources,
    IEnumerable<IResourceIdentityContributor> contributors,
    IResourceAccessPolicyStore? accessPolicies = null,
    IEnumerable<IResourceAccessRelationshipProvider>? relationships = null) : IResourceIdentityCatalog, IResourceAccessGraphReader
{
    public async Task<ResourceAccessGraph?> GetAccessGraphAsync(Guid resourceUid, CancellationToken cancellationToken)
    {
        if (resources is not IResourceAccessGraphReader reader) return null;
        var graph = await reader.GetAccessGraphAsync(resourceUid, cancellationToken);
        ResourceAccessDocument? external = null;
        if (graph is null)
        {
            foreach (var contributor in contributors.OfType<IResourceAccessGraphContributor>())
                if (await contributor.GetAccessDocumentAsync(resourceUid, cancellationToken) is { } document)
                { external = document; break; }
            if (external is null) return null;
            if (external.Governance.Origin.Kind == ResourceOriginKind.Extension)
            {
                graph = external.Governance.Origin.ResourceUid is { } sourceUid
                    ? await reader.GetAccessGraphAsync(sourceUid, cancellationToken) : null;
                // A missing source must never fall back to a standalone direct grant on a governed Flow.
                if (graph is null) return new ResourceAccessGraph(new Dictionary<Guid, ResourceAccessDocument>
                    { [external.Identity.Uid] = external with { Policy = null } }, relationships ?? []);
            }
            else graph = new ResourceAccessGraph(new Dictionary<Guid, ResourceAccessDocument>(), relationships ?? []);
        }
        if (graph is null) return null;
        var scope = external?.Identity.ScopeRef ?? graph.Documents[resourceUid].Identity.ScopeRef;
        var additional = new List<ResourceAccessDocument>();
        foreach (var contributor in contributors.OfType<IResourceAccessGraphContributor>())
        {
            foreach (var document in await contributor.ListAccessDocumentsAsync(scope, cancellationToken))
            {
                var policy = accessPolicies is null ? null : await accessPolicies.GetAsync(document.Identity.Uid, scope, cancellationToken);
                additional.Add(document with { Policy = policy?.Policy, PolicyETag = policy?.ETag, PolicyUpdatedAt = policy?.UpdatedAt ?? default });
            }
        }
        return graph.WithDocuments(additional);
    }
    public async Task<ResourceIdentitySnapshot?> GetIdentityByUidAsync(
        Guid uid,
        CancellationToken cancellationToken)
    {
        var matches = new List<ResourceIdentitySnapshot>();
        var managed = await resources.GetIdentityByUidAsync(uid, cancellationToken);
        if (managed is not null) matches.Add(managed);
        foreach (var contributor in contributors)
        {
            var candidate = await contributor.GetIdentityByUidAsync(uid, cancellationToken);
            if (candidate is not null) matches.Add(candidate);
        }
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidOperationException($"Resource UID '{uid:D}' is not unique across resource families.")
        };
    }

    public async Task<IReadOnlyList<ResourceInventoryEntry>> ListExactInventoryAsync(
        ResourceScopeRef scopeRef,
        CancellationToken cancellationToken)
    {
        const int pageSize = 500;
        var result = new List<ResourceInventoryEntry>();
        while (true)
        {
            var page = await resources.ListExactInventoryAsync(scopeRef, result.Count, pageSize, cancellationToken);
            result.AddRange(page);
            if (page.Count < pageSize) break;
        }
        foreach (var contributor in contributors)
            result.AddRange(await contributor.ListExactInventoryAsync(scopeRef, cancellationToken));
        return result
            .OrderBy(value => value.Namespace.Value, StringComparer.Ordinal)
            .ThenBy(value => value.Kind, StringComparer.Ordinal)
            .ThenBy(value => value.Name, StringComparer.Ordinal)
            .ToArray();
    }
}

public sealed record ResourceDiscoveryWindow<T>(IReadOnlyList<StoredResource<T>> Value, int? NextOffset) where T : Resource;

public interface IResourceStore
{
    Task InitializeAsync(CancellationToken cancellationToken);
    async Task<ResourceDiscoveryWindow<T>> ListDiscoveryWindowAsync<T>(string kind, ResourceScopeRef? exactScope, int offset, int take, CancellationToken cancellationToken) where T : Resource
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        var values = exactScope is { } scope
            ? await ListExactAsync<T>(scope, kind, offset, take, cancellationToken)
            : await ListAsync<T>(kind, offset, take, cancellationToken);
        return new(values, values.Count == take ? checked(offset + values.Count) : null);
    }

    Task<StoredResource<T>?> GetAsync<T>(ResourceKey key, CancellationToken cancellationToken) where T : Resource;
    Task<StoredResource<T>?> GetByUidAsync<T>(Guid uid, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException("This store does not support UID lookup.");
    Task<ResourceIdentitySnapshot?> GetIdentityByUidAsync(Guid uid, CancellationToken cancellationToken) => throw new NotSupportedException("This store does not support resource identity lookup.");
    Task<StoredResource<T>?> GetExactAsync<T>(ScopedResourceAddress address, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException("This store does not support exact-scope lookup.");
    Task<IReadOnlyList<StoredResource<T>>> ListExactAsync<T>(ResourceScopeRef scopeRef, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException("This store does not support exact-scope enumeration.");
    Task<IReadOnlyList<StoredResource<T>>> ListVisibleAsync<T>(ResourceScopeRef targetScopeRef, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException("This store does not support descendant-visible enumeration.");
    Task<IReadOnlyList<ResourceInventoryEntry>> ListExactInventoryAsync(ResourceScopeRef scopeRef, int skip, int take, CancellationToken cancellationToken) => throw new NotSupportedException("This store does not support exact-scope inventory enumeration.");
    Task<IReadOnlyList<StoredResource<T>>> ListAsync<T>(string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource;

    async Task<IReadOnlyList<StoredResource<T>>> ListAsync<T>(ResourceNamespace @namespace, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        var matches = new List<StoredResource<T>>();
        var offset = 0;
        const int pageSize = 1000;
        while (matches.Count < skip + take)
        {
            var page = await ListAsync<T>(kind, offset, pageSize, cancellationToken);
            matches.AddRange(page.Where(resource => resource.Value.Namespace == @namespace));
            if (page.Count < pageSize) break;
            offset += page.Count;
        }
        return matches.Skip(skip).Take(take).ToArray();
    }

    async Task<IReadOnlyList<StoredResource<T>>> ListAllAsync<T>(string kind, CancellationToken cancellationToken) where T : Resource
    {
        const int pageSize = 1000;
        var values = new List<StoredResource<T>>();
        while (true)
        {
            var page = await ListAsync<T>(kind, values.Count, pageSize, cancellationToken);
            values.AddRange(page);
            if (page.Count < pageSize) return values;
        }
    }

    Task<IReadOnlyDictionary<Guid, string>> FindLatestDataSourceProfileVersionsAsync(IReadOnlyCollection<Guid> profileUids, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This store does not provide Data Source Profile publication projections.");

    // Latest immutable ToolSet publication for an already-visible, bounded set of identities.
    Task<IReadOnlyDictionary<Guid, string>> FindLatestToolSetVersionsAsync(IReadOnlyCollection<Guid> toolSetUids, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This store does not provide ToolSet publication projections.");

    Task<StoredResource<T>> PutAsync<T>(T resource, string? ifMatch, bool ifNoneMatch, CancellationToken cancellationToken) where T : Resource;
    Task<StoredResource<T>> PutExactAsync<T>(ResourceScopeRef scopeRef, T resource, string? ifMatch, bool ifNoneMatch, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException("This store does not support exact-scope writes.");
    Task<StoredResource<T>> CreateImmutableAsync<T>(T resource, CancellationToken cancellationToken) where T : Resource;
    Task DeleteAsync(ResourceKey key, string? ifMatch, CancellationToken cancellationToken);
    Task DeleteExactAsync(ScopedResourceAddress address, string? ifMatch, CancellationToken cancellationToken) => throw new NotSupportedException("This store does not support exact-scope deletes.");
}

public sealed class ResourceConcurrencyException(string message) : Exception(message);
public sealed class AmbiguousResourceException(ResourceKey key) : Exception($"Resource '{key}' exists in more than one ownership scope; use an exact scoped address.");
public sealed class ResourceNotFoundException(ResourceKey key) : Exception($"Resource '{key}' was not found.");
