using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSources;

/// <summary>Trusted dispatch identity. Never deserialized from Query arguments.</summary>
public sealed record SnapshotCaller(string Exposure, string? RunId = null, string? Invocation = null,
    ResourceScopeRef? ExecutionScope = null, string? AdmittedRelease = null, bool Transient = false, string? ToolVersion = null, string? ToolName = null);

public sealed record SnapshotAdmission(string Release, string ReleaseDigest, string QueryVersion, string DefinitionDigest,
    string ContractDigest, IReadOnlyList<DataSourceQueryField> Fields, IReadOnlyList<string> Members,
    bool Current, bool Exact, bool Discovery, string Authority);

public sealed record SnapshotTarget(StoreMaterializationReference Publication, StorageResolutionContext Consumer,
    DataSourceSnapshotEvidence Evidence)
{
    // Only native, unprotected direct members can issue field references. Keep the public cursor digest unchanged.
    [System.Text.Json.Serialization.JsonIgnore] public Guid? ReferenceSnapshotUid { get; init; }
}

/// <summary>Connects a published Query to verified Knowledge evidence. Only Core constructs targets.</summary>
public interface IDataSourceSnapshotGateway
{
    Task<SnapshotAdmission> AuthorizeAsync(DataSourceQueryVersionResource anchor, string? release, DataSourceSnapshotTool? tool,
        SnapshotCaller? caller, ResourceScopeRef consumer, CancellationToken ct);

    Task<SnapshotTarget> ResolveAsync(DataSourceQueryVersionResource version, SnapshotAdmission admission, SnapshotCaller? caller,
        string? snapshot, string? contribution, string? artifact, ResourceScopeRef consumer, CancellationToken ct);

    Task<JsonElement> ListAsync(DataSourceQueryVersionResource version, SnapshotAdmission admission, DataSourceSnapshotSearch search,
        ResourceScopeRef consumer, CancellationToken ct);
}
