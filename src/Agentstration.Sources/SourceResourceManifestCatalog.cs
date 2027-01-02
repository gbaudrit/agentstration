using Agentstration.ResourceManagement;

namespace Agentstration.Sources;

public sealed class SourceResourceManifestCatalog(
    ISourceCatalogContentResolver resolver, ResourceManifestCatalogReader reader) : ISourceCatalogHandler
{
    public string Kind => SourceCatalogKinds.ResourceManifest;

    public Task<SourceCatalogResourceManifest> GetAsync(
        SourceCatalogContentSelection selection,
        string indexDigest,
        ResourceManifestIdentity identity,
        CancellationToken cancellationToken) =>
        GetAsync(selection, new(new(ProviderIdentity(selection.SourcePublisher, selection.SourceName), selection.CatalogName), identity),
            indexDigest, cancellationToken);

    public async Task<SourceCatalogResourceManifest> GetAsync(
        SourceCatalogContentSelection selection,
        ResourceCatalogReference reference,
        string indexDigest,
        CancellationToken cancellationToken)
    {
        if (selection.CatalogKind != Kind)
            throw new SourceValidationException("source_catalog_kind_mismatch", "The requested catalog is not a resource manifest catalog.");
        await using var content = await resolver.ResolveAsync(selection, cancellationToken);
        var provider = ProviderIdentity(content.Source.Definition.Publisher, content.Source.Name);
        var pin = new ResourceManifestCatalogPin(reference.Catalog, indexDigest);
        if (reference.Catalog != new ResourceManifestCatalogIdentity(provider, selection.CatalogName)
            || content.Snapshot.Definition.ResourceManifestCatalogs?.Any(index => index.Pin == pin) != true)
            throw new SourceValidationException("manifest_catalog_pin_mismatch", "The Source snapshot did not publish the selected manifest catalog pin.");
        var catalog = new ResourceManifestCatalog(reader, provider, content.Provenance.CatalogPath, content.ReadBytesAsync);
        var manifest = await catalog.GetAsync(reference, indexDigest, cancellationToken);
        return new(content.Provenance, manifest);
    }

    public async Task<SourceCatalogView> BrowseAsync(
        SourceCatalogDocument catalog,
        ISourceSnapshotContent content,
        SourceCatalogProvenance provenance,
        string catalogPath,
        string? locale,
        CancellationToken cancellationToken)
    {
        var provider = provenance.LogicalManifestProvider
            ?? throw new InvalidOperationException("The selected Source manifest catalog has no logical provider.");
        IResourceManifestCatalog manifests = new ResourceManifestCatalog(reader, provider, catalogPath, content.ReadBytesAsync);
        var index = await manifests.BrowseAsync(cancellationToken);
        return new(provenance, catalog.Name, null, [], []) { ManifestIndex = index };
    }

    internal static string ProviderIdentity(string publisher, string name) => $"source.{publisher}.{name}";
}
