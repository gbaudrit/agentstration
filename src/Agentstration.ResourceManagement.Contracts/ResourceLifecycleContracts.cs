using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement.Contracts;

public static class ResourceLifecycleKinds
{
    public const string FlowVersion = "FlowVersion";
    public const string StorageTypeVersion = "StorageTypeVersion";
    public const string ConnectedServiceTypeVersion = "ConnectedServiceTypeVersion";
    public const string ConnectedServiceOperationTypeVersion = "ConnectedServiceOperationTypeVersion";
    public const string PackArchiveVersion = "PackArchiveVersion";
    public const string AepOptionSetVersion = "AepOptionSetVersion";
    public const string StoreModelRevision = "StoreModelRevision";
    public const string DataMaterializationVersion = "DataMaterializationVersion";

    public static IReadOnlyList<string> SharedUidKinds { get; } =
        Array.AsReadOnly(new[] { FlowVersion, StorageTypeVersion, ConnectedServiceTypeVersion, ConnectedServiceOperationTypeVersion,
            PackArchiveVersion, StoreModelRevision, DataMaterializationVersion });

    public static string? EmbeddedVersionKind(string kind) => kind switch
    {
        "StorageType" => StorageTypeVersion,
        "ConnectedServiceType" => ConnectedServiceTypeVersion,
        "ConnectedServiceOperationType" => ConnectedServiceOperationTypeVersion,
        "Store" => StoreModelRevision,
        "DataMaterialization" => DataMaterializationVersion,
        _ => null
    };
}

public sealed record ResourceLifecycleTarget(Guid Uid, ScopedResourceAddress Address, string? Version = null);

public sealed record ResourceLifecycleState(ResourceLifecycleTarget Target, bool IsListed = true, bool IsDeprecated = false,
    ResourceLifecycleTarget? Replacement = null);

public sealed record ResourceLifecycleSnapshot(ResourceLifecycleState State, string? ETag)
{
    public bool CanManage { get; init; }
    public bool PublisherDeprecated { get; init; }
}

public sealed record ResourceLifecyclePage(IReadOnlyList<ResourceLifecycleSnapshot> Items, int? NextOffset);

[JsonConverter(typeof(JsonStringEnumConverter<ResourceLifecycleOperation>))]
public enum ResourceLifecycleOperation
{
    List = 1,
    Unlist,
    Deprecate,
    Undeprecate,
    SetReplacement,
    ClearReplacement
}

public sealed record ResourceLifecycleChange(ResourceLifecycleTarget Target, ResourceLifecycleOperation Operation,
    ResourceLifecycleTarget? Replacement = null);

public interface IAepOptionSetLifecycle
{
    /// <summary>Reads the overlay after the native consumer has authorized the exact registration.</summary>
    Task<ResourceLifecycleSnapshot?> FindAsync(Guid registrationUid, string contributionKind, string contributionId,
        string optionScope, string optionSet, string version, string schemaDigest, CancellationToken cancellationToken);
}
