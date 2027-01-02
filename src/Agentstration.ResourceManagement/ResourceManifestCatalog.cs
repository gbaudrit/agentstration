using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.ResourceManagement;

/// <summary>Exposes a bounded read-only catalog over an already authorized content reader.</summary>
public sealed class ResourceManifestCatalog(
    ResourceManifestCatalogReader reader,
    string provider,
    string indexPath,
    Func<string, int, CancellationToken, Task<byte[]>> readBytes) : IResourceManifestCatalog
{
    public async Task<ResourceManifestCatalogIndex> BrowseAsync(CancellationToken cancellationToken)
    {
        ResourceManifestCatalogReader.ValidatePath(indexPath);
        var index = await readBytes(indexPath, ResourceManifestCatalogContract.MaximumIndexBytes, cancellationToken);
        return reader.ReadIndex(index, indexPath, provider);
    }

    public Task<CatalogResourceManifest> GetAsync(
        ResourceManifestCatalogPin catalog,
        ResourceManifestIdentity identity,
        CancellationToken cancellationToken) =>
        GetAsync(new(catalog.Identity, identity), catalog.IndexDigest, cancellationToken);

    public async Task<CatalogResourceManifest> GetAsync(
        ResourceCatalogReference reference, string indexDigest, CancellationToken cancellationToken)
    {
        var index = await BrowseAsync(cancellationToken);
        if (index.Pin.Identity != reference.Catalog || index.Pin.IndexDigest != indexDigest)
            throw ResourceManifestCatalogReader.Invalid("manifest_catalog_pin_mismatch", "The catalog no longer matches the selected index pin.");
        var entry = index.Entries.SingleOrDefault(entry => entry.Identity == reference.Manifest)
            ?? throw ResourceManifestCatalogReader.Invalid("manifest_version_missing", "The exact manifest version and locale are absent from this catalog.");
        var separator = indexPath.LastIndexOf('/');
        var path = separator < 0 ? entry.Path : $"{indexPath[..separator]}/{entry.Path}";
        var bytes = await readBytes(path, ResourceManifestCatalogContract.MaximumManifestBytes, cancellationToken);
        return reader.ReadManifest(index.Pin, entry, bytes);
    }
}
