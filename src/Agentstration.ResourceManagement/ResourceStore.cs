using System.Text.Json;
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

public sealed record ResourceLifecycleIdentity(ResourceIdentitySnapshot Identity, ResourceGovernance Governance, string? Version = null,
    bool PublisherDeprecated = false)
{
    public static ResourceLifecycleIdentity? FromDocument(ResourceIdentitySnapshot identity, ResourceGovernance governance,
        JsonElement payload, string? requestedVersion)
    {
        // A retained attestation requires the current installation proof supplied by its identity contributor.
        if (identity.Kind == ResourceLifecycleKinds.AepOptionSetVersion) return null;
        var definition = payload.TryGetProperty("definition", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
        if (requestedVersion is not null && ResourceLifecycleKinds.EmbeddedVersionKind(identity.Kind) is { } memberKind)
        {
            var (owner, property) = memberKind switch
            {
                ResourceLifecycleKinds.StoreModelRevision => (payload, "modelRevisions"),
                ResourceLifecycleKinds.DataMaterializationVersion => (payload, "versions"),
                _ => (definition, "versions")
            };
            if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty(property, out var members)
                || members.ValueKind != JsonValueKind.Array) return null;
            var matches = members.EnumerateArray().Where(member => ReadVersion(member) == requestedVersion).Take(2).ToArray();
            if (matches is not [var member]) return null;
            var deprecated = member.TryGetProperty("deprecated", out var flag) && flag.ValueKind == JsonValueKind.True;
            return new(identity with
            {
                Kind = memberKind,
                Version = requestedVersion,
                AccessPolicySource = new(identity.Uid, identity.ScopeRef, identity.Namespace, identity.Kind)
            }, governance, requestedVersion, deprecated);
        }

        var publication = payload.TryGetProperty("publishedAt", out _) ? identity.Version ?? ReadVersion(definition) : null;
        return requestedVersion is null || requestedVersion == publication ? new(identity, governance, publication) : null;

        static string? ReadVersion(JsonElement value) => value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String ? version.GetString() : null;
    }
}

public interface IResourceIdentityContributor
{
    Task<ResourceIdentitySnapshot?> GetIdentityByUidAsync(Guid uid, CancellationToken cancellationToken);
    async Task<ResourceLifecycleIdentity?> GetLifecycleIdentityAsync(Guid uid, string? version, CancellationToken cancellationToken) =>
        version is null && await GetIdentityByUidAsync(uid, cancellationToken) is { } identity
            ? new(identity, ResourceGovernance.User) : null;
    Task<IReadOnlyList<ResourceInventoryEntry>> ListExactInventoryAsync(
        ResourceScopeRef scopeRef,
        CancellationToken cancellationToken);
}

public interface IResourceIdentityCatalog
{
    Task<ResourceIdentitySnapshot?> GetIdentityByUidAsync(Guid uid, CancellationToken cancellationToken);
    Task<ResourceLifecycleIdentity?> GetLifecycleIdentityAsync(Guid uid, string? version, CancellationToken cancellationToken);
    Task<IReadOnlyList<ResourceInventoryEntry>> ListExactInventoryAsync(
        ResourceScopeRef scopeRef,
        CancellationToken cancellationToken);
}

public sealed class ResourceIdentityCatalog(
    IResourceStore resources,
    IEnumerable<IResourceIdentityContributor> contributors) : IResourceIdentityCatalog
{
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

    public async Task<ResourceLifecycleIdentity?> GetLifecycleIdentityAsync(Guid uid, string? version, CancellationToken cancellationToken)
    {
        var matches = new List<ResourceLifecycleIdentity>();
        var stored = await resources.GetLifecycleIdentityByUidAsync(uid, version, cancellationToken);
        if (stored is not null) matches.Add(stored);
        foreach (var contributor in contributors)
        {
            var candidate = await contributor.GetLifecycleIdentityAsync(uid, version, cancellationToken);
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
    async Task<ResourceLifecycleIdentity?> GetLifecycleIdentityByUidAsync(Guid uid, string? version, CancellationToken cancellationToken) =>
        await GetIdentityByUidAsync(uid, cancellationToken) is { } identity && (version is null || version == identity.Version)
            ? new(identity, ResourceGovernance.User, identity.Version) : null;
    Task<StoredResource<T>?> GetExactAsync<T>(ScopedResourceAddress address, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException("This store does not support exact-scope lookup.");
    Task<IReadOnlyList<StoredResource<T>>> ListExactAsync<T>(ResourceScopeRef scopeRef, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException("This store does not support exact-scope enumeration.");
    Task<IReadOnlyList<StoredResource<T>>> ListExactAsync<T>(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string kind,
        int skip, int take, CancellationToken cancellationToken) where T : Resource => throw new NotSupportedException("This store does not support exact namespace enumeration.");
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

    Task<IReadOnlyDictionary<Guid, string>> FindPreferredDataSourceProfileVersionsAsync(IReadOnlyCollection<Guid> profileUids, CancellationToken cancellationToken) =>
        FindLatestDataSourceProfileVersionsAsync(profileUids, cancellationToken);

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
