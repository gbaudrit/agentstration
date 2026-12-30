using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Infrastructure.Api;

/// <summary>A catalog selected from an operator-configured local directory.</summary>
public sealed class LocalResourceManifestCatalog : IResourceManifestCatalog
{
    private readonly ResourceManifestCatalog catalog;
    private readonly object publicationGate = new();
    private ResourceManifestCatalogIndex? advertised;

    public LocalResourceManifestCatalog(ResourceManifestCatalogReader reader, string directory, string indexPath)
    {
        var root = Path.GetFullPath(directory);
        catalog = new(reader, "local", indexPath, (path, limit, token) => ReadBytesAsync(root, path, limit, token));
    }

    public async Task<ResourceManifestCatalogIndex> BrowseAsync(CancellationToken cancellationToken)
    {
        var index = await catalog.BrowseAsync(cancellationToken);
        lock (publicationGate)
        {
            if (advertised is { } previous && index.Pin != previous.Pin)
            {
                ResourceManifestCatalogReader.ValidateRevision(previous, index);
                var identities = index.Entries.Select(entry => entry.Identity).ToHashSet();
                if (previous.Entries.Any(entry => !identities.Contains(entry.Identity)))
                    throw Invalid("manifest_version_conflict", "A live local catalog revision must retain previously advertised versions.");
            }
            advertised = index;
            return index;
        }
    }

    public async Task<CatalogResourceManifest> GetAsync(
        ResourceManifestCatalogPin pin, ResourceManifestIdentity identity, CancellationToken cancellationToken)
    {
        var index = await BrowseAsync(cancellationToken);
        if (index.Pin != pin)
            throw Invalid("manifest_catalog_pin_mismatch", "The local catalog no longer matches the selected index pin.");
        return await catalog.GetAsync(pin, identity, cancellationToken);
    }

    private static async Task<byte[]> ReadBytesAsync(string root, string path, int maximumBytes, CancellationToken cancellationToken)
    {
        ResourceManifestCatalogReader.ValidatePath(path);
        try { return await ReadLocalAsync(root, path, maximumBytes, cancellationToken); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Invalid("manifest_version_missing", "The local catalog or manifest is unavailable.");
        }
    }

    private static async Task<byte[]> ReadLocalAsync(string root, string path, int maximumBytes, CancellationToken cancellationToken)
    {
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw Invalid("manifest_catalog_path_invalid", "The local catalog root cannot be a symbolic link.");
        var fullPath = root;
        foreach (var segment in path.Split('/'))
        {
            fullPath = Path.Combine(fullPath, segment);
            if (File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint))
                throw Invalid("manifest_catalog_path_invalid", "The local catalog cannot read through a symbolic link.");
        }

        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > maximumBytes)
            throw Invalid("manifest_size_limit", "The local catalog document exceeds its byte limit.");
        var bytes = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        if (stream.ReadByte() != -1)
            throw Invalid("manifest_size_limit", "The local catalog document grew while being read.");
        return bytes;
    }

    private static ResourceValidationException Invalid(string code, string message) => new([new(code, message)]);
}
