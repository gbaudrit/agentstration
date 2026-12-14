using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentstration.Aep.Abstractions;

public static class AepStoreTypeProtocol
{
    public const string Capability = "aep.store-types";
    public const string Version = "1.0";
    public const string LifecycleProfile = "asc.store/1";

    public static string Digest(AepStoreTypeVersion version) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(version, AepProtocol.JsonOptions)));
}

public sealed record AepStorageTypePin(string Id, string Version, string Digest);

public sealed record AepStoreTypeContribution(string Id, string DisplayName, string PreferredVersion,
    IReadOnlyList<AepStoreTypeVersion> Versions, string? Description = null);

public sealed record AepStoreTypeVersion(string Version, string OptionSchemaDigest, JsonElement OptionSchema,
    IReadOnlyList<AepStorageTypePin> CompatibleStorageTypes, IReadOnlyList<AepStoreProfileBinding> Profiles,
    IReadOnlyList<AepStorageOperationBinding> NativeOperations, bool Deprecated = false)
{
    public bool Supports(AepStorageTypePin storage) => CompatibleStorageTypes.Contains(storage);

    public AepStorageOperationBinding? FindOperation(string profile, string version, string operation) =>
        Profiles.SingleOrDefault(binding => binding.Profile == profile && binding.Version == version)?
            .Operations.SingleOrDefault(binding => binding.Operation == operation);
}

/// <summary>Version is an exact profile release. Contract revision and MCP protocol version are independent.</summary>
public sealed record AepStoreProfileBinding(string Profile, string Version, string Contract, string ContractRevision,
    IReadOnlyList<AepStorageOperationBinding> Operations);

public sealed record AepStorageOperationBinding(string Operation, AepMcpToolMapping Mcp, string McpProtocolVersion,
    AepStorageOperationSchema Input, AepStorageOperationSchema Output, IReadOnlyList<AepStorageProtectedInput> ProtectedInputs,
    AepStoreDeletionGuarantee? DeletionGuarantee = null, int MaximumArgumentBytes = 16_384, int MaximumResultBytes = 25_000);

public sealed record AepStorageOperationSchema(string Digest, JsonElement Schema)
{
    public static AepStorageOperationSchema From(JsonElement schema) => new(AepSchemaDigest.Compute(schema), schema.Clone());
}

/// <summary>InputPath is a JSON pointer to a declared input. Role selects a bound resource and Kind verifies it.</summary>
public sealed record AepStorageProtectedInput(string InputPath, string Role, string Kind);

[JsonConverter(typeof(JsonStringEnumConverter<AepStoreDeletionGuarantee>))]
public enum AepStoreDeletionGuarantee
{
    [JsonStringEnumMemberName("logical")] Logical,
    [JsonStringEnumMemberName("active-data")] ActiveData
}

public static partial class AepStoreTypeDescriptorValidator
{
    private const int MaximumTypes = 32;
    private const int MaximumOperations = 64;

    public static IReadOnlyList<string> Validate(AepManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var errors = new List<string>();
        var types = manifest.Contributions.StoreTypes ?? [];
        var advertised = manifest.Capabilities.TryGetValue(AepStoreTypeProtocol.Capability, out var capability);
        if (advertised != (types.Count > 0) || advertised && capability?.Version != AepStoreTypeProtocol.Version)
            errors.Add("Store type capability and contributions must agree on version 1.0.");
        if (types.Count > MaximumTypes || types.Any(type => type is null)
            || types.Select(type => type.Id).Distinct(StringComparer.Ordinal).Count() != types.Count)
            return ["Store contributions must have at most 32 unique, non-null types."];
        var storages = manifest.Contributions.StorageTypes ?? [];
        var servers = (manifest.Mcp?.Servers ?? []).Select(server => server.Id).ToHashSet(StringComparer.Ordinal);
        var publicTools = (manifest.Contributions.Tools ?? []).Select(tool => tool.Mcp).ToHashSet();
        var lifecycleTools = new HashSet<AepMcpToolMapping>();
        var businessTools = new HashSet<AepMcpToolMapping>(publicTools);
        foreach (var storage in storages.OfType<AepStorageTypeContribution>())
            foreach (var operation in (storage.Versions ?? []).OfType<AepStorageTypeVersion>()
                .SelectMany(version => version.NativeOperations ?? []))
                if (operation?.Mcp is { } route) businessTools.Add(route);

        foreach (var type in types)
        {
            if (!Member(type.Id) || string.IsNullOrWhiteSpace(type.DisplayName) || type.DisplayName.Length > 200
                || type.Versions is not { Count: > 0 and <= MaximumTypes } || type.Versions.Any(version => version is null)
                || type.Versions.Select(version => version.Version).Distinct(StringComparer.Ordinal).Count() != type.Versions.Count
                || !type.Versions.Any(version => version.Version == type.PreferredVersion))
            {
                errors.Add("Invalid Store type identity or versions.");
                continue;
            }

            foreach (var version in type.Versions)
                ValidateVersion(version, storages, servers, lifecycleTools, businessTools, errors);
        }

        if (lifecycleTools.Overlaps(businessTools))
            errors.Add("Lifecycle routes cannot also be declared as ordinary tools or business operations.");
        return errors;
    }

