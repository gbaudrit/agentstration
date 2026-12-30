using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.Sources.Contracts;

namespace Agentstration.Packs;

public sealed class PackSourceInstallationService(
    ISourceCatalogContentResolver sourceCatalogs,
    PackSourceCatalogHandler packCatalogs,
    IPackArchiveReader archiveReader,
    PackManagementService packs)
{
    private readonly PackSourceArchiveReader archives = new(sourceCatalogs, packCatalogs, archiveReader);

    public async Task<SourcePackInstallationPreview> PreviewAsync(
        SourcePackSelection selection,
        IReadOnlyList<PackBindingSelection> bindings,
        bool replaceExisting,
        PackRemovalOptions removalOptions,
        CancellationToken cancellationToken)
    {
        var resolved = await archives.ResolveAsync(selection, verifySnapshotArtifact: false, cancellationToken);
        var preview = await packs.PreviewAsync(resolved.Archive, bindings, cancellationToken);
        return CreatePreview(resolved, preview, bindings, replaceExisting, removalOptions);
    }

    public async Task<StoredResource<InstalledPackResource>> InstallAsync(
        SourcePackSelection selection,
        string expectedPreviewDigest,
        bool replaceExisting,
        IReadOnlyList<PackBindingSelection> bindings,
        PackRemovalOptions removalOptions,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expectedPreviewDigest))
            throw Invalid("source_pack_preview_digest_required", "Installing a Pack from a Source requires the exact preview digest.");

        var resolved = await archives.ResolveAsync(selection, verifySnapshotArtifact: false, cancellationToken);
        var packPreview = await packs.PreviewAsync(resolved.Archive, bindings, cancellationToken);
        var current = CreatePreview(resolved, packPreview, bindings, replaceExisting, removalOptions);
        if (!string.Equals(current.PreviewDigest, expectedPreviewDigest, StringComparison.Ordinal))
            throw Invalid("source_pack_preview_stale", "The Source Pack selection, bindings, options, or target state changed. Preview the installation again.");

        return await packs.InstallAsync(
            resolved.Archive,
            replaceExisting,
            bindings,
            removalOptions,
            resolved.Provenance,
            cancellationToken);
    }

    private static SourcePackInstallationPreview CreatePreview(
        ResolvedSourcePackArchive resolved,
        PackInstallationPreview preview,
        IReadOnlyList<PackBindingSelection> requestedBindings,
        bool replaceExisting,
        PackRemovalOptions removalOptions) =>
        new(preview, resolved.Pin, ComputePreviewDigest(
            resolved.Pin, preview, requestedBindings, replaceExisting, removalOptions));

    private static string ComputePreviewDigest(
        SourcePackInstallationPin pin,
        PackInstallationPreview preview,
        IReadOnlyList<PackBindingSelection> requestedBindings,
        bool replaceExisting,
        PackRemovalOptions removalOptions)
    {
        var payload = new
        {
            Pin = pin,
            Pack = new
            {
                preview.Metadata.Publisher,
                preview.Metadata.Name,
                preview.Metadata.Version,
                Namespace = preview.Namespace.Value,
                TargetScope = preview.TargetScope.ToString(),
                preview.AlreadyInstalled,
                Resources = preview.Resources
                    .OrderBy(value => value.Kind, StringComparer.Ordinal)
                    .ThenBy(value => value.Name, StringComparer.Ordinal)
                    .ThenBy(value => value.Path, StringComparer.Ordinal)
                    .Select(value => new { value.Path, value.Kind, value.Name, value.AlreadyExists, Change = value.Change.ToString() }),
                Bindings = preview.Bindings
                    .OrderBy(value => value.Name, StringComparer.Ordinal)
                    .Select(value => new
                    {
                        value.Name,
                        TargetKind = value.TargetKind.ToString(),
                        value.Required,
                        value.TargetAvailable,
                        TargetName = value.Target?.Name,
                        TargetNamespace = value.Target?.Namespace?.Value,
                        TargetScope = value.Target?.ScopeRef?.Value.ToString()
                    })
            },
            RequestedBindings = requestedBindings
                .OrderBy(value => value.Name, StringComparer.Ordinal)
                .Select(value => new
                {
                    value.Name,
                    TargetName = value.Target.Name,
                    TargetNamespace = value.Target.Namespace?.Value,
                    TargetScope = value.Target.ScopeRef?.Value.ToString()
                }),
            replaceExisting,
            removalOptions.RemoveDashboardReferences,
            removalOptions.CloseInteractions
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        return $"sha256:{Convert.ToHexStringLower(SHA256.HashData(bytes))}";
    }

    private static SourceValidationException Invalid(string code, string message) => new(code, message);
}
