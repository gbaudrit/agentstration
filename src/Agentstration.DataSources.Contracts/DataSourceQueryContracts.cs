using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.DataSources.Contracts;

public sealed record DataSourceQueryProperties
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DataSourceSnapshotPolicy? Snapshot { get; init; }
    public required string DisplayName { get; init; }
    public bool Enabled { get; init; } = true;
    public required DataSourceDocumentSelection Selection { get; init; }
    public required JsonElement Query { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<DataSourceQueryField>? Fields { get; init; }
}

public sealed record DataSourceQueryField(string Name, bool Return = true, bool Filter = false, bool Sort = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Presentation { get; init; }
}

public sealed record DataSourceQueryableField(string Name, JsonElement Schema, IReadOnlyList<string> FilterOperators, bool CanSort);

public sealed record DataSourceQueryShape(JsonElement Query, JsonElement RowSchema, JsonElement? GroupSchema,
    JsonElement RequestSchema, JsonElement ResultSchema, IReadOnlyList<DataSourceQueryableField> AvailableFields)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public JsonElement MaterializedSchema { get; init; }
}

public sealed record DataSourceQueryFilter(string Field, string Operator, JsonElement Value);
public sealed record DataSourceQueryOrder(string Field, string Direction = "asc");

public sealed record DataSourceQueryResource : Resource
{
    public static string DefaultName(Guid sourceUid) => $"get-{sourceUid:N}";

    public required DataSourceQueryProperties Definition { get; init; }
}

public sealed record DataSourceQueryVersionResource : Resource, IImmutableResource
{
    public required Guid QueryUid { get; init; }
    public required string QueryName { get; init; }
    public required long QueryGeneration { get; init; }
    public required string Version { get; init; }
    public required DataSourceQueryProperties Definition { get; init; }
    public required string ContractDigest { get; init; }
    public required string DefinitionDigest { get; init; }
    public required DateTimeOffset PublishedAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DataSourceQueryShape? Shape { get; init; }
}

public sealed record DataSourceQueryReference
{
    public required ResourceReference Query { get; init; }
    public required Guid QueryUid { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DataSourceQueryExecutionRequest
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SnapshotId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Contribution { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ArtifactId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? KnowledgeVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? PageSize { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AcquisitionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Cursor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<DataSourceQueryFilter>? Filters { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<DataSourceQueryOrder>? Orderby { get; init; }
}

public sealed record DataSourceQueryExecutionResult(DataSourceQueryReference Query, Guid QueryVersionUid,
    string DefinitionDigest, string ContractDigest, DataSourceDocumentQueryResult Result, string? NextCursor)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DataSourceSnapshotEvidence? Snapshot { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? EffectiveQuery { get; init; }
}
public sealed record DataSourceQueryPreviewRequest(DataSourceQueryProperties Definition, DataSourceQueryExecutionRequest? Execution = null);
public sealed record DataSourceQueryPreview(DataSourceQueryShape Shape, DataSourceDocumentQueryResult? Result, JsonElement EffectiveQuery);
public sealed record DataSourceQueryExposureRequest(bool Enabled, bool UpdateToLatest = false);
public sealed record EnsureDataSourceDefaultQueryRequest(ResourceReference Source, Guid SourceUid);
public sealed record DataSourceQueryExposure(bool Enabled, ResourceReference? Tool, string? Version, string? ContractDigest = null)
{
    public string? ToolDisplayName { get; init; }
}
public sealed record DataSourceQueryAcquisitionPin(string Id, Guid Uid);
public sealed record PublishDataSourceQueryRequest(string Version, bool UpdateExposedTool = false);
public sealed record PublishDataSourceQueryToolRequest(string Name, string DisplayName, string Version,
    string? QueryVersion = null, DataSourceQueryAcquisitionPin? Acquisition = null, bool RequiresApproval = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DataSourceSnapshotTool? Snapshot { get; init; }
}
public sealed record DataSourceQueryToolPublication(ResourceReference Tool, Guid QueryUid, string QueryName,
    string ToolVersion, string? SelectedQueryVersion, DataSourceQueryAcquisitionPin? Acquisition, bool Legacy = false, bool Generic = false,
    string? DisplayName = null, ResourceReference? Definition = null, bool Managed = false, bool Exposed = true)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DataSourceSnapshotTool? Snapshot { get; init; }
}
