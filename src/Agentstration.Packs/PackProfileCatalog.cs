using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Packs;

/// <summary>Reads profile distribution content from a caller-selected archive or an authorized exact Source snapshot.</summary>
public sealed class PackProfileCatalog(IPackArchiveReader archiveReader, ISourceCatalogContentResolver sourceCatalogs,
    PackSourceCatalogHandler packCatalogs)
{
    private readonly PackSourceArchiveReader sourceArchives = new(sourceCatalogs, packCatalogs, archiveReader);

    /// <summary>Content digest for a Bootstrap profile revision, independent of the selected archive origin.</summary>
    public static string ProfileDigest(PackProfilePin pin) =>
        ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(pin, JsonSerializerOptions.Web))["sha256:".Length..];

    public static PackAvailableVersion AvailableVersion(PackProfileIndex index, Guid? importCatalogueUid = null,
        PackDeploymentRelease? activeRelease = null) => new(new(index.Identity, index.Version, index.ArchiveDigest),
            index.Profiles.Select(pin => new PackAvailableProfile(pin.Identity, pin.Descriptor.Path, ProfileDigest(pin), pin.Resources.Count)).ToArray(),
            importCatalogueUid, activeRelease);

    public async Task<PackProfileCatalogView> BrowseAsync(Stream archive, CancellationToken cancellationToken)
    {
        var parsed = await archiveReader.ReadAsync(archive, "local-pack", cancellationToken);
        return new(ReadProfiles(parsed).Index);
    }

    public async Task<PackProfileCatalogView> BrowseSourceAsync(SourcePackSelection selection, CancellationToken cancellationToken)
    {
        var (archive, source) = await ReadSourceAsync(selection, cancellationToken);
        return new(ReadProfiles(archive).Index, source);
    }

    public async Task<ResolvedPackProfile> GetAsync(Stream archive, PackProfileSelection selection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.Source is not null)
            throw Invalid("pack_profile_pin_mismatch", "A Source-pinned Pack profile must be read through its selected Source snapshot.");
        var parsed = await archiveReader.ReadAsync(archive, "local-pack", cancellationToken);
        return Select(parsed, selection);
    }

    public async Task<ResolvedPackProfile> GetSourceAsync(PackProfileSelection selection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.Source is not { } expected)
            throw Invalid("pack_profile_pin_mismatch", "A Source Pack profile requires its exact Source snapshot provenance.");
        var (archive, source) = await ReadSourceAsync(expected.Selection, cancellationToken);
        if (source != expected)
            throw Invalid("pack_profile_pin_mismatch", "The Source installation, snapshot or catalogue path no longer matches the selected profile.");
        return Select(archive, selection);
    }

    internal async Task<(PackArchive Archive, PackProfileSourcePin Source)> ReadSourceAsync(SourcePackSelection selection,
        CancellationToken cancellationToken)
    {
        var resolved = await sourceArchives.ResolveAsync(selection, verifySnapshotArtifact: true, cancellationToken);
        var provenance = resolved.Provenance;
        if (resolved.SourceScope != selection.ScopeRef || provenance.SourceUid == Guid.Empty
            || provenance.SourcePublisher != selection.SourcePublisher || provenance.SourceName != selection.SourceName
            || provenance.SourceVersionUid != selection.SourceVersionUid || provenance.Channel != selection.Channel
            || provenance.SnapshotUid != selection.SnapshotUid || provenance.CatalogName != selection.CatalogName
            || provenance.EntryName != selection.EntryName || ArchiveDigest(resolved.Archive) != resolved.Pin.PackArchiveDigest)
            throw Invalid("pack_profile_pin_mismatch", "The Pack archive does not match the selected Source snapshot evidence.");
        return (resolved.Archive, new(selection, provenance.SourceUid, provenance.SourceVersion, provenance.ManifestDigest,
            provenance.ProviderRevision, provenance.SnapshotDigest, provenance.CatalogPath, provenance.EntryPath));
    }

    public static ResolvedPackProfile SelectOnly(PackArchive archive)
    {
        var (index, contents) = ReadProfiles(archive);
        if (contents is not [var content])
            throw Invalid("pack_profile_selection_required", "A bundled PackInstallation requires exactly one verified profile. Select the desired Pack profiles explicitly.");
        var selection = new PackProfileSelection(new(index.Identity, index.Version, index.ArchiveDigest),
            content.Pin.Identity, content.Pin.Descriptor.Path);
        return new(selection, content, archive.ProfileIndex is null ? archive.Manifest.Definition : null);
    }

    private static ResolvedPackProfile Select(PackArchive archive, PackProfileSelection selection)
    {
        var (index, contents) = ReadProfiles(archive);
        var archivePin = new PackArchivePin(index.Identity, index.Version, index.ArchiveDigest);
        if (archivePin != selection.Archive)
            throw Invalid("pack_profile_pin_mismatch", "The selected Pack identity, version or archive digest does not match.");
        var content = contents.SingleOrDefault(value => value.Pin.Identity == selection.Identity && value.Pin.Descriptor.Path == selection.Path)
            ?? throw Invalid("pack_profile_missing", "The selected profile identity, version, locale and path were not found in the Pack archive.");
        return new(selection, content, archive.ProfileIndex is null ? archive.Manifest.Definition : null);
    }

    internal static PackProfileIndex ReadIndex(PackArchive archive) => ReadProfiles(archive).Index;

    private static (PackProfileIndex Index, IReadOnlyList<PackProfileContent> Contents) ReadProfiles(PackArchive archive)
    {
        if (archive.ProfileIndex is { } index)
            return (index, archive.ProfileContents);

        var manifest = archive.Manifest;
        if (manifest.ApiVersion != ResourceApiVersions.CoreV1 || manifest.Kind != PackKinds.Pack
            || manifest.Metadata is null || string.IsNullOrWhiteSpace(manifest.Metadata.Publisher) || string.IsNullOrWhiteSpace(manifest.Metadata.Name)
            || !SourceSemanticVersion.TryParse(manifest.Metadata.Version, out _) || !Enum.IsDefined(manifest.Definition.TargetScope)
            || archive.ManifestPin is not { } descriptor || archive.LegacyResourceFiles.Count != archive.Resources.Count)
            throw Invalid("pack_profile_legacy_invalid", "A legacy Pack needs a verified native manifest and a flat resource inventory.");

        var pack = new PackIdentity(manifest.Metadata.Publisher, manifest.Metadata.Name);
        var addresses = new HashSet<ResourceAddress>();
        var files = new List<PackProfileResourcePin>(archive.Resources.Count);
        for (var indexOfFile = 0; indexOfFile < archive.Resources.Count; indexOfFile++)
        {
            var resource = archive.Resources[indexOfFile];
            var address = LegacyAddress(resource);
            if (!addresses.Add(address))
                throw Invalid("pack_profile_claim_duplicate", "A legacy Pack cannot claim the same native resource identity more than once.");
            files.Add(new(address, archive.LegacyResourceFiles[indexOfFile]));
        }

        ResourceNamespace profileNamespace;
        try { profileNamespace = pack.Namespace; }
        catch (ArgumentException) { throw Invalid("pack_profile_legacy_invalid", "The legacy Pack identity does not define a portable namespace."); }
        var identity = new PackProfileIdentity(profileNamespace, pack.Name, manifest.Metadata.Version);
        var pin = new PackProfilePin(identity, descriptor, files.AsReadOnly());
        var profile = new PackProfileContent(pin, null, archive.Resources) { ByteCount = archive.LegacyProfileByteCount };
        return (new(pack, manifest.Metadata.Version, ArchiveDigest(archive), Array.AsReadOnly(new[] { pin })),
            Array.AsReadOnly(new[] { profile }));
    }

    private static ResourceAddress LegacyAddress(PackResourceDocument resource)
    {
        if (resource.ApiVersion != ResourceApiVersions.CoreV1
            || resource.Kind is "BootstrapProfile" or PackKinds.Pack or PackBootstrapKinds.PackInstallation or ResourceManifestCatalogContract.Kind
            || !resource.Manifest.TryGetProperty("definition", out var definition) || definition.ValueKind != JsonValueKind.Object
            || resource.Manifest.EnumerateObject().Any(property => AuthorityFields.Contains(property.Name)))
            throw Invalid("pack_profile_resource_invalid", "A legacy Pack fixed selection requires portable native definitions without physical scope, management authority or nested installations.");

        var metadata = resource.Manifest.GetProperty("metadata");
        if (!metadata.TryGetProperty("namespace", out var value))
            return new(ResourceNamespace.Default, resource.Kind, resource.Name);
        if (value.ValueKind == JsonValueKind.String)
        {
            try { return new(new(value.GetString()!), resource.Kind, resource.Name); }
            catch (ArgumentException) { }
        }
        throw Invalid("pack_profile_resource_invalid", "A legacy Pack resource must use a valid namespace.");
    }

    private static readonly HashSet<string> AuthorityFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "scopeRef", "governance", "managedBy", "origin", "appliedBy", "uid", "generation", "etag", "status"
    };

    private static string ArchiveDigest(PackArchive archive) => archive.ProfileIndex?.ArchiveDigest
        ?? ResourceManifestCatalogReader.Digest(archive.Content.Span);

    private static PackValidationException Invalid(string code, string message) => new(code, message);
}
