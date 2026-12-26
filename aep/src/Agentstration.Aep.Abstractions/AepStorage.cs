using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentstration.Aep.Abstractions;

public static class AepStorageProtocol
{
    public const string Contract = "agentstration.storage.contracts.mcp.v1";
    public const string ContractRevision = "1.0";
    public const string McpProtocolVersion = "2026-07-28";
    public const string Capability = "aep.storage-types";
    public const string ContributionKind = "storage-type";
    public const string DocumentCapability = "aep.storage-documents";
    public const string Version = "1.0";
    public const string BindingPath = "/aep/storage/bindings";
    public const string BindingHeader = "X-Agentstration-Asc-Binding";
    public static string Digest(AepStorageTypeVersion version) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(version, AepProtocol.JsonOptions)));
}

public sealed record AepStorageRequirement(string Id, bool Required, AepValueType Type, AepValueProtection Protection, string? Format = null);
public sealed record AepStorageCapabilities(bool List, bool Stat, bool Read, bool Write,
    bool Delete = false, bool StableVersions = false, bool DurableRetention = false);
public sealed record AepStorageLimits(int MaximumPageSize, int MaximumReadBytes, int MaximumWriteBytes);
public sealed record AepStorageAscMapping(string Profile, string McpServer, string ToolPrefix,
    string ProviderId, string ProviderVersion, string BindingPath = AepStorageProtocol.BindingPath)
{
    public required string Contract { get; init; }
    public required string Revision { get; init; }
    public required string McpProtocolVersion { get; init; }
}
public sealed record AepStorageTypeVersion(string Version, string SchemaDigest, JsonElement ConfigurationSchema,
    string EnvelopeSchemaDigest, JsonElement EnvelopeSchema, bool RequiresConnectedService,
    IReadOnlyList<AepStorageRequirement> Requirements, AepStorageCapabilities Capabilities,
    AepStorageLimits Limits, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AepStorageAscMapping? Asc, bool Deprecated = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AepStorageOperationBinding>? NativeOperations { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AepStorageDocumentCapabilities? Documents { get; init; }
}
public sealed record AepStorageQueryProfile(string Id, string Version, string Encoding);
public sealed record AepStorageStructuredCapability(string ModelFormat, string ModelDialect,
    AepStorageQueryProfile Ingestion, AepStorageQueryProfile Query, IReadOnlyList<string> SupportedConstructs);

public sealed record AepStorageDocumentCapabilities(bool Get, bool Put, bool Delete, bool Query,
    bool ImmutablePublications, IReadOnlyList<AepStorageQueryProfile> QueryProfiles)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DocumentSelection { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AepStorageStructuredCapability>? Structured { get; init; }
}
public sealed record AepStorageTypeContribution(string Id, string DisplayName, string PreferredVersion,
    IReadOnlyList<AepStorageTypeVersion> Versions, string? Description = null);

/// <summary>Protected authenticated configuration exchange; never a content Tool's business arguments.</summary>
public sealed record AepStorageBindingRequest(string ContributionId, string Version, string Digest,
    JsonElement Store, IReadOnlyList<AepBoundValue> Connection, JsonElement Configuration, JsonElement Envelope,
    JsonElement DatasetRule, string AuthorizationRevision, DateTimeOffset ExpiresAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AepStorageOperationSelection? OperationSelection { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? DocumentCollections { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? DocumentSelection { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ModelBinding { get; init; }
    public override string ToString() => "[REDACTED]";
}
public sealed record AepStorageBindingLease(string Token, DateTimeOffset ExpiresAt)
{
    public override string ToString() => "[REDACTED]";
}

public static class AepStorageDescriptorValidator
{
    public static IReadOnlyList<string> Validate(AepManifest manifest)
    {
        var errors = new List<string>();
        var types = manifest.Contributions.StorageTypes ?? [];
        var advertised = manifest.Capabilities.TryGetValue(AepStorageProtocol.Capability, out var capability);
        if (advertised != (types.Count > 0) || advertised && capability!.Version != AepStorageProtocol.Version)
            errors.Add("Storage type capability and contributions must agree on version 1.0.");
        if (types.Count > 32 || types.Any(t => t is null))
            return ["Storage contributions must contain at most 32 non-null types."];
        if (types.Select(t => t.Id).Distinct(StringComparer.Ordinal).Count() != types.Count)
            errors.Add("At most 32 unique Storage types are supported.");
        var requirements = types.SelectMany(t => t.Versions?.Take(32).OfType<AepStorageTypeVersion>() ?? [])
            .SelectMany(v => v.Requirements?.Take(64).OfType<AepStorageRequirement>() ?? []).ToArray();
        if (requirements.Length > 0 && (!manifest.Capabilities.TryGetValue(AepCapabilityNames.BoundValues, out var boundValues)
            || boundValues.Version != AepProtocol.BoundValuesCapabilityVersion))
            errors.Add("Storage requirements need the supported bound-values capability.");
        if (requirements.Any(r => r.Protection == AepValueProtection.Secured)
            && (!manifest.Capabilities.TryGetValue(AepCapabilityNames.SecretAccess, out var secretAccess)
                || secretAccess.Version != AepProtocol.SecretAccessVersion))
            errors.Add("Secured Storage requirements need the supported Secret access capability.");
        var servers = (manifest.Mcp?.Servers ?? []).Select(server => server.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var type in types.Take(32))
        {
            if (!TypeId(type.Id) || string.IsNullOrWhiteSpace(type.DisplayName) || type.DisplayName.Length > 200
                || type.Versions is not { Count: > 0 and <= 32 }
                || type.Versions.Any(v => v is null)
                || type.Versions.Select(v => v.Version).Distinct(StringComparer.Ordinal).Count() != type.Versions.Count
                || !type.Versions.Any(v => v.Version == type.PreferredVersion))
            { errors.Add("Invalid Storage type identity or versions."); continue; }
            foreach (var version in type.Versions)
            {
                if (!Member(version.Version) || version.Version.Length > 64 || version.ConfigurationSchema.ValueKind != JsonValueKind.Object
                    || version.EnvelopeSchema.ValueKind != JsonValueKind.Object
                    || version.ConfigurationSchema.GetRawText().Length > 16384 || version.EnvelopeSchema.GetRawText().Length > 16384
                    || version.SchemaDigest != AepSchemaDigest.Compute(version.ConfigurationSchema)
                    || version.EnvelopeSchemaDigest != AepSchemaDigest.Compute(version.EnvelopeSchema))
                    errors.Add("Invalid Storage type schema or digest.");
                if (version.Requirements is null || version.Requirements.Count > 64
                    || version.Requirements.Any(r => r is null)
                    || version.Requirements.Any(r => !RequirementId(r.Id) || !Enum.IsDefined(r.Type) || !Enum.IsDefined(r.Protection) || r.Format?.Length > 128)
                    || version.Requirements.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != version.Requirements.Count
                    || !version.RequiresConnectedService && version.Requirements.Count != 0)
                    errors.Add("Invalid Storage requirements.");
                if (version.Asc is { } mapping && (mapping.Profile is not ("asc.content/1" or "asc.documents/1") || mapping.ToolPrefix is not { Length: > 0 and <= 64 }
                    || mapping.Contract != AepStorageProtocol.Contract || mapping.Revision != AepStorageProtocol.ContractRevision
                    || mapping.McpProtocolVersion != AepStorageProtocol.McpProtocolVersion
                    || !mapping.ToolPrefix.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
                    || !Member(mapping.ProviderId) || !Member(mapping.ProviderVersion)
                    || !Member(mapping.McpServer)
                    || mapping.BindingPath != AepStorageProtocol.BindingPath
                    || !servers.Contains(mapping.McpServer)))
                    errors.Add("Storage operations must map to a declared MCP server and the known ASC content or document profile.");
                if (version.NativeOperations is { } native)
                    AepStoreTypeDescriptorValidator.ValidateDirectOperations(native, servers, errors);
                if (version.Asc is null && version.Capabilities is { } capabilities
                    && (capabilities.List || capabilities.Stat || capabilities.Read || capabilities.Write))
                    errors.Add("A Storage type without an ASC mapping cannot advertise ASC content operations.");
                if (version.Documents is { } documents)
                {
                    if (version.Asc?.Profile != "asc.documents/1"
                        || !manifest.Capabilities.TryGetValue(AepStorageProtocol.DocumentCapability, out var documentCapability) || documentCapability.Version != "1.0"
                        || documents.QueryProfiles is not { Count: <= 8 } || documents.Query && documents.QueryProfiles.Count == 0
                        || documents.QueryProfiles.Any(p => string.IsNullOrWhiteSpace(p.Id) || p.Id.Length > 128 || !Member(p.Version) || string.IsNullOrWhiteSpace(p.Encoding) || p.Encoding.Length > 128)
                        || documents.QueryProfiles.Select(p => (p.Id, p.Version, p.Encoding)).Distinct().Count() != documents.QueryProfiles.Count)
                        errors.Add("Document storage requires an explicit versioned document capability and bounded query profiles.");
                    if (documents.Structured is { } structured && (!documents.ImmutablePublications || documents.QueryProfiles is null
                        || structured is not { Count: > 0 and <= 32 } || structured.Any(item => item is null
                            || !ProfilePart(item.ModelFormat) || !ProfilePart(item.ModelDialect) || !Profile(item.Ingestion) || !Profile(item.Query)
                            || !documents.QueryProfiles.Contains(item.Query) || item.SupportedConstructs is not { Count: > 0 and <= 64 }
                            || item.SupportedConstructs.Any(value => !ProfilePart(value))
                            || item.SupportedConstructs.Distinct(StringComparer.Ordinal).Count() != item.SupportedConstructs.Count)
                        || structured.Select(item => (item.ModelFormat, item.ModelDialect, item.Ingestion, item.Query)).Distinct().Count() != structured.Count))
                        errors.Add("Structured storage requires unique, bounded model, ingestion and query combinations.");
                }
                else if (version.Asc?.Profile == "asc.documents/1") errors.Add("Document mappings require document capability declarations.");
                if (version.Capabilities is null || version.Capabilities.Delete || version.Capabilities.StableVersions || version.Capabilities.DurableRetention
                    || version.Limits is null || version.Limits.MaximumPageSize is < 1 or > 100
                    || version.Limits.MaximumReadBytes is < 1 or > 65536 || version.Limits.MaximumWriteBytes is < 1 or > 65536)
                    errors.Add("Storage capabilities or limits exceed the implemented ASC content profile.");
            }
        }
        return errors;
    }
    private static bool Profile(AepStorageQueryProfile? profile) =>
        profile is not null && ProfilePart(profile.Id) && Member(profile.Version) && ProfilePart(profile.Encoding);
    private static bool ProfilePart(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl);
    private static bool Member(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    private static bool TypeId(string? value) => !string.IsNullOrEmpty(value) && value.Length <= 128
        && char.IsAsciiLetterOrDigit(value[0]) && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-');
    private static bool RequirementId(string? value) => !string.IsNullOrEmpty(value) && value.Length <= 64
        && value[0] is >= 'a' and <= 'z' && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
}
