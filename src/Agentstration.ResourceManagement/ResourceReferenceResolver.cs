using Agentstration.Resources;

namespace Agentstration.ResourceManagement;

public sealed class ResourceReferenceAmbiguousException(ResourceReference reference, string kind)
    : Exception($"Resource reference '{kind}/{reference.Name}' is visible in more than one ownership scope; specify scopeRef.");

public sealed class ResourceReferenceOutsideScopeException(ResourceReference reference, ResourceScopeRef consumerScopeRef)
    : Exception($"Resource reference '{reference.ScopeRef}' is not visible from consumer scope '{consumerScopeRef}'.");

public interface IResourceReferenceResolver
{
    Task<StoredResource<T>?> ResolveAsync<T>(
        ResourceReference reference,
        ResourceNamespace ownerNamespace,
        string kind,
        ResourceScopeRef consumerScopeRef,
        CancellationToken cancellationToken) where T : Resource;
}

public sealed class ResourceReferenceResolver(
    IResourceStore store,
    IResourceScopeResolver scopes) : IResourceReferenceResolver
{
    public async Task<StoredResource<T>?> ResolveAsync<T>(
        ResourceReference reference,
        ResourceNamespace ownerNamespace,
        string kind,
        ResourceScopeRef consumerScopeRef,
        CancellationToken cancellationToken) where T : Resource
    {
        ArgumentNullException.ThrowIfNull(reference);
        var consumer = await scopes.ResolveAsync(consumerScopeRef, cancellationToken)
            ?? throw new InvalidOperationException($"Resource scope '{consumerScopeRef}' was not found.");
        var visibleScopeRefs = new HashSet<ResourceScopeRef>(
            [consumer.Scope.Ref, .. consumer.Ancestors.Select(value => value.Ref)]);
        var @namespace = reference.Namespace ?? ownerNamespace;

        if (reference.ScopeRef is { } exactScopeRef)
        {
            if (!visibleScopeRefs.Contains(exactScopeRef))
                throw new ResourceReferenceOutsideScopeException(reference, consumerScopeRef);
            return await store.GetExactAsync<T>(
                ScopedResourceAddress.Create(exactScopeRef, @namespace, kind, reference.Name),
                cancellationToken);
        }

        StoredResource<T>? match = null;
        // A visible identity can occur once per scope. Check every owner, including
        // ancestors, so a local homonym cannot silently shadow another match.
        foreach (var owner in visibleScopeRefs)
        {
            var candidate = await store.GetExactAsync<T>(
                ScopedResourceAddress.Create(owner, @namespace, kind, reference.Name),
                cancellationToken);
            if (candidate is null) continue;
            if (match is not null) throw new ResourceReferenceAmbiguousException(reference, kind);
            match = candidate;
        }
        return match;
    }
}
