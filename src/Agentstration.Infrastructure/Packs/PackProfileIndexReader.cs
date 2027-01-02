using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Bootstrap.Contracts;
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
        var (manifest, _) = Deserialize<PackManifest>(bytes, path);
        if (manifest.ApiVersion != ResourceApiVersions.CoreV1 || manifest.Kind != PackKinds.Pack
            || manifest.Metadata is not { } metadata || manifest.Definition?.Profiles is null || manifest.Definition.Resources is null
            || !IsPackName(metadata.Publisher) || !IsPackName(metadata.Name) || !SourceSemanticVersion.TryParse(metadata.Version, out _))
            throw Invalid("pack_profile_index_invalid", "A Pack profile index requires a native Pack, a portable publisher, an exact Pack version and a profiles array.");
        return manifest;
    }

    internal static async Task<(PackProfileIndex Index, IReadOnlyList<PackProfileContent> Contents)> ReadAsync(
        PackManifest manifest, ReadOnlyMemory<byte> archive,
        Func<string, CancellationToken, Task<byte[]>> readFile, CancellationToken cancellationToken)
    {
        var entries = manifest.Definition.Profiles!;
        if (entries.Count > MaximumClaims)
            throw Invalid("pack_profile_claim_limit", "The Pack profile index exceeds its claim limit.");

        var identities = new HashSet<PackProfileIdentity>();
        var descriptorPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var profiles = new List<PackProfilePin>(entries.Count);
        var contents = new List<PackProfileContent>(entries.Count);
        var remainingClaims = MaximumClaims - entries.Count;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is null || !IsPortableIdentifier(entry.Name) || string.IsNullOrEmpty(entry.Version)
                || !BootstrapProfileCatalog.IsVersion(entry.Version) || entry.Resources is null)
                throw Invalid("pack_profile_identity_invalid", "A Pack profile requires a portable identity, an exact version and an ordered resources array.");
            var identity = new PackProfileIdentity(PortableNamespace(entry.Namespace), entry.Name, entry.Version,
                CanonicalLocale(entry.Locale));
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
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry.Path };
            var pins = new List<PackProfileResourcePin>(entry.Resources.Count);
            var documents = new List<PackResourceDocument>(entry.Resources.Count);
            var byteCount = descriptor.Bytes.LongLength;
            foreach (var path in entry.Resources)
            {
                if (!paths.Add(path))
                    throw Invalid("pack_profile_claim_duplicate", "A Pack profile cannot claim a descriptor or resource file more than once.");
                var member = await ReadFileAsync(path, readFile, cancellationToken);
                var resource = member.Document;
                if (resource.Kind is BootstrapKinds.BootstrapProfile or PackKinds.Pack or PackBootstrapKinds.PackInstallation or ResourceManifestCatalogContract.Kind)
                    throw Invalid("pack_profile_resource_invalid", "A Pack profile resource claim must identify a native resource, without a nested Pack or catalogue.");
                var address = new ResourceAddress(resource.Metadata.Namespace, resource.Kind, resource.Metadata.Name);
                pins.Add(new(address, member.Pin));
                documents.Add(new(path, resource.ApiVersion, resource.Kind, resource.Metadata.Name, member.Manifest));
                byteCount += member.Bytes.LongLength;
            }
            var summary = ValidateDescriptor(descriptor.Document.Definition, descriptor.Bytes, descriptor.Pin.ContentDigest,
                identity.Name, pins.Select(resource => resource.File.Path).ToArray(), cancellationToken);
            ValidateActiveClaims(pins, summary.Infrastructure);
            var pin = new PackProfilePin(identity, descriptor.Pin, pins.AsReadOnly());
            profiles.Add(pin);
            contents.Add(new(pin, descriptor.Manifest, documents.AsReadOnly()) { ByteCount = byteCount });
        }

        var index = new PackProfileIndex(new(manifest.Metadata.Publisher, manifest.Metadata.Name), manifest.Metadata.Version,
            ResourceManifestCatalogReader.Digest(archive.Span), profiles.AsReadOnly());
        return (index, contents.AsReadOnly());
    }

    private static async Task<(BootstrapResourceDocument Document, JsonElement Manifest, PackProfileFilePin Pin, byte[] Bytes)> ReadFileAsync(
        string path, Func<string, CancellationToken, Task<byte[]>> readFile, CancellationToken cancellationToken)
    {
        try { ResourceManifestCatalogReader.ValidatePath(path); }
        catch (ResourceValidationException)
        {
            throw Invalid("pack_profile_path_invalid", "A Pack profile claim requires a portable relative JSON or YAML path.");
        }
        var bytes = await readFile(path, cancellationToken);
        var (document, manifest) = Deserialize<BootstrapResourceDocument>(bytes, path);
        if (document.Metadata is null || document.ApiVersion != ResourceApiVersions.CoreV1 || !IsPortableIdentifier(document.Kind)
            || !IsPortableIdentifier(document.Metadata.Name) || document.Definition.ValueKind != JsonValueKind.Object)
            throw Invalid("pack_profile_document_invalid", "A Pack profile file requires a native v1 document with a portable identity and object definition.");
        return (document, manifest, new(path, ResourceManifestCatalogReader.Digest(bytes)), bytes);
    }

    private static BootstrapProfileSummary ValidateDescriptor(JsonElement definition, byte[] bytes, string digest, string profile,
        IReadOnlyList<string> verifiedPaths, CancellationToken cancellationToken)
    {
        if (definition.TryGetProperty("bindings", out var bindings)
            && (bindings.ValueKind != JsonValueKind.Array || bindings.EnumerateArray().Any(binding => binding.ValueKind != JsonValueKind.Object)))
            throw Invalid("pack_profile_document_invalid", "A Pack profile descriptor must contain a well-formed bindings array.");
        try
        {
            // Validate Bootstrap profile semantics over just the explicitly selected descriptor.
            var parsed = BootstrapProfileCatalog.ReadProfile(new(profile, string.Empty, digest,
                new Dictionary<string, byte[]> { ["profile.yaml"] = bytes }, bytes.LongLength), cancellationToken, verifiedPaths);
            if (!Enum.IsDefined(parsed.Summary.Scope))
                throw Invalid("pack_profile_document_invalid", "A Pack profile descriptor must use a supported target scope.");
            return parsed.Summary;
        }
        catch (DeclarativeBootstrapException)
        {
            throw Invalid("pack_profile_document_invalid", "A Pack profile descriptor must satisfy the Bootstrap profile contract.");
        }
    }

    internal static void ValidateActiveClaims(IReadOnlyList<PackProfileResourcePin> claims, BootstrapInfrastructureChoice? choice)
    {
        var duplicates = claims.GroupBy(claim => claim.Identity).Where(group => group.Count() > 1).ToArray();
        if (duplicates.Length == 0) return;
        if (choice is not null)
        {
            var alternatives = choice.Variants.SelectMany(variant => variant.ResourceFiles).ToHashSet(StringComparer.Ordinal);
            if (choice.Variants.All(variant =>
            {
                var active = variant.ResourceFiles.ToHashSet(StringComparer.Ordinal);
                return duplicates.All(group => group.Count(claim => !alternatives.Contains(claim.File.Path) || active.Contains(claim.File.Path)) <= 1);
            })) return;
        }
        throw Invalid("pack_profile_claim_duplicate", "Two active Pack profile files cannot claim the same native resource identity.");
    }

    private static (T Value, JsonElement Manifest) Deserialize<T>(byte[] bytes, string path)
    {
        try
        {
            var manifest = ResourceManifestCatalogReader.ReadIndexDocument(bytes, path);
            var value = manifest.Deserialize<T>(StrictJson)
                ?? throw Invalid("pack_profile_document_invalid", "A Pack profile document cannot be empty.");
            return (value, manifest);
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

    private static string CanonicalLocale(string? locale)
    {
        if (locale == "neutral") return locale;
        if (locale is { Length: > 0 and <= 128 })
        {
            try
            {
                if (CultureInfo.GetCultureInfo(locale).Name == locale) return locale;
            }
            catch (CultureNotFoundException) { }
        }
        throw Invalid("pack_profile_locale_invalid", "A Pack profile locale must be canonical BCP 47 or neutral.");
    }

    private static PackValidationException Invalid(string code, string message) => new(code, message);
}
