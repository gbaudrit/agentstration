using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Packs;

internal static class PackProfileIndexReader
{
    private const int MaximumClaims = ResourceManifestCatalogContract.MaximumEntries;
    private static readonly JsonSerializerOptions StrictJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static PackManifest ReadManifest(byte[] bytes, string path)
    {
        var manifest = Deserialize<PackManifest>(bytes, path);
        if (manifest.ApiVersion != ResourceApiVersions.CoreV1 || manifest.Kind != PackKinds.Pack
            || manifest.Metadata is not { } metadata || manifest.Definition?.Profiles is null || manifest.Definition.Resources is null
            || !IsPackName(metadata.Publisher) || !IsPackName(metadata.Name) || !SourceSemanticVersion.TryParse(metadata.Version, out _))
            throw Invalid("pack_profile_index_invalid", "A Pack profile index requires a native Pack, a portable publisher, an exact Pack version and a profiles array.");
        return manifest;
    }

    internal static async Task<PackProfileIndex> ReadAsync(PackManifest manifest, ReadOnlyMemory<byte> archive,
        Func<string, CancellationToken, Task<byte[]>> readFile, CancellationToken cancellationToken)
    {
        var entries = manifest.Definition.Profiles!;
        if (entries.Count > MaximumClaims)
            throw Invalid("pack_profile_claim_limit", "The Pack profile index exceeds its claim limit.");

        var identities = new HashSet<PackProfileIdentity>();
        var descriptorPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var profiles = new List<PackProfilePin>(entries.Count);
        var remainingClaims = MaximumClaims - entries.Count;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is null || !IsPortableIdentifier(entry.Name) || string.IsNullOrEmpty(entry.Version)
                || !BootstrapProfileCatalog.IsVersion(entry.Version) || entry.Resources is null)
                throw Invalid("pack_profile_identity_invalid", "A Pack profile requires a portable identity, an exact version and an ordered resources array.");
            var identity = new PackProfileIdentity(PortableNamespace(entry.Namespace), entry.Name, entry.Version);
            if (!identities.Add(identity) || !descriptorPaths.Add(entry.Path))
                throw Invalid("pack_profile_duplicate", "A Pack cannot claim the same profile version or descriptor path more than once.");
            if (entry.Resources.Count > remainingClaims)
                throw Invalid("pack_profile_claim_limit", "The Pack profile index exceeds its claim limit.");
            remainingClaims -= entry.Resources.Count;

