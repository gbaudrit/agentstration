using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Packs.Contracts;

public static class PackKinds
{
    public const string Pack = "Pack";
    public const string InstalledPack = "InstalledPack";
    public const string PackConfiguration = "PackConfiguration";
}

public static class PackProvenanceAnnotations
{
    public const string Publisher = "agentstration.io/pack.publisher";
    public const string Name = "agentstration.io/pack.name";
    public const string Version = "agentstration.io/pack.version";
}

public sealed record PackManifest
{
    public required string ApiVersion { get; init; }
    public required string Kind { get; init; }
    public PackMetadata Metadata { get; init; } = new();
    public required PackDefinition Definition { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<PackAudience>))]
public enum PackAudience
{
    [JsonStringEnumMemberName("universal")] Universal,
    [JsonStringEnumMemberName("personal")] Personal,
    [JsonStringEnumMemberName("professional")] Professional
}

[JsonConverter(typeof(JsonStringEnumConverter<PackPurpose>))]
public enum PackPurpose
{
    [JsonStringEnumMemberName("standard")] Standard,
    [JsonStringEnumMemberName("sample")] Sample,
    [JsonStringEnumMemberName("template")] Template
}

public sealed record PackMetadata
{
    public string Name { get; init; } = string.Empty;
    public string Publisher { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public PackAudience Audience { get; init; } = PackAudience.Universal;
    public PackPurpose Purpose { get; init; } = PackPurpose.Standard;
    public string? DisplayName { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string> Categories { get; init; } = [];
    public IReadOnlyList<string> Tags { get; init; } = [];
}

public sealed record PackDefinition
{
    public ResourceScopeKind TargetScope { get; init; } = ResourceScopeKind.Workspace;
    public IReadOnlyList<string> Resources { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PackProfileEntry>? Profiles { get; init; }
    public IReadOnlyList<PackRequirement> Requirements { get; init; } = [];
    public IReadOnlyList<PackBindingRequirement> Bindings { get; init; } = [];
}

public sealed record PackProfileEntry
{
    public required string Name { get; init; }
    public required string Namespace { get; init; }
    public required string Version { get; init; }
    public string Locale { get; init; } = "neutral";
    public required string Path { get; init; }
    public required IReadOnlyList<string> Resources { get; init; }
}

public sealed record PackProfileIdentity(ResourceNamespace Namespace, string Name, string Version, string Locale = "neutral");

public sealed record PackProfileFilePin(string Path, string ContentDigest);

public sealed record PackProfileResourcePin(ResourceAddress Identity, PackProfileFilePin File);

public sealed record PackProfilePin(PackProfileIdentity Identity, PackProfileFilePin Descriptor,
    IReadOnlyList<PackProfileResourcePin> Resources);

public sealed record PackProfileContent(PackProfilePin Pin, JsonElement? Descriptor,
    IReadOnlyList<PackResourceDocument> Resources)
{
    public long ByteCount { get; init; }
}

public sealed record PackArchivePin(PackIdentity Identity, string Version, string ArchiveDigest);

public sealed record PackProfileSelection(PackArchivePin Archive, PackProfileIdentity Identity, string Path,
    PackProfileSourcePin? Source = null);

public sealed record PackProfileCatalogView(PackProfileIndex Index, PackProfileSourcePin? Source = null);

/// <summary>Verified distribution content. Native management authority is established during Core admission.</summary>
public sealed record ResolvedPackProfile(PackProfileSelection Selection, PackProfileContent Content,
    PackDefinition? LegacyDefinition = null);

public enum PackProfileVersionConflict { None, PackArchive, ProfileContent }

public sealed record PackProfileIndex(PackIdentity Identity, string Version, string ArchiveDigest,
    IReadOnlyList<PackProfilePin> Profiles)
{
    /// <summary>Compares a candidate against one verified index retained by the publication caller.</summary>
    public PackProfileVersionConflict FindVersionConflict(PackProfileIndex previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        if (Identity != previous.Identity) return PackProfileVersionConflict.None;
        if (Version == previous.Version && ArchiveDigest != previous.ArchiveDigest)
            return PackProfileVersionConflict.PackArchive;

        var priorProfiles = previous.Profiles.ToDictionary(profile => profile.Identity);
        foreach (var profile in Profiles)
        {
            if (priorProfiles.TryGetValue(profile.Identity, out var prior)
                && (profile.Descriptor != prior.Descriptor || !profile.Resources.SequenceEqual(prior.Resources)))
                return PackProfileVersionConflict.ProfileContent;
        }
        return PackProfileVersionConflict.None;
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<PackBindingTargetKind>))]
public enum PackBindingTargetKind
{
    [JsonStringEnumMemberName("modelProfile")] ModelProfile,
    [JsonStringEnumMemberName("modelProvider")] ModelProvider,
    [JsonStringEnumMemberName("runtimeProfile")] RuntimeProfile,
    [JsonStringEnumMemberName("extensionRegistration")] ExtensionRegistration,
    [JsonStringEnumMemberName("parameter")] Parameter,
    [JsonStringEnumMemberName("secret")] Secret,
    [JsonStringEnumMemberName("storage")] Storage,
    [JsonStringEnumMemberName("dataSource")] DataSource,
    [JsonStringEnumMemberName("knowledgeBinding")] KnowledgeBinding,
    [JsonStringEnumMemberName("storeProfile")] StoreProfile
}

public sealed record PackBindingRequirement
{
    public required string Name { get; init; }
    public required PackBindingTargetKind TargetKind { get; init; }
    public string? DisplayName { get; init; }
    public string? Description { get; init; }
    public bool Required { get; init; } = true;
}

public sealed record PackBindingSelection(string Name, ResourceReference Target);

public sealed record PackBuildInstallRequest(
    bool ReplaceExisting = false,
    IReadOnlyList<PackBindingSelection>? Bindings = null);

public sealed record PackBindingResolution(
    string Name,
    PackBindingTargetKind TargetKind,
    ResourceReference Target);

public sealed record PackBindingUsage(string ResourceKind, string ResourceName, string Path);

public sealed record PackBindingPreview(
    string Name,
    PackBindingTargetKind TargetKind,
    string DisplayName,
    string? Description,
    bool Required,
    IReadOnlyList<PackBindingUsage> UsedBy,
    ResourceReference? Target,
    bool TargetAvailable)
{
    public bool IsResolved => !Required || TargetAvailable;
}

public sealed record PackRequirement
{
    public string? Capability { get; init; }
    public string? Pack { get; init; }
    public string? Version { get; init; }
}

public readonly record struct PackIdentity(string Publisher, string Name)
{
    public static bool TryParseResourceName(string value, out PackIdentity identity)
    {
        identity = default;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512) return false;
        var separator = value.IndexOf('-');
        if (separator <= 0 || !int.TryParse(value.AsSpan(0, separator), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var length) || length < 1 || length > value.Length - separator - 2) return false;
        var nameStart = separator + length + 2;
        if (nameStart >= value.Length || value[nameStart - 1] != '-') return false;
        var parsed = new PackIdentity(value.Substring(separator + 1, length), value[nameStart..]);
        if (!string.Equals(parsed.ResourceName, value, StringComparison.Ordinal)) return false;
        identity = parsed;
        return true;
    }

    public string ResourceName => $"{Publisher.Length}-{Publisher}-{Name}";
    public ResourceNamespace Namespace => new($"{Publisher}.{Name}");
    public override string ToString() => $"{Publisher}/{Name}";
}

[JsonConverter(typeof(JsonStringEnumConverter<InstalledPackState>))]
public enum InstalledPackState
{
    [JsonStringEnumMemberName("installing")] Installing,
    [JsonStringEnumMemberName("installed")] Installed,
    [JsonStringEnumMemberName("updating")] Updating,
    [JsonStringEnumMemberName("uninstalling")] Uninstalling,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("degraded")] Degraded
}

