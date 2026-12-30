using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Sources;

/// <summary>Validates an opted-in Source catalog before freezing its advertisement in a snapshot.</summary>
public sealed class SourceResourceManifestPublication(
    ISourceSnapshotContentReader contentReader,
    IResourceStore store,
    ResourceManifestCatalogReader reader)
{
    private const int MaximumPublicationBytes = 32 * 1024 * 1024;
    private const int PageSize = 100;

    public async Task<IReadOnlyList<ResourceManifestCatalogIndex>> VerifyAsync(
        ResourceScopeRef scope, SourceResource source, IReadOnlyList<SourceCatalogDefinition> declarations,
        MaterializedSourceRevision revision, SourceMaterializationLimits limits, CancellationToken cancellationToken)
    {
        await using var content = await contentReader.OpenUnpublishedAsync(revision, limits, cancellationToken);
        var indexNames = new HashSet<string>(StringComparer.Ordinal);
        var indices = new List<ResourceManifestCatalogIndex>();
        var remaining = MaximumPublicationBytes;
        var provider = SourceResourceManifestCatalog.ProviderIdentity(source.Definition.Publisher, source.Name);
        try
        {
            foreach (var declaration in declarations)
            {
                var path = SourceDescendantPath.Normalize(declaration.Path, "Resource manifest catalog path");
                var bytes = await content.ReadBytesAsync(path, ReadLimit(remaining, ResourceManifestCatalogContract.MaximumIndexBytes), cancellationToken);
                remaining -= bytes.Length;
                var index = reader.ReadIndex(bytes, path, provider);
                if (!indexNames.Add(index.Pin.Identity.Name))
                    throw new SourceValidationException("source_catalog_name_duplicate", "A Source cannot publish more than one resource manifest catalog with the same name.");
                var directory = SourceDescendantPath.Parent(path);
                foreach (var entry in index.Entries)
                {
                    var manifestPath = SourceDescendantPath.Combine(directory, entry.Path, "Resource manifest path");
                    var manifest = await content.ReadBytesAsync(manifestPath,
                        ReadLimit(remaining, ResourceManifestCatalogContract.MaximumManifestBytes), cancellationToken);
                    remaining -= manifest.Length;
                    _ = reader.ReadManifest(index.Pin, entry, manifest);
                }
                indices.Add(index);
            }

            var byIdentity = indices.ToDictionary(index => index.Pin.Identity);
            for (var skip = 0; ; skip += PageSize)
            {
                var snapshots = await store.ListExactAsync<SourceChannelSnapshotResource>(
                    scope, SourceResourceKinds.SourceChannelSnapshot, skip, PageSize, cancellationToken);
                foreach (var snapshot in snapshots)
                {
                    if (snapshot.Value.Definition.SourceUid != source.Uid) continue;
                    foreach (var previous in snapshot.Value.Definition.ResourceManifestCatalogs ?? [])
                    {
                        if (byIdentity.TryGetValue(previous.Pin.Identity, out var candidate))
                            ResourceManifestCatalogReader.ValidateRevision(previous, candidate);
                    }
                }
                if (snapshots.Count < PageSize) break;
            }
        }
        catch (ResourceValidationException exception)
        {
            var issue = exception.Issues[0];
            throw new SourceValidationException(issue.Code, issue.Message);
        }
        return indices.AsReadOnly();
    }

    private static int ReadLimit(int remainingBytes, int documentLimit) =>
        remainingBytes > 0 ? Math.Min(remainingBytes, documentLimit)
            : throw new SourceValidationException("manifest_publication_size_limit", "Source resource manifests exceed the publication byte limit.");
}