            var descriptor = await ReadFileAsync(entry.Path, readFile, cancellationToken);
            if (descriptor.Document.Kind != BootstrapKinds.BootstrapProfile || descriptor.Document.Metadata.Name != identity.Name
                || descriptor.Document.Metadata.Namespace != identity.Namespace
                || !descriptor.Document.Definition.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String
                || version.GetString() != identity.Version)
                throw Invalid("pack_profile_identity_mismatch", "A Pack profile descriptor must match its indexed name, namespace and version.");
            ValidateDescriptor(descriptor.Document.Definition, descriptor.Bytes, descriptor.Pin.ContentDigest, identity.Name, cancellationToken);

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry.Path };
            var resources = new HashSet<ResourceAddress>();
            var pins = new List<PackProfileResourcePin>(entry.Resources.Count);
            foreach (var path in entry.Resources)
            {
                if (!paths.Add(path))
                    throw Invalid("pack_profile_claim_duplicate", "A Pack profile cannot claim a descriptor or resource file more than once.");
                var member = await ReadFileAsync(path, readFile, cancellationToken);
                var resource = member.Document;
                if (resource.Kind is BootstrapKinds.BootstrapProfile or PackKinds.Pack or PackBootstrapKinds.PackInstallation or ResourceManifestCatalogContract.Kind)
                    throw Invalid("pack_profile_resource_invalid", "A Pack profile resource claim must identify a native resource, without a nested Pack or catalogue.");
                var address = new ResourceAddress(resource.Metadata.Namespace, resource.Kind, resource.Metadata.Name);
                if (!resources.Add(address))
                    throw Invalid("pack_profile_claim_duplicate", "A Pack profile cannot claim the same native resource identity more than once.");
                pins.Add(new(address, member.Pin));
            }
            profiles.Add(new(identity, descriptor.Pin, pins.AsReadOnly()));
        }

        return new(new(manifest.Metadata.Publisher, manifest.Metadata.Name), manifest.Metadata.Version,
            ResourceManifestCatalogReader.Digest(archive.Span), profiles.AsReadOnly());
    }

    private static async Task<(BootstrapResourceDocument Document, PackProfileFilePin Pin, byte[] Bytes)> ReadFileAsync(
        string path, Func<string, CancellationToken, Task<byte[]>> readFile, CancellationToken cancellationToken)
    {
        try { ResourceManifestCatalogReader.ValidatePath(path); }
        catch (ResourceValidationException)
        {
            throw Invalid("pack_profile_path_invalid", "A Pack profile claim requires a portable relative JSON or YAML path.");
        }
        var bytes = await readFile(path, cancellationToken);
        var document = Deserialize<BootstrapResourceDocument>(bytes, path);
        if (document.Metadata is null || document.ApiVersion != ResourceApiVersions.CoreV1 || !IsPortableIdentifier(document.Kind)
            || !IsPortableIdentifier(document.Metadata.Name) || document.Definition.ValueKind != JsonValueKind.Object)
            throw Invalid("pack_profile_document_invalid", "A Pack profile file requires a native v1 document with a portable identity and object definition.");
        return (document, new(path, ResourceManifestCatalogReader.Digest(bytes)), bytes);
    }

    private static void ValidateDescriptor(JsonElement definition, byte[] bytes, string digest, string profile,
        CancellationToken cancellationToken)
    {
        if (definition.TryGetProperty("bindings", out var bindings)
            && (bindings.ValueKind != JsonValueKind.Array || bindings.EnumerateArray().Any(binding => binding.ValueKind != JsonValueKind.Object)))
            throw Invalid("pack_profile_document_invalid", "A Pack profile descriptor must contain a well-formed bindings array.");
        try
        {
            // Validate Bootstrap profile semantics over just the explicitly selected descriptor.
            var parsed = BootstrapProfileCatalog.ReadProfiles([new(profile, string.Empty, digest,
                new Dictionary<string, byte[]> { ["profile.yaml"] = bytes })], cancellationToken).Single();
            if (!Enum.IsDefined(parsed.Summary.Scope))
                throw Invalid("pack_profile_document_invalid", "A Pack profile descriptor must use a supported target scope.");
        }
        catch (DeclarativeBootstrapException)
        {
            throw Invalid("pack_profile_document_invalid", "A Pack profile descriptor must satisfy the Bootstrap profile contract.");
        }
    }

    private static T Deserialize<T>(byte[] bytes, string path)
    {
        try
        {
            return ResourceManifestCatalogReader.ReadIndexDocument(bytes, path).Deserialize<T>(StrictJson)
                ?? throw Invalid("pack_profile_document_invalid", "A Pack profile document cannot be empty.");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or ResourceValidationException)
        {
            throw Invalid("pack_profile_document_invalid", "A Pack profile document must use the strict native envelope and portable UTF-8 manifest syntax.");
        }
    }

    private static bool IsPackName(string? value) => value is { Length: > 0 and <= 60 }
        && char.IsAsciiLetterOrDigit(value[0]) && value.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-');

    private static bool IsPortableIdentifier(string? value) => value is { Length: > 0 and <= 128 }
        && char.IsAsciiLetterOrDigit(value[0]) && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '+' or '_');

    private static ResourceNamespace PortableNamespace(string? value)
    {
        if (value is not { Length: > 0 and <= 128 } || !char.IsAsciiLetterOrDigit(value[0])
            || value.Any(character => !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character is not ('.' or '-')))
            throw Invalid("pack_profile_identity_invalid", "A Pack profile requires a canonical portable namespace.");
        return new(value);
    }

    private static PackValidationException Invalid(string code, string message) => new(code, message);
}