public sealed record ManagedPackResource
{
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public required string VersionToken { get; init; }
}

public sealed record InstalledPackProperties
{
    public required string Publisher { get; init; }
    public required string PackName { get; init; }
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public required string Version { get; init; }
    public PackAudience Audience { get; init; } = PackAudience.Universal;
    public PackPurpose Purpose { get; init; } = PackPurpose.Standard;
    public string? DisplayName { get; init; }
    public string? Description { get; init; }
    public required string Source { get; init; }
    public PackArtifactReference? SourceArtifact { get; init; }
    public SourcePackProvenance? SourceProvenance { get; init; }
    public required DateTimeOffset InstalledAt { get; init; }
    public InstalledPackState State { get; init; } = InstalledPackState.Installing;
    public IReadOnlyList<PackBindingResolution> Bindings { get; init; } = [];
    public IReadOnlyList<ManagedPackResource> ManagedResources { get; init; } = [];
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record SourcePackProvenance
{
    public required Guid SourceUid { get; init; }
    public required string SourceName { get; init; }
    public required string SourcePublisher { get; init; }
    public required Guid SourceVersionUid { get; init; }
    public required string SourceVersion { get; init; }
    public required string ManifestDigest { get; init; }
    public required string Channel { get; init; }
    public required string ProviderRevision { get; init; }
    public required Guid SnapshotUid { get; init; }
    public required string SnapshotDigest { get; init; }
    public required string CatalogName { get; init; }
    public required string CatalogPath { get; init; }
    public required string EntryName { get; init; }
    public required string EntryPath { get; init; }
    public SourceRegistryImportProvenance? Registry { get; init; }
}

public sealed record InstalledPackResource : Resource
{
    public InstalledPackProperties Definition { get; init; } = null!;
}

public sealed record PackConfigurationProperties
{
    public required string Publisher { get; init; }
    public required string PackName { get; init; }
    public IReadOnlyList<PackBindingResolution> Bindings { get; init; } = [];
    public required DateTimeOffset UpdatedAt { get; init; }
}

public sealed record PackConfigurationResource : Resource
{
    public PackConfigurationProperties Definition { get; init; } = null!;
}

public sealed record PackResourceDocument(
    string Path,
    string ApiVersion,
    string Kind,
    string Name,
    JsonElement Manifest);

public sealed record PackArchive(
    PackManifest Manifest,
    IReadOnlyList<PackResourceDocument> Resources,
    string Source,
    ReadOnlyMemory<byte> Content = default)
{
    public PackProfileIndex? ProfileIndex { get; init; }
    public IReadOnlyList<PackProfileContent> ProfileContents { get; init; } = [];
    public PackProfileFilePin? ManifestPin { get; init; }
    public IReadOnlyList<PackProfileFilePin> LegacyResourceFiles { get; init; } = [];
    public long LegacyProfileByteCount { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<PackResourceChange>))]
