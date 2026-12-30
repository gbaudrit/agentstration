using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentstration.Aep.Abstractions;

[JsonConverter(typeof(JsonStringEnumConverter<AepStorageOperationUse>))]
public enum AepStorageOperationUse
{
    [JsonStringEnumMemberName("direct-storage")] DirectStorage,
    [JsonStringEnumMemberName("store-use")] StoreUse,
    [JsonStringEnumMemberName("store-lifecycle")] StoreLifecycle
}

public sealed record AepConfiguredStoragePin(string OwningScope, Guid StorageUid, long Generation, string BindingDigest);
public sealed record AepStoreTypePin(string Id, string Version, string Digest);

public sealed record AepStoreOperationTarget(Guid InstallationUid, string OwningScope, Guid StoreUid,
    string ConfigurationDigest, JsonElement Options, string? Locator = null)
{
    public override string ToString() => "[REDACTED]";
}

/// <summary>Requested in the protected Storage exchange. It is never a public Tool input.</summary>
public sealed record AepStorageOperationSelection(AepStorageOperationUse Use, AepConfiguredStoragePin Storage,
    string Operation, string Server, string Tool, AepStoreTypePin? StoreType = null,
    AepStoreOperationTarget? Target = null, string? Profile = null, string? ProfileVersion = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? OperationUid { get; init; }

    public override string ToString() => "[REDACTED]";
}