    private static void ValidateVersion(AepStoreTypeVersion version, IReadOnlyList<AepStorageTypeContribution> storages,
        HashSet<string> servers, HashSet<AepMcpToolMapping> lifecycleTools, HashSet<AepMcpToolMapping> businessTools,
        List<string> errors)
    {
        if (!Member(version.Version) || !Schema(version.OptionSchema, version.OptionSchemaDigest))
            errors.Add("Invalid Store type option schema, digest or version.");
        if (version.CompatibleStorageTypes is not { Count: > 0 and <= MaximumTypes }
            || version.CompatibleStorageTypes.Any(pin => pin is null || !MatchesStorage(pin, storages))
            || version.CompatibleStorageTypes.Distinct().Count() != version.CompatibleStorageTypes.Count)
            errors.Add("Store type version must pin unique, compatible Storage type contributions.");
        if (version.Profiles is not { Count: <= 16 } || version.Profiles.Any(profile => profile is null)
            || version.Profiles.Select(profile => (profile.Profile, profile.Version)).Distinct().Count() != version.Profiles.Count)
        {
            errors.Add("Store profiles must have unique exact identities and versions.");
            return;
        }
        var routes = new Dictionary<AepMcpToolMapping, string>();
        ValidateOperations(version.NativeOperations, null, servers, routes, lifecycleTools, businessTools, errors);
        foreach (var profile in version.Profiles)
        {
            if (!SupportedProfile(profile)
                || profile.Operations is not { Count: > 0 and <= MaximumOperations })
            {
                errors.Add("Invalid or unsupported Store contract profile.");
                continue;
            }

            ValidateOperations(profile.Operations, profile.Profile, servers, routes, lifecycleTools, businessTools, errors);
            if (profile.Profile == AepStoreTypeProtocol.LifecycleProfile
                && !profile.Operations.Any(operation => operation?.Operation == "store.ensure"))
                errors.Add("The ASC Store lifecycle profile requires store.ensure.");
        }
        if (version.Profiles.Count == 0 && version.NativeOperations is { Count: 0 })
            errors.Add("A Store type must offer at least one operation.");
    }

    private static bool MatchesStorage(AepStorageTypePin pin, IReadOnlyList<AepStorageTypeContribution> storages) =>
        storages.OfType<AepStorageTypeContribution>().Any(storage => storage.Id == pin.Id
            && storage.Versions?.OfType<AepStorageTypeVersion>().Any(version => version.Version == pin.Version
                && AepStorageProtocol.Digest(version) == pin.Digest) == true);

    private static bool SupportedProfile(AepStoreProfileBinding profile) =>
        profile.Profile is AepStoreTypeProtocol.LifecycleProfile or "asc.content/1" or "asc.documents/1"
        && profile.Contract == AepStorageProtocol.Contract && profile.ContractRevision == AepStorageProtocol.ContractRevision
        && profile.Version is { Length: > 0 and <= 32 } && StableMajorOne().IsMatch(profile.Version);