public enum PackResourceChange
{
    [JsonStringEnumMemberName("add")] Add,
    [JsonStringEnumMemberName("update")] Update,
    [JsonStringEnumMemberName("remove")] Remove,
    [JsonStringEnumMemberName("conflict")] Conflict
}

public sealed record PackResourcePreview(string Path, string Kind, string Name, bool AlreadyExists, PackResourceChange Change = PackResourceChange.Add);

public sealed record PackRemovalOptions(bool RemoveDashboardReferences = false, bool CloseInteractions = true);

public sealed record PackInstallationPreview(
    PackMetadata Metadata,
    IReadOnlyList<PackResourcePreview> Resources,
    bool AlreadyInstalled)
{
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeKind TargetScope { get; init; } = ResourceScopeKind.Workspace;
    public IReadOnlyList<PackBindingPreview> Bindings { get; init; } = [];
    public bool CanInstall => !AlreadyInstalled && Resources.All(resource => !resource.AlreadyExists);
    public bool RequiresConfiguration => Bindings.Any(binding => !binding.IsResolved);
}

public interface IPackArchiveReader
{
    Task<PackArchive> ReadAsync(Stream archive, string source, CancellationToken cancellationToken);
}

// Validation sees the same namespace and substituted dependencies as installation.
// A preview can still contain required selections awaiting an operator's choice.
public sealed record PackResourcePlan(
    ResourceNamespace Namespace,
    IReadOnlyList<PackResourceDocument> Resources,
    IReadOnlyList<PackBindingPreview> Bindings,
    bool Managed);

public interface IPackResourceHandler
{
    string Kind { get; }
    int InstallOrder { get; }
    Task ValidateAsync(PackResourceDocument resource, PackResourcePlan plan, CancellationToken cancellationToken);
    Task<bool> ExistsAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken);
    Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace @namespace, string packVersion, CancellationToken cancellationToken);
    Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack, string packVersion, CancellationToken cancellationToken);
    // Publish immutable versions only after the saved definition and its revision
    // have entered the installation inventory for compensation and recovery.
    Task PublishAsync(PackResourceDocument resource, ManagedPackResource saved, CancellationToken cancellationToken) =>
        Task.CompletedTask;
    Task<string?> GetVersionTokenAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken);
    Task ValidateRemovalAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken) =>
        Task.CompletedTask;
    Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken cancellationToken);
}
