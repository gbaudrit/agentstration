using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Packs;

internal static class PortablePackProfile
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static bool SupportsBinding(PackBindingTargetKind kind) =>
        Enum.TryParse<BootstrapBindingTargetKind>(kind.ToString(), out var target) && Enum.IsDefined(target);

    internal static void ValidateVersion(string version)
    {
        var parts = version.Split('.');
        if (version.Length > 64 || parts.Length != 3 || parts.Any(part =>
                part.Length == 0 || part.Length > 1 && part[0] == '0' || !part.All(char.IsAsciiDigit)))
            throw new PackValidationException("pack_portable_profile_version_invalid", "Use an exact three-part version such as 1.0.0 for a portable Pack profile.");
    }

    internal static (PackManifest Manifest, IReadOnlyList<(string Path, JsonElement Manifest)> Documents) Index(
        PackManifest pack, IReadOnlyList<(string Path, JsonElement Manifest)> documents)
    {
        var metadata = pack.Metadata;
        var identity = new PackIdentity(metadata.Publisher, metadata.Name);
        var profile = new PackProfileEntry
        {
            Name = metadata.Name,
            Namespace = identity.Namespace.Value,
            Version = metadata.Version,
            Path = $"profiles/{metadata.Name}/profile.json",
            Resources = documents.Select(document => document.Path).ToArray()
        };
        var indexed = pack with
        {
            Definition = pack.Definition with { Resources = [], Profiles = [profile], Bindings = [] }
        };
        return (indexed, [.. documents, (profile.Path, Descriptor(metadata, profile, pack.Definition.Bindings))]);
    }

    internal static (PackManifest Manifest, string Path, JsonElement Document) UpdateDescriptor(
        PackManifest pack, PackProfileContent profile)
    {
        ValidateVersion(pack.Metadata.Version);
        var entry = pack.Definition.Profiles!.Single() with { Version = pack.Metadata.Version };
        var descriptor = JsonNode.Parse(profile.Descriptor!.Value.GetRawText())!.AsObject();
        var definition = descriptor["definition"]!.AsObject();
        definition["version"] = entry.Version;
        definition["displayName"] = pack.Metadata.DisplayName;
        definition["description"] = pack.Metadata.Description;
        return (pack with { Definition = pack.Definition with { Profiles = [entry] } }, entry.Path,
            JsonSerializer.SerializeToElement(descriptor, JsonOptions));
    }

    internal static JsonElement Definition(JsonElement native, PackCompositionResourceKey key)
    {
        if (native.ValueKind != JsonValueKind.Object || !native.TryGetProperty("apiVersion", out var version)
            || version.ValueKind != JsonValueKind.String || version.GetString() != ResourceApiVersions.CoreV1
            || !native.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != key.Kind
            || !native.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object
            || !metadata.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString() != key.Name
            || !native.TryGetProperty("definition", out var definition) || definition.ValueKind != JsonValueKind.Object)
            throw new PackValidationException("pack_portable_definition_invalid", $"Export a native portable definition for '{key.Kind}/{key.Name}'.");

        if (native.TryGetProperty("knowledgeRequirements", out _) || native.TryGetProperty("privateStoreRequirements", out _)
            || key.Kind != "Knowledge" && native.TryGetProperty("publication", out _)
            || key.Kind == "Agent" && definition.TryGetProperty("toolSets", out var toolSets)
                && toolSets.ValueKind == JsonValueKind.Array && toolSets.GetArrayLength() > 0)
            throw new PackValidationException("pack_portable_definition_unsupported",
                $"'{key.Kind}/{key.Name}' uses a Pack-specific publication or requirement that has no portable profile export.");

        var body = JsonNode.Parse(definition.GetRawText())!.AsObject();
        if (key.Kind == "Knowledge" && native.TryGetProperty("publication", out var publication))
        {
            body = new JsonObject { ["content"] = body };
            if (publication.ValueKind == JsonValueKind.String) body["publish"] = publication.GetString();
        }
        ValidateBody(body, key);
        return JsonSerializer.SerializeToElement(new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = key.Kind,
            Metadata = new() { Name = key.Name, Namespace = key.NamespaceValue },
            Definition = JsonSerializer.SerializeToElement(body, JsonOptions)
        }, JsonOptions);
    }

    private static JsonElement Descriptor(PackMetadata metadata, PackProfileEntry profile, IReadOnlyList<PackBindingRequirement> bindings) =>
        JsonSerializer.SerializeToElement(new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = "BootstrapProfile",
            Metadata = new() { Name = profile.Name, Namespace = new ResourceNamespace(profile.Namespace) },
            Definition = JsonSerializer.SerializeToElement(new
            {
                profile.Version,
                metadata.DisplayName,
                metadata.Description,
                TargetScope = "workspace",
                Bindings = bindings.Select(binding => new { binding.Name, binding.TargetKind, binding.DisplayName, binding.Description, binding.Required })
            }, JsonOptions)
        }, JsonOptions);

    private static void ValidateBody(JsonNode node, PackCompositionResourceKey key)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
                if (item is not null) ValidateBody(item, key);
            return;
        }
        if (node is not JsonObject obj) return;

        if (obj.Count == 2 && obj["binding"] is JsonValue && obj["referenceKind"] is JsonValue referenceKind
            && referenceKind.TryGetValue<string>(out var kind) && kind is "parameter" or "secret")
            obj.Remove("referenceKind");

        foreach (var (name, value) in obj.ToArray())
        {
            if (value is null or JsonValue
                && name is "uid" or "scopeRef" or "resourceUid" or "revisionUid" or "targetUid" or "workspaceUid" or "tenantUid" or "definitionHash" or "eTag")
            {
                if (value is not null && !(value is JsonValue scalar && scalar.TryGetValue<Guid>(out var uid) && uid == Guid.Empty))
                    throw new PackValidationException("pack_portable_definition_target_bound",
                        $"Replace the installation-specific '{name}' on '{key.Kind}/{key.Name}' with a portable reference.");
                obj.Remove(name);
            }
            else if ((name is "apiKey" or "password" or "accessToken" or "refreshToken" or "clientSecret" or "secretValue")
                && value is JsonValue literal && literal.ToString().Length != 0)
            {
                throw new PackValidationException("pack_portable_definition_credential",
                    $"Replace literal credentials on '{key.Kind}/{key.Name}' with a Secret binding.");
            }
            else if (value is not null)
            {
                ValidateBody(value, key);
            }
        }
    }
}
