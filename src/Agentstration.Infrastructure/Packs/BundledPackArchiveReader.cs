using System.Text.Json;
using Agentstration.Packs;

namespace Agentstration.Infrastructure.Packs;

internal sealed record BootstrapPackSource
{
    public string Path { get; init; } = string.Empty;
}

internal sealed record PackInstallationBootstrapDefinition
{
    public BootstrapPackSource Source { get; init; } = new();
    public IReadOnlyList<PackBindingSelection> Bindings { get; init; } = [];
}

internal static class BundledPackArchiveReader
{
    private const long MaximumArchiveBytes = 8L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task<(PackArchive Archive, PackInstallationBootstrapDefinition Definition)> ReadArchiveAsync(
        IPackArchiveReader archiveReader, BootstrapResourceDocument resource, BootstrapResourceOperationContext operation,
        CancellationToken cancellationToken)
    {
        var definition = resource.Definition.Deserialize<PackInstallationBootstrapDefinition>(JsonOptions)
            ?? throw new InvalidOperationException("PackInstallation definition is required.");
        var relativePath = definition.Source.Path.Replace('\\', '/').Trim();
        if (string.IsNullOrWhiteSpace(relativePath)
            || relativePath.StartsWith('/')
            || Path.IsPathRooted(relativePath)
            || relativePath.Split('/', StringSplitOptions.None).Any(segment => segment is "" or "." or ".."))
            throw new InvalidOperationException("PackInstallation definition.source.path must be a safe path relative to the profile directory.");
        if (!string.Equals(Path.GetExtension(relativePath), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PackInstallation source must be a .zip archive.");
        var path = Path.GetFullPath(Path.Combine(operation.ProfilePath, relativePath));
        var profilePrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(operation.ProfilePath)) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(profilePrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidOperationException($"Pack archive '{relativePath}' was not found inside bootstrap profile '{operation.ProfileName}'.");
        var parent = Path.GetFullPath(operation.ProfilePath);
        foreach (var segment in relativePath.Split('/'))
        {
            parent = Path.Combine(parent, segment);
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("PackInstallation source cannot cross a symbolic link or reparse point.");
        }
        var info = new FileInfo(path);
        if (info.Length > MaximumArchiveBytes)
            throw new InvalidOperationException($"PackInstallation archive cannot exceed {MaximumArchiveBytes} bytes.");
        await using var stream = File.OpenRead(path);
        return (await archiveReader.ReadAsync(stream, relativePath, cancellationToken), definition);
    }
}
