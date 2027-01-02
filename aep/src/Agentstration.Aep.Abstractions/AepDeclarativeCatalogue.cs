using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Agentstration.Aep.Abstractions;

public static class AepDeclarativeCatalogueProtocol
{
    public const string Capability = "aep.declarative-catalogue";
    /// <summary>Connected Service types and operation types are provisioned through native catalogue selection.</summary>
    public const string ConnectedServiceTypesCapability = Capability + ".connected-service-types";
    /// <summary>Data Source Profiles and their Tools are installed through Bootstrap.</summary>
    public const string DataSourceProfilesCapability = Capability + ".data-source-profiles";
    /// <summary>Storage types are provisioned through native catalogue selection.</summary>
    public const string StorageTypesCapability = Capability + ".storage-types";
    public const string Version = "1.0";
    public const string Path = "/aep/declarative-catalogue";
    public const string ContentPath = Path + "/content";
    public const int MaximumCatalogues = 32;
    public const int MaximumFiles = 512;
    public const int MaximumProfiles = 128;
    public const int MaximumMetadataBytes = 1024 * 1024;
    public const int MaximumFileBytes = 8 * 1024 * 1024;
    public const int MaximumPublicationBytes = 32 * 1024 * 1024;

    public static string Digest(ReadOnlySpan<byte> bytes) => $"sha256:{Convert.ToHexStringLower(SHA256.HashData(bytes))}";

    public static string ProfileDigest(IReadOnlyList<AepCatalogueFilePin> files) =>
        Digest(JsonSerializer.SerializeToUtf8Bytes(files.OrderBy(file => file.Path, StringComparer.Ordinal), AepProtocol.JsonOptions));

    public static string ReleaseDigest(AepDeclarativeCatalogueRelease release) => Digest(JsonSerializer.SerializeToUtf8Bytes(new
    {
        release.Namespace,
        release.Version,
        release.ManifestIndex,
        ManifestFiles = release.ManifestFiles.OrderBy(file => file.Path, StringComparer.Ordinal),
        Profiles = release.Profiles.OrderBy(profile => profile.Name, StringComparer.Ordinal)
            .ThenBy(profile => profile.Version, StringComparer.Ordinal).ThenBy(profile => profile.Locale, StringComparer.Ordinal)
            .Select(profile => new { profile.Name, profile.Version, profile.Locale, profile.Root, profile.Digest })
    }, AepProtocol.JsonOptions));

    public static bool IsValid(AepDeclarativeCatalogueInventory inventory)
    {
        if (inventory.ExtensionId is not { Length: > 0 and <= 256 }
            || inventory.ExtensionVersion is not { Length: > 0 and <= 256 }
            || inventory.Catalogues is null || inventory.Catalogues.Count > MaximumCatalogues)
            return false;
        var releases = new HashSet<(string Namespace, string Version)>();
        var versions = new Dictionary<(string Namespace, string Name, string Version, string Locale), string>();
        foreach (var catalogue in inventory.Catalogues)
        {
            if (catalogue is null || !Identifier(catalogue.Namespace) || !Identifier(catalogue.Version)
                || !releases.Add((catalogue.Namespace, catalogue.Version))
                || catalogue.ManifestFiles is null || catalogue.ManifestFiles.Count > MaximumFiles
                || catalogue.Profiles is null || catalogue.Profiles.Count > MaximumProfiles
                || (catalogue.ManifestIndex is null) != (catalogue.ManifestFiles.Count == 0))
                return false;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long bytes = 0;
            foreach (var file in catalogue.ManifestFiles)
            {
                if (!ValidFile(file) || !paths.Add(file.Path)) return false;
                bytes += file.Length;
            }
            if (catalogue.ManifestIndex is { } index && !catalogue.ManifestFiles.Contains(index)) return false;
            var profiles = new HashSet<(string Name, string Version, string Locale)>();
            foreach (var profile in catalogue.Profiles)
            {
                if (profile is null || !Identifier(profile.Name) || !Identifier(profile.Version) || !Locale(profile.Locale)
                    || !profiles.Add((profile.Name, profile.Version, profile.Locale)) || !PathValid(profile.Root)
                    || profile.Files is null || profile.Files.Count is < 1 or > MaximumFiles)
                    return false;
                foreach (var file in profile.Files)
                {
                    if (!ValidFile(file) || !paths.Add($"{profile.Root}/{file.Path}") || !PathValid($"{profile.Root}/{file.Path}")) return false;
                    bytes += file.Length;
                }
                if (profile.Digest != ProfileDigest(profile.Files)) return false;
                var key = (catalogue.Namespace, profile.Name, profile.Version, profile.Locale);
                if (versions.TryGetValue(key, out var previous) && previous != profile.Digest) return false;
                versions[key] = profile.Digest;
            }
            if (paths.Count > MaximumFiles || bytes > MaximumPublicationBytes) return false;
        }
        return true;
    }

    private static bool ValidFile(AepCatalogueFilePin? file) => file is not null && PathValid(file.Path)
        && file.Length is >= 0 and <= MaximumFileBytes
        && file.Digest is { Length: 71 } && file.Digest.StartsWith("sha256:", StringComparison.Ordinal)
        && file.Digest[7..].All(static value => value is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool Identifier(string? value) => value is { Length: > 0 and <= 128 }
        && char.IsAsciiLetterOrDigit(value[0]) && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '+');

    internal static bool PathValid(string? value) => value is { Length: > 0 and <= 512 }
        && value.Split('/').All(static segment => segment.Length > 0 && segment is not "." and not ".."
            && segment == segment.Trim() && !segment.EndsWith('.')
            && segment.All(static character => !char.IsControl(character) && character is not '\\' and not ':' and not '<' and not '>' and not '"' and not '|' and not '?' and not '*'));

    private static bool Locale(string? value)
    {
        if (value == "neutral") return true;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128) return false;
        try { return CultureInfo.GetCultureInfo(value).Name == value; }
        catch (CultureNotFoundException) { return false; }
    }
}

public sealed record AepCatalogueFilePin(string Path, int Length, string Digest);

public sealed record AepCatalogueProfilePin(string Name, string Version, string Locale, string Root,
    string Digest, IReadOnlyList<AepCatalogueFilePin> Files);

public sealed record AepDeclarativeCatalogueRelease(string Namespace, string Version, AepCatalogueFilePin? ManifestIndex,
    IReadOnlyList<AepCatalogueFilePin> ManifestFiles, IReadOnlyList<AepCatalogueProfilePin> Profiles);

public sealed record AepDeclarativeCatalogueInventory(string ExtensionId, string ExtensionVersion,
    IReadOnlyList<AepDeclarativeCatalogueRelease> Catalogues);
