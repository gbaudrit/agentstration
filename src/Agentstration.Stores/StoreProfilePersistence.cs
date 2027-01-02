using Agentstration.ResourceManagement;

namespace Agentstration.Stores;

/// <summary>Persists profile references and publications while holding the referenced native revisions.</summary>
public interface IStoreProfilePersistence
{
    Task<StoredResource<StoreProfileDefinitionResource>> PutStoreProfileDefinitionAsync(StoreProfileDefinitionResource definition,
        string? expectedETag, CancellationToken cancellationToken);

    Task<StoredResource<StoreProfileVersionResource>> CreateStoreProfileVersionAsync(StoredResource<StoreProfileDefinitionResource> draft,
        StoreProfileVersionResource publication, CancellationToken cancellationToken);
}
