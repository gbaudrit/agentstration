using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentstration.Asc.Abstractions;

public static class AscStoreLifecycle
{
    public const string Profile = "asc.store/1";
    public const string Ensure = "store.ensure";
    public const string Inspect = "store.inspect";
    public const string Delete = "store.delete";
    public const int MaximumConfigurationBytes = 16_384;

    public static bool IsOperation(string operation) => operation is Ensure or Inspect or Delete;

    public static string ConfigurationDigest(JsonElement configuration)
    {
        AscValidation.Require(configuration.ValueKind == JsonValueKind.Object
            && configuration.GetRawText().Length <= MaximumConfigurationBytes,
            "invalid_configuration", "A bounded Store configuration object is required.");
        AscDocumentValidation.ValidateJson(configuration);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(configuration, AscContract.JsonOptions);
        AscValidation.Require(bytes.Length <= MaximumConfigurationBytes,
            "invalid_configuration", "Store configuration exceeds its byte limit.");
        return "sha256:" + AscValidation.Digest(bytes);
    }

    public static void ValidateBinding(AscStoreLifecycleBinding binding, string operation, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(clock);
        AscValidation.Require(IsOperation(operation) && binding.Operation == operation
            && binding.Target is { InstallationUid: var installationUid, StoreUid: var storeUid }
            && installationUid != Guid.Empty && storeUid != Guid.Empty, "forbidden",
            "The exact Store lifecycle operation and target are not authorized.");
        AscValidation.RequestId(binding.Target.OwningScope);
        AscValidation.RequestId(binding.AuthorizationRevision);
        AscValidation.Deadline(binding.ExpiresAt, clock);
        AscValidation.Require(binding.ExpectedConfigurationDigest == ConfigurationDigest(binding.Configuration),
            "invalid_configuration", "Store configuration differs from the admitted configuration.");
        AscValidation.Require(ValidLocator(binding.Locator), "invalid_configuration", "Invalid protected Store locator.");
    }

    public static void ValidateResult(string operation, AscStoreLifecycleResult result)
    {
        AscValidation.Require(result is not null, "invalid_result", "Missing Store lifecycle result.");
        var status = result.Status;
        var validStatus = Statuses(operation).Contains(status);
        AscValidation.Require(IsOperation(operation) && validStatus && ValidLocator(result.Locator)
            && (result.Locator is null || operation == Ensure && status == AscStoreLifecycleStatus.Ready),
            "invalid_result", "The response does not match the Store lifecycle operation.");
        AscValidation.Require(operation == Delete && status == AscStoreLifecycleStatus.Deleted
                ? result.Removal is { } removal && Enum.IsDefined(removal)
                : result.Removal is null,
            "invalid_result", "The response does not provide valid deletion evidence.");
    }

    internal static IReadOnlyList<AscStoreLifecycleStatus> Statuses(string operation) => operation switch
    {
        Ensure => [AscStoreLifecycleStatus.Ready, AscStoreLifecycleStatus.Conflict,
            AscStoreLifecycleStatus.Unavailable, AscStoreLifecycleStatus.Uncertain],
        Inspect => [AscStoreLifecycleStatus.Ready, AscStoreLifecycleStatus.Missing, AscStoreLifecycleStatus.Conflict,
            AscStoreLifecycleStatus.Unavailable, AscStoreLifecycleStatus.Uncertain],
        Delete => [AscStoreLifecycleStatus.Deleted, AscStoreLifecycleStatus.Conflict,
            AscStoreLifecycleStatus.Unavailable, AscStoreLifecycleStatus.Uncertain],
        _ => []
    };

    private static bool ValidLocator(string? locator) =>
        locator is null || locator is { Length: > 0 and <= 4096 }
            && !string.IsNullOrWhiteSpace(locator) && !locator.Any(char.IsControl);
}

public sealed record AscStoreLifecycleTarget(Guid InstallationUid, string OwningScope, Guid StoreUid);

/// <summary>Trusted host data. Resolve it from the authenticated lifecycle exchange, never from MCP Tool arguments.</summary>
public sealed record AscStoreLifecycleBinding(AscStoreLifecycleTarget Target, string Operation,
    string ExpectedConfigurationDigest, JsonElement Configuration, string AuthorizationRevision,
    DateTimeOffset ExpiresAt, string? Locator = null)
{
    public override string ToString() => "[REDACTED]";
}

/// <summary>Correlation only. A request identifier never selects a Store or guarantees deduplication.</summary>
public sealed record AscStoreLifecycleRequest(string RequestId);

[JsonConverter(typeof(JsonStringEnumConverter<AscStoreLifecycleStatus>))]
public enum AscStoreLifecycleStatus
{
    [JsonStringEnumMemberName("ready")] Ready,
    [JsonStringEnumMemberName("missing")] Missing,
    [JsonStringEnumMemberName("deleted")] Deleted,
    [JsonStringEnumMemberName("conflict")] Conflict,
    [JsonStringEnumMemberName("unavailable")] Unavailable,
    [JsonStringEnumMemberName("uncertain")] Uncertain
}

[JsonConverter(typeof(JsonStringEnumConverter<AscStoreRemoval>))]
public enum AscStoreRemoval
{
    [JsonStringEnumMemberName("logical")] Logical,
    [JsonStringEnumMemberName("active-data")] ActiveData
}

/// <summary>Return only over the protected lifecycle route. A locator has no standalone authority.</summary>
public sealed record AscStoreLifecycleResult(AscStoreLifecycleStatus Status,
    string? Locator = null, AscStoreRemoval? Removal = null)
{
    public override string ToString() => "[REDACTED]";
}

/// <summary>Correlates a protected provider result with the exact admitted operation and Store.</summary>
public sealed record AscStoreLifecycleReceipt(string Operation, AscStoreLifecycleTarget Target,
    string ConfigurationDigest, AscStoreLifecycleResult Result)
{
    public override string ToString() => "[REDACTED]";
}

/// <summary>
/// Ensure verifies ownership and configuration and converges on one usable allocation across
/// concurrent calls, restarts and lost replies. A conflict never mutates the existing allocation.
/// Inspect observes without mutation. Delete confirms a removal only after fencing earlier effects.
/// </summary>
public delegate ValueTask<AscStoreLifecycleResult> AscStoreLifecycleHandler(
    AscStoreLifecycleBinding binding, CancellationToken cancellationToken);
