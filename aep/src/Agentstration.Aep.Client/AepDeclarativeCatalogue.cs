using Agentstration.Aep.Abstractions;

namespace Agentstration.Aep.Client;

public sealed partial class AepClient
{
    public async Task<AepDeclarativeCatalogueInventory?> GetDeclarativeCataloguesAsync(CancellationToken cancellationToken = default)
    {
        var manifest = await DiscoverAsync(cancellationToken);
        if (!manifest.Capabilities.TryGetValue(AepDeclarativeCatalogueProtocol.Capability, out var capability)) return null;
        if (capability.Version != AepDeclarativeCatalogueProtocol.Version || capability.Endpoint != AepDeclarativeCatalogueProtocol.Path)
            throw new AepProtocolException("declarative_catalogue_incompatible", "The declarative catalogue capability is incompatible.");
        var limit = Math.Min(transportOptions.MaximumResponseBytes, AepDeclarativeCatalogueProtocol.MaximumMetadataBytes);
        using var response = await SendAsync(HttpMethod.Get, AepDeclarativeCatalogueProtocol.Path, null, cancellationToken, limit);
        var inventory = await ReadAsync<AepDeclarativeCatalogueInventory>(response, cancellationToken, limit);
        if (inventory.ExtensionId != manifest.Extension.Id || inventory.ExtensionVersion != manifest.Extension.Version
            || !AepDeclarativeCatalogueProtocol.IsValid(inventory))
            throw new AepProtocolException("declarative_catalogue_invalid", "The extension returned an invalid declarative catalogue inventory.");
        return inventory;
    }

    public Task<byte[]> ReadDeclarativeManifestFileAsync(AepDeclarativeCatalogueRelease release,
        AepCatalogueFilePin file, CancellationToken cancellationToken = default)
    {
        if (!release.ManifestFiles.Contains(file))
            throw new AepProtocolException("declarative_catalogue_pin_invalid", "The file is unavailable in the pinned resource catalogue.");
        return ReadDeclarativeFileAsync(release, file.Path, file, cancellationToken);
    }

    public Task<byte[]> ReadDeclarativeProfileFileAsync(AepDeclarativeCatalogueRelease release, AepCatalogueProfilePin profile,
        AepCatalogueFilePin file, CancellationToken cancellationToken = default)
    {
        var pinned = release.Profiles.SingleOrDefault(candidate => candidate.Name == profile.Name && candidate.Version == profile.Version
            && candidate.Locale == profile.Locale && candidate.Digest == profile.Digest);
        if (pinned is null || !pinned.Files.Contains(file))
            throw new AepProtocolException("declarative_catalogue_pin_invalid", "The file is unavailable in the pinned Bootstrap profile.");
        return ReadDeclarativeFileAsync(release, $"{pinned.Root}/{file.Path}", file, cancellationToken);
    }

    private async Task<byte[]> ReadDeclarativeFileAsync(AepDeclarativeCatalogueRelease release, string path,
        AepCatalogueFilePin file, CancellationToken cancellationToken)
    {
        var maximum = Math.Min(transportOptions.MaximumResponseBytes, AepDeclarativeCatalogueProtocol.MaximumFileBytes);
        if (file.Length < 0 || file.Length > maximum)
            throw new AepProtocolException("response_too_large", "The pinned AEP file exceeds the configured response limit.");
        var endpoint = AepDeclarativeCatalogueProtocol.ContentPath
            + $"?catalogue={Uri.EscapeDataString(release.Namespace)}&version={Uri.EscapeDataString(release.Version)}"
            + $"&path={Uri.EscapeDataString(path)}&digest={Uri.EscapeDataString(file.Digest)}";
        using var response = await SendAsync(HttpMethod.Get, endpoint, null, cancellationToken, maximum);
        var content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (content.Length != file.Length || AepDeclarativeCatalogueProtocol.Digest(content) != file.Digest)
            throw new AepProtocolException("declarative_catalogue_content_mismatch", "The extension returned bytes that do not match the file pin.");
        return content;
    }
}
