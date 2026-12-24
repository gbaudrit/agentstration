using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Tests;

internal sealed class MemoryResourceStore(CurrentRequestContext context, int maximumPageSize = int.MaxValue) : IResourceStore
{
    private readonly Dictionary<ScopedResourceAddress, Resource> values = [];
    public int Writes { get; private set; }
    public void Add(Resource value)
    {
        lock (values) values[new(value.ScopeRef!.Value, value.Namespace, value.Kind, value.Name)] = value;
    }
    public Task<StoredResource<T>?> GetExactAsync<T>(ScopedResourceAddress address, CancellationToken ct) where T : Resource
    {
        ct.ThrowIfCancellationRequested();
        lock (values) return Task.FromResult(values.TryGetValue(address, out var value) ? Wrap((T)value) : null);
    }
    public Task<IReadOnlyList<StoredResource<T>>> ListExactAsync<T>(ResourceScopeRef scope, string kind, int skip, int take, CancellationToken ct) where T : Resource
    {
        ct.ThrowIfCancellationRequested();
        lock (values)
        {
            IReadOnlyList<StoredResource<T>> result = values.Values.Where(value => value.ScopeRef == scope && value.Kind == kind)
                .Cast<T>().Skip(skip).Take(Math.Min(take, maximumPageSize)).Select(Wrap).ToArray();
            return Task.FromResult(result);
        }
    }
    public Task<StoredResource<T>> PutExactAsync<T>(ResourceScopeRef scope, T resource, string? ifMatch, bool ifNoneMatch, CancellationToken ct) where T : Resource
    {
        ct.ThrowIfCancellationRequested();
        lock (values)
        {
            var address = new ScopedResourceAddress(scope, resource.Namespace, resource.Kind, resource.Name);
            if (ifNoneMatch && values.ContainsKey(address)) throw new ResourceConcurrencyException("Resource already exists.");
            Writes++;
            resource = (T)(resource with { ScopeRef = scope, Uid = resource.Uid == Guid.Empty ? Guid.NewGuid() : resource.Uid });
            values[address] = resource;
            return Task.FromResult(Wrap(resource));
        }
    }
    public Task<StoredResource<T>?> GetAsync<T>(ResourceKey key, CancellationToken ct) where T : Resource =>
        GetExactAsync<T>(new(ResourceScopeRef.Workspace(context.Current.WorkspaceId), key.Namespace, key.Kind, key.Name), ct);
    public Task<IReadOnlyList<StoredResource<T>>> ListAsync<T>(string kind, int skip, int take, CancellationToken ct) where T : Resource
    {
        if (context.AccessMode != ControlPlaneAccessMode.System)
            return ListExactAsync<T>(ResourceScopeRef.Workspace(context.Current.WorkspaceId), kind, skip, take, ct);
        ct.ThrowIfCancellationRequested();
        lock (values)
        {
            IReadOnlyList<StoredResource<T>> result = values.Values.Where(value => value.Kind == kind)
                .Cast<T>().Skip(skip).Take(take).Select(Wrap).ToArray();
            return Task.FromResult(result);
        }
    }
    public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<StoredResource<T>> PutAsync<T>(T resource, string? ifMatch, bool ifNoneMatch, CancellationToken ct) where T : Resource => throw new NotSupportedException();
    public Task<StoredResource<T>> CreateImmutableAsync<T>(T resource, CancellationToken ct) where T : Resource =>
        PutExactAsync(resource.ScopeRef!.Value, resource, null, true, ct);
    public Task DeleteAsync(ResourceKey key, string? ifMatch, CancellationToken ct) => throw new NotSupportedException();
    private static StoredResource<T> Wrap<T>(T value) where T : Resource => new(value, "etag", DateTimeOffset.UnixEpoch);
}