    [System.Text.RegularExpressions.GeneratedRegex(@"\A1\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking)]
    private static partial System.Text.RegularExpressions.Regex StableMajorOne();

    internal static void ValidateDirectOperations(IReadOnlyList<AepStorageOperationBinding> operations,
        HashSet<string> servers, List<string> errors) =>
        ValidateOperations(operations, null, servers, new(), new(), new(), errors, direct: true);

    private static void ValidateOperations(IReadOnlyList<AepStorageOperationBinding> operations, string? profile,
        HashSet<string> servers, Dictionary<AepMcpToolMapping, string> routes, HashSet<AepMcpToolMapping> lifecycleTools,
        HashSet<AepMcpToolMapping> businessTools, List<string> errors, bool direct = false)
    {
        if (operations is not { Count: <= MaximumOperations } || operations.Any(operation => operation is null)
            || operations.Select(operation => operation.Operation).Distinct(StringComparer.Ordinal).Count() != operations.Count)
        {
            errors.Add("Invalid or duplicate Storage operation bindings.");
            return;
        }
        var lifecycle = profile == AepStoreTypeProtocol.LifecycleProfile;
        foreach (var operation in operations)
        {
            if (!Member(operation.Operation) || !OperationBelongsToProfile(profile, operation.Operation)
                || operation.Mcp is null || !Member(operation.Mcp.Tool) || !servers.Contains(operation.Mcp.Server)
                || operation.McpProtocolVersion != AepStorageProtocol.McpProtocolVersion
                || operation.Input is null || !Schema(operation.Input.Schema, operation.Input.Digest)
                || operation.Output is null || !Schema(operation.Output.Schema, operation.Output.Digest)
                || operation.MaximumArgumentBytes is < 1 or > 100_000 || operation.MaximumResultBytes is < 1 or > 200_000
                || operation.ProtectedInputs is not { Count: <= 16 }
                || operation.ProtectedInputs.Any(input => !ValidProtectedInput(input, operation.Input.Schema, direct))
                || OverlappingInputs(operation.ProtectedInputs)
                || lifecycle && operation.ProtectedInputs.Count != 0
                || (lifecycle && operation.Operation == "store.delete"
                    ? operation.DeletionGuarantee is null || !Enum.IsDefined(operation.DeletionGuarantee.Value)
                    : operation.DeletionGuarantee is not null))
            {
                errors.Add("Invalid Storage operation mapping, schema, guarantee or protected input.");
                continue;
            }

            // Exact profile versions may share one wire route only for an identical operation and schema.
            var identity = DigestOperation(profile, operation);
            if (routes.TryGetValue(operation.Mcp, out var prior) && prior != identity)
                errors.Add("An MCP route cannot map to different Store operations or contracts.");
            routes[operation.Mcp] = identity;
            (lifecycle ? lifecycleTools : businessTools).Add(operation.Mcp);
        }
    }

    private static string DigestOperation(string? profile, AepStorageOperationBinding operation)
    {
        var wire = JsonSerializer.SerializeToUtf8Bytes(new { profile, operation }, AepProtocol.JsonOptions);
        return Convert.ToHexStringLower(SHA256.HashData(wire));
    }

    private static bool OperationBelongsToProfile(string? profile, string operation) => profile switch
    {
        AepStoreTypeProtocol.LifecycleProfile => operation is "store.ensure" or "store.inspect" or "store.delete",
        "asc.content/1" => operation is "describe" or "list" or "stat" or "read_blob" or "read_text"
            or "write_blob" or "write_text" or "close_read" or "abort_write" or "write_status",
        "asc.documents/1" => operation is "describe" or "get" or "put" or "delete" or "query"
            or "check_model" or "ingest" or "ingest_related" or "follow_related" or "write"
            or "prepare" or "seal" or "inspect" or "retire",
        null => !operation.StartsWith("store.", StringComparison.Ordinal),
        _ => false
    };

    private static bool ValidProtectedInput(AepStorageProtectedInput? input, JsonElement schema, bool direct)
    {
        if (input is null || !Member(input.Role) || !Member(input.Kind) || direct && input.Kind == "Store"
            || input.InputPath is not { Length: > 1 and <= 256 } || input.InputPath[0] != '/')
            return false;
        foreach (var segment in input.InputPath[1..].Split('/'))
        {
            if (segment.Length == 0 || !ValidPointerSegment(segment) || schema.ValueKind != JsonValueKind.Object
                || !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object
                || !properties.TryGetProperty(segment.Replace("~1", "/", StringComparison.Ordinal)
                    .Replace("~0", "~", StringComparison.Ordinal), out schema))
                return false;
        }
        return schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String && type.GetString() == "string";
    }

    private static bool ValidPointerSegment(string segment)
    {
        for (var index = 0; index < segment.Length; index++)
            if (segment[index] == '~' && (++index >= segment.Length || segment[index] is not ('0' or '1')))
                return false;
        return true;
    }

    private static bool OverlappingInputs(IReadOnlyList<AepStorageProtectedInput> inputs) =>
        inputs.Select((input, index) => inputs.Skip(index + 1).Any(other =>
            input.InputPath == other.InputPath || input.InputPath.StartsWith(other.InputPath + "/", StringComparison.Ordinal)
            || other.InputPath.StartsWith(input.InputPath + "/", StringComparison.Ordinal))).Any(overlap => overlap);

    private static bool Schema(JsonElement schema, string digest) => schema.ValueKind == JsonValueKind.Object
        && schema.GetRawText().Length <= 16_384 && digest == AepSchemaDigest.Compute(schema);

    private static bool Member(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
}
