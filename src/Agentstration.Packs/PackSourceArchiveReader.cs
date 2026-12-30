using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Packs;

internal sealed record ResolvedSourcePackArchive(PackArchive Archive, SourcePackInstallationPin Pin,
    SourcePackProvenance Provenance, ResourceScopeRef? SourceScope);

internal sealed class PackSourceArchiveReader(ISourceCatalogContentResolver sourceCatalogs,
    PackSourceCatalogHandler packCatalogs, IPackArchiveReader archiveReader)
{
    private const int MaximumArchiveBytes = 8 * 1024 * 1024;

    internal async Task<ResolvedSourcePackArchive> ResolveAsync(SourcePackSelection selection, bool verifySnapshotArtifact,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        IResolvedSourceCatalogContent resolved;
        try
        {
            resolved = await sourceCatalogs.ResolveAsync(
                new(
                    selection.ScopeRef,
                    selection.SourcePublisher,
                    selection.SourceName,
                    selection.SourceVersionUid,
                    selection.Channel,
                    selection.SnapshotUid,
                    PackCatalogKinds.Pack,
                    selection.CatalogName)
                { VerifySnapshotArtifact = verifySnapshotArtifact },
                cancellationToken);
        }
        catch (SourceValidationException exception) when (exception.Code == "source_catalog_missing")
        {
            throw Invalid("source_pack_catalog_missing", $"Pinned snapshot has no Pack catalog named '{selection.CatalogName}'.");
        }

        await using (resolved)
        {
            var catalog = packCatalogs.Read(resolved.Catalog);
            var entry = catalog.Definition.Entries.SingleOrDefault(value =>
                string.Equals(value.Name, selection.EntryName, StringComparison.Ordinal))
                ?? throw Invalid("source_pack_entry_missing", $"Pack catalog '{selection.CatalogName}' has no entry named '{selection.EntryName}'.");
            var entryPath = SourceDescendantPath.Combine(
                SourceDescendantPath.Parent(resolved.Provenance.CatalogPath),
                entry.Path,
                $"Pack catalog entry '{entry.Name}' path");
            if (!resolved.Paths.Contains(entryPath, StringComparer.Ordinal))
                throw Invalid("source_content_missing", $"Pack catalog entry '{entry.Name}' references missing snapshot content '{entryPath}'.");

            var bytes = await resolved.ReadBytesAsync(entryPath, MaximumArchiveBytes, cancellationToken);
            var archiveDigest = ResourceManifestCatalogReader.Digest(bytes);
            await using var stream = new MemoryStream(bytes, writable: false);
            var archive = await archiveReader.ReadAsync(stream, entryPath, cancellationToken);
            if (!string.Equals(archive.Manifest.Metadata.Name, entry.Name, StringComparison.Ordinal))
                throw Invalid("source_pack_identity_mismatch", $"Catalog entry '{entry.Name}' contains Pack '{archive.Manifest.Metadata.Name}'.");
            var declaredPublisher = resolved.Version.Definition.PublishedDefinition.Publisher.Name;
            if (!string.Equals(archive.Manifest.Metadata.Publisher, declaredPublisher, StringComparison.Ordinal))
                throw Invalid("source_pack_publisher_mismatch", $"Pack publisher '{archive.Manifest.Metadata.Publisher}' does not match Source publisher '{declaredPublisher}'. The Pack identity is not rewritten or presented as verified.");

            var pin = new SourcePackInstallationPin(
                resolved.Version.Uid,
                resolved.Version.Definition.Version,
                resolved.Version.Definition.ManifestDigest,
                selection.Channel,
                resolved.Snapshot.Uid,
                resolved.Snapshot.Definition.Artifact.Sha256,
                resolved.Provenance.CatalogName,
                resolved.Provenance.CatalogPath,
                entry.Name,
                entryPath,
                archiveDigest,
                resolved.Version.Definition.Origin?.Registry);
            var provenance = new SourcePackProvenance
            {
                SourceUid = resolved.Source.Uid,
                SourceName = resolved.Source.Name,
                SourcePublisher = resolved.Source.Definition.Publisher,
                SourceVersionUid = resolved.Version.Uid,
                SourceVersion = resolved.Version.Definition.Version,
                ManifestDigest = resolved.Version.Definition.ManifestDigest,
                Channel = selection.Channel,
                ProviderRevision = resolved.Snapshot.Definition.ResolvedRevision,
                SnapshotUid = resolved.Snapshot.Uid,
                SnapshotDigest = resolved.Snapshot.Definition.Artifact.Sha256,
                CatalogName = resolved.Provenance.CatalogName,
                CatalogPath = resolved.Provenance.CatalogPath,
                EntryName = entry.Name,
                EntryPath = entryPath,
                Registry = resolved.Version.Definition.Origin?.Registry
            };
            return new(archive, pin, provenance, resolved.Source.ScopeRef);
        }
    }

    private static SourceValidationException Invalid(string code, string message) => new(code, message);
}
