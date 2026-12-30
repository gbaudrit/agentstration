using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace Agentstration.ResourceManagement;

/// <summary>Validates an explicit catalog index and verifies individual native documents without applying them.</summary>
public sealed class ResourceManifestCatalogReader(IEnumerable<IResourceManifestDefinitionValidator>? definitionValidators = null)
{
    private const int MaximumDepth = 48;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions StrictJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = MaximumDepth
    };
    private static readonly IDeserializer StrictYaml = new DeserializerBuilder()
        .WithDuplicateKeyChecking()
        .WithAttemptingUnquotedStringTypeDeserialization()
        .Build();
    private readonly ILookup<string, IResourceManifestDefinitionValidator> validators =
        (definitionValidators ?? []).ToLookup(validator => validator.Kind, StringComparer.Ordinal);

    public ResourceManifestCatalogIndex ReadIndex(ReadOnlyMemory<byte> bytes, string path, string provider)
    {
        RequireIdentifier(provider, "catalog provider");
        var index = ReadDocument(bytes, path, ResourceManifestCatalogContract.MaximumIndexBytes);
        var catalog = Deserialize<IndexDocument>(index);
        if (catalog.ApiVersion != ResourceApiVersions.CoreV1 || catalog.Kind != ResourceManifestCatalogContract.Kind
            || catalog.Metadata is null || catalog.Definition is null || catalog.Definition.Entries is null)
            throw Invalid("manifest_catalog_invalid", "A resource manifest catalog requires the native v1 index envelope and an entries array.");
        ValidateCatalogName(catalog.Metadata.Name);
        if (!catalog.Metadata.Namespace.IsDefault)
            throw Invalid("manifest_catalog_invalid", "A resource manifest catalog cannot declare a resource namespace.");
        if (catalog.Definition.Entries.Count > ResourceManifestCatalogContract.MaximumEntries)
            throw Invalid("manifest_catalog_entry_limit", "The catalog exceeds its entry limit.");

        var identities = new HashSet<ResourceManifestIdentity>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<ResourceManifestCatalogEntry>(catalog.Definition.Entries.Count);
        foreach (var entry in catalog.Definition.Entries)
        {
            if (entry?.Identity is null)
                throw Invalid("manifest_catalog_entry_invalid", "Each catalog entry requires an exact manifest identity.");
            ValidateIdentity(entry.Identity);
            if (!identities.Add(entry.Identity))
                throw Invalid("manifest_version_conflict", "A manifest identity and version may be published only once in the catalog.");
            ValidatePath(entry.Path);
            if (!paths.Add(entry.Path))
                throw Invalid("manifest_catalog_path_duplicate", "A catalog cannot reuse a manifest path.");
            if (!IsDigest(entry.ContentDigest) || !IsDigest(entry.CanonicalDigest))
                throw Invalid("manifest_digest_invalid", "Each entry requires raw and canonical SHA-256 digests.");
            if (entry.MinimumAgentstrationVersion is { } minimum)
                RequireIdentifier(minimum, "minimum Agentstration version");
            if (!Enum.IsDefined(entry.ManagementIntent) || entry.RequiredCapabilities is null || entry.RequiredCapabilities.Count > 64)
                throw Invalid("manifest_catalog_entry_invalid", "Management intent and the capability list must be valid.");
            var capabilities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var capability in entry.RequiredCapabilities)
            {
                RequireIdentifier(capability, "required capability");
                if (!capabilities.Add(capability))
                    throw Invalid("manifest_catalog_entry_invalid", "Required capability identifiers must be unique.");
            }
            entries.Add(entry with { RequiredCapabilities = Array.AsReadOnly(capabilities.Order(StringComparer.Ordinal).ToArray()) });
        }

        return new(new(new(provider, catalog.Metadata.Name), Digest(bytes.Span)), entries.AsReadOnly());
    }

    public CatalogResourceManifest ReadManifest(
        ResourceManifestCatalogPin catalog, ResourceManifestCatalogEntry entry, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > ResourceManifestCatalogContract.MaximumManifestBytes)
            throw Invalid("manifest_size_limit", "The manifest exceeds its byte limit.");
        if (!string.Equals(entry.ContentDigest, Digest(bytes.Span), StringComparison.Ordinal))
            throw Invalid("manifest_content_mismatch", "The manifest bytes differ from the catalog pin.");
        var document = ReadDocument(bytes, entry.Path, ResourceManifestCatalogContract.MaximumManifestBytes);
        var resource = ValidateManifest(document, entry.Identity, out var bindings);
        if (!string.Equals(entry.CanonicalDigest, CanonicalDigest(document), StringComparison.Ordinal))
            throw Invalid("manifest_canonical_mismatch", "The canonical manifest differs from the catalog pin.");
        ValidateDefinition(resource, bindings);
        return new(catalog, entry, ResourceManifestCatalogContract.CanonicalFormat, document) { BindingUses = bindings };
    }

    internal BootstrapResourceDocument ReadForPreparation(
        CatalogResourceManifest manifest, out IReadOnlyList<ResourceManifestBindingUse> bindings)
    {
        if (manifest.Manifest.ValueKind != JsonValueKind.Object
            || manifest.CanonicalFormat != ResourceManifestCatalogContract.CanonicalFormat
            || manifest.Entry.CanonicalDigest != CanonicalDigest(manifest.Manifest))
            throw Invalid("manifest_canonical_mismatch", "The canonical manifest differs from the catalog pin.");
        var resource = ValidateManifest(manifest.Manifest, manifest.Entry.Identity, out bindings);
        ValidateDefinition(resource, bindings);
        return resource;
    }

    internal void ValidateDefinition(BootstrapResourceDocument resource, IReadOnlyList<ResourceManifestBindingUse> bindings)
    {
        if (!validators.Contains(resource.Kind))
            throw Invalid("manifest_definition_schema_unavailable", $"No native manifest definition validator is available for kind '{resource.Kind}'.");
        var issues = (bindings.Count == 0
                ? validators[resource.Kind].SelectMany(validator => validator.Validate(resource.Definition))
                : TemplateValidator(resource.Kind).ValidateTemplate(resource.Definition, bindings))
            .Select(issue => new ResourceValidationIssue(issue.Code, issue.Message)).ToArray();
        if (issues.Length > 0) throw new ResourceValidationException(issues);
    }

    internal IResourceManifestBindingTemplateValidator TemplateValidator(string kind)
    {
        var families = validators[kind].OfType<IResourceManifestBindingTemplateValidator>().ToArray();
        return families.Length == 1 ? families[0]
            : throw Invalid("manifest_binding_schema_unavailable", $"Kind '{kind}' requires one native binding template validator.");
    }

    /// <summary>Rejects divergent definitions under an existing version before a publisher advertises a revision.</summary>
    public static void ValidateRevision(ResourceManifestCatalogIndex previous, ResourceManifestCatalogIndex candidate)
    {
        if (previous.Pin.Identity != candidate.Pin.Identity)
            throw Invalid("manifest_catalog_pin_mismatch", "Only revisions of the same logical catalog may be compared.");
        var existing = previous.Entries.ToDictionary(entry => entry.Identity);
        foreach (var entry in candidate.Entries)
        {
            if (existing.TryGetValue(entry.Identity, out var original)
                && (original.ContentDigest != entry.ContentDigest || original.CanonicalDigest != entry.CanonicalDigest
                    || original.ManagementIntent != entry.ManagementIntent
                    || original.MinimumAgentstrationVersion != entry.MinimumAgentstrationVersion
                    || !original.RequiredCapabilities.SequenceEqual(entry.RequiredCapabilities)))
                throw Invalid("manifest_version_conflict", "A published manifest version cannot change its content or contract.");
        }
    }

    public static string Digest(ReadOnlySpan<byte> bytes) => $"sha256:{Convert.ToHexStringLower(SHA256.HashData(bytes))}";

    public static void ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 512 || Path.IsPathRooted(path)
            || path.Split('/').Any(segment => segment.Length == 0 || segment is "." or ".."
                || !string.Equals(segment, segment.Trim(), StringComparison.Ordinal) || segment.EndsWith('.')
                || IsReservedFileName(segment)
                || segment.Any(character => char.IsControl(character) || character is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')))
            throw Invalid("manifest_catalog_path_invalid", "Catalog and manifest paths must be relative forward-slash descendant paths.");
        if (Path.GetExtension(path).ToLowerInvariant() is not (".yaml" or ".yml" or ".json"))
            throw Invalid("manifest_catalog_path_invalid", "Catalog and manifest paths must end in .yaml, .yml or .json.");
    }

    internal static void ValidateReference(ResourceCatalogReference reference)
    {
        RequireIdentifier(reference.Catalog.Provider, "catalog provider");
        ValidateCatalogName(reference.Catalog.Name);
        if (reference.Manifest.Locale is not { Length: <= 128 })
            throw Invalid("manifest_locale_invalid", "A manifest locale must be canonical BCP 47 or neutral.");
        ValidateIdentity(reference.Manifest);
    }

    private static void ValidateCatalogName(string name)
    {
        RequireIdentifier(name, "catalog name");
        if (name.Contains('+') || name.Contains('_'))
            throw Invalid("manifest_catalog_invalid", "A catalog name may use ASCII letters, digits, dots and hyphens.");
    }

    private static void ValidateIdentity(ResourceManifestIdentity identity)
    {
        RequireIdentifier(identity.Kind, "kind");
        RequireIdentifier(identity.Namespace.Value, "namespace");
        RequireIdentifier(identity.Name, "name");
        RequireIdentifier(identity.Version, "manifest version");
        try
        {
            if (identity.Locale != "neutral"
                && (string.IsNullOrWhiteSpace(identity.Locale) || !string.Equals(
                    CultureInfo.GetCultureInfo(identity.Locale).Name, identity.Locale, StringComparison.Ordinal)))
                throw Invalid("manifest_locale_invalid", "A manifest locale must be canonical BCP 47 or neutral.");
        }
        catch (CultureNotFoundException)
        {
            throw Invalid("manifest_locale_invalid", "A manifest locale must be canonical BCP 47 or neutral.");
        }
    }

    private static BootstrapResourceDocument ValidateManifest(
        JsonElement document, ResourceManifestIdentity identity, out IReadOnlyList<ResourceManifestBindingUse> bindings)
    {
        var template = document.ValueKind == JsonValueKind.Object && document.TryGetProperty("bindings", out _)
            ? Deserialize<TemplateDocument>(document)
            : null;
        var resource = template is null
            ? Deserialize<BootstrapResourceDocument>(document)
            : new BootstrapResourceDocument
            {
                ApiVersion = template.ApiVersion,
                Kind = template.Kind,
                Metadata = template.Metadata,
                Definition = template.Definition
            };
        if (resource.ApiVersion != ResourceApiVersions.CoreV1 || resource.Kind != identity.Kind
            || resource.Metadata is null || resource.Metadata.Name != identity.Name
            || resource.Metadata.Namespace != identity.Namespace || resource.Definition.ValueKind != JsonValueKind.Object
            || resource.Kind is "BootstrapProfile" or ResourceManifestCatalogContract.Kind)
            throw Invalid("manifest_identity_mismatch", "The native resource manifest must have the indexed identity and an object definition.");
        bindings = template is null ? [] : ResourceManifestBindingTemplate.ReadUses(resource.Definition, template.Bindings);
        return resource;
    }

    private sealed record TemplateDocument
    {
        public string ApiVersion { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty;
        public ResourceMetadata Metadata { get; init; } = new();
        public JsonElement Definition { get; init; }
        public required IReadOnlyList<ResourceManifestBindingSlot> Bindings { get; init; }
    }

    private static T Deserialize<T>(JsonElement document)
    {
        try
        {
            return document.Deserialize<T>(StrictJson)
                ?? throw Invalid("manifest_document_invalid", "The manifest is empty.");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or FormatException or InvalidOperationException)
        {
            throw Invalid("manifest_document_invalid", "The manifest does not conform to the declared native envelope.");
        }
    }

    public static JsonElement ReadIndexDocument(ReadOnlyMemory<byte> bytes, string path) =>
        ReadDocument(bytes, path, ResourceManifestCatalogContract.MaximumIndexBytes);

    private static JsonElement ReadDocument(ReadOnlyMemory<byte> bytes, string path, int maximumBytes)
    {
        ValidatePath(path);
        if (bytes.Length > maximumBytes)
            throw Invalid("manifest_size_limit", "The document exceeds its byte limit.");
        try
        {
            if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                _ = StrictUtf8.GetCharCount(bytes.Span);
                using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
                {
                    MaxDepth = MaximumDepth,
                    AllowDuplicateProperties = false
                });
                return document.RootElement.Clone();
            }

            var text = StrictUtf8.GetString(bytes.Span);
            var parser = new Parser(new StringReader(text));
            var depth = 0;
            var documents = 0;
            while (parser.MoveNext())
            {
                switch (parser.Current)
                {
                    case AnchorAlias:
                        throw Invalid("manifest_document_invalid", "Manifest YAML aliases are not supported.");
                    case MappingStart or SequenceStart:
                        if (++depth > MaximumDepth)
                            throw Invalid("manifest_document_invalid", "The manifest exceeds its nesting limit.");
                        break;
                    case MappingEnd or SequenceEnd:
                        depth--;
                        break;
                    case DocumentStart:
                        documents++;
                        break;
                }
            }
            if (documents != 1)
                throw Invalid("manifest_document_invalid", "A catalogued manifest requires exactly one YAML document.");
            return JsonSerializer.SerializeToElement(JsonValue(StrictYaml.Deserialize<object?>(text)), StrictJson);
        }
        catch (Exception exception) when (exception is JsonException or YamlException or ArgumentException or InvalidOperationException)
        {
            throw Invalid("manifest_document_invalid", "The manifest contains invalid or ambiguous JSON or YAML.");
        }
    }

    private static object? JsonValue(object? value) => value switch
    {
        IDictionary<object, object> map => map.ToDictionary(
            pair => pair.Key is string name ? name : throw Invalid("manifest_document_invalid", "YAML property names must be strings."),
            pair => JsonValue(pair.Value),
            StringComparer.Ordinal),
        IList<object> items => items.Select(JsonValue).ToArray(),
        _ => value
    };

    public static string CanonicalDigest(JsonElement document)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) WriteCanonical(writer, document);
        return Digest(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                string? previous = null;
                foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    if (string.Equals(previous, property.Name, StringComparison.Ordinal))
                        throw Invalid("manifest_document_invalid", "Manifest property names must be unique.");
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                    previous = property.Name;
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(CanonicalNumber(value.GetRawText()));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private static string CanonicalNumber(string token)
    {
        var exponentStart = token.AsSpan().IndexOfAny('e', 'E');
        var significand = exponentStart < 0 ? token.AsSpan() : token.AsSpan(0, exponentStart);
        var exponent = 0;
        if (exponentStart >= 0 && !int.TryParse(token.AsSpan(exponentStart + 1), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out exponent))
            throw Invalid("manifest_document_invalid", "Manifest numeric exponent is outside the supported range.");
        var negative = significand[0] == '-';
        if (negative) significand = significand[1..];
        var point = significand.IndexOf('.');
        var digits = point < 0 ? significand.ToString() : string.Concat(significand[..point], significand[(point + 1)..]);
        var coefficient = digits.AsSpan().TrimStart('0');
        if (coefficient.IsEmpty) return "0";
        var shortened = coefficient.TrimEnd('0');
        var scale = (long)exponent + coefficient.Length - shortened.Length;
        if (point >= 0) scale -= significand.Length - point - 1;
        if (scale is < int.MinValue or > int.MaxValue)
            throw Invalid("manifest_document_invalid", "Manifest numeric exponent is outside the supported range.");
        var integral = (negative ? "-" : "") + shortened.ToString();
        return scale == 0 ? integral : integral + "e" + scale.ToString(CultureInfo.InvariantCulture);
    }

    private static bool IsReservedFileName(string pathSegment)
    {
        var device = pathSegment.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal)
                || device.StartsWith("LPT", StringComparison.Ordinal))
                && (char.IsAsciiDigit(device[3]) || device[3] is '¹' or '²' or '³');
    }

    internal static bool IsDigest(string value) =>
        value is { Length: 71 } && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.AsSpan(7).ToArray().All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');

    private static void RequireIdentifier(string value, string field)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128 || !char.IsAsciiLetterOrDigit(value[0])
            || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '+' or '_')))
            throw Invalid("manifest_identity_invalid", $"The {field} must be a portable identifier.");
    }

    internal static ResourceValidationException Invalid(string code, string message) => new([new(code, message)]);

    private sealed record IndexDocument(
        string ApiVersion, string Kind, ResourceMetadata Metadata, IndexDefinition Definition);
    private sealed record IndexDefinition(IReadOnlyList<ResourceManifestCatalogEntry> Entries);
}
