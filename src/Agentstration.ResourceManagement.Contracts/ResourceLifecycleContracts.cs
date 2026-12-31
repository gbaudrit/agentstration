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

    public static IReadOnlyList<string> SharedUidKinds { get; } =
        Array.AsReadOnly(new[] { FlowVersion, StorageTypeVersion, ConnectedServiceTypeVersion, ConnectedServiceOperationTypeVersion, PackArchiveVersion });

    public static string? EmbeddedVersionKind(string kind) => kind switch
    {
        "StorageType" => StorageTypeVersion,
        "ConnectedServiceType" => ConnectedServiceTypeVersion,
        "ConnectedServiceOperationType" => ConnectedServiceOperationTypeVersion,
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
