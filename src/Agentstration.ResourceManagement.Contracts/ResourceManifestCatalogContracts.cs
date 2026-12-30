using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement.Contracts;

public static class ResourceManifestCatalogContract
{
    public const string Kind = "ResourceManifestCatalog";
    public const string CanonicalFormat = "agentstration-manifest-json-v1";
    public const int MaximumIndexBytes = 1024 * 1024;
    public const int MaximumManifestBytes = 1024 * 1024;
    public const int MaximumEntries = 256;
}

public sealed record ResourceManifestCatalogIdentity(string Provider, string Name);

public sealed record ResourceManifestIdentity(
    string Kind, ResourceNamespace Namespace, string Name, string Version, string Locale = "neutral");

public sealed record ResourceManifestCatalogPin(ResourceManifestCatalogIdentity Identity, string IndexDigest);

[JsonConverter(typeof(JsonStringEnumConverter<ResourceManifestManagementIntent>))]
public enum ResourceManifestManagementIntent
{
    [JsonStringEnumMemberName("editable")] Editable,
    [JsonStringEnumMemberName("extensionManaged")] ExtensionManaged
}

public sealed record ResourceManifestCatalogEntry
{
    public required ResourceManifestIdentity Identity { get; init; }
    public required string Path { get; init; }
    public required string ContentDigest { get; init; }
    public required string CanonicalDigest { get; init; }
    public string? MinimumAgentstrationVersion { get; init; }
    public IReadOnlyList<string> RequiredCapabilities { get; init; } = [];
    public ResourceManifestManagementIntent ManagementIntent { get; init; }
}

public sealed record ResourceManifestCatalogIndex(
    ResourceManifestCatalogPin Pin,
    IReadOnlyList<ResourceManifestCatalogEntry> Entries);

public sealed record CatalogResourceManifest(
    ResourceManifestCatalogPin Catalog,
    ResourceManifestCatalogEntry Entry,
    string CanonicalFormat,
    JsonElement Manifest);

/// <summary>Reads one authorized, explicitly selected catalog. There is no implicit latest version.</summary>
public interface IResourceManifestCatalog
{
    Task<ResourceManifestCatalogIndex> BrowseAsync(CancellationToken cancellationToken);

    Task<CatalogResourceManifest> GetAsync(
        ResourceManifestCatalogPin catalog,
        ResourceManifestIdentity identity,
        CancellationToken cancellationToken);
}

public sealed record ResourceManifestDefinitionIssue(string Code, string Message);

/// <summary>Family-owned shape validation required for exact unit manifest reads and Source publication.</summary>
/// <remarks>Implementations must not resolve or create resources.</remarks>
public interface IResourceManifestDefinitionValidator
{
    string Kind { get; }
    IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition);
}
