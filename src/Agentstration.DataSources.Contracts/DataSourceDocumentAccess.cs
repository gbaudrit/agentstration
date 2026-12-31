using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.DataSources.Contracts;

public static class DataSourceDocumentSelectionModes
{
    public const string Latest = "latest";
    public const string Exact = "exact";
}

public sealed record DataSourceDocumentContractPin(StorageQueryProfilePin Profile,
    SchemaVersionReference? SchemaReference = null, Guid? SchemaUid = null,
    string? DefinitionHash = null, string? ParentDefinitionHash = null);

/// <summary>A source and acquisition stream, never a caller-selected physical Storage target.</summary>
public sealed record DataSourceDocumentSelection
{
    public required ResourceReference Source { get; init; }
    public required Guid SourceUid { get; init; }
    public required ResourceScopeRef AcquisitionScope { get; init; }
    public required DataSourceDocumentContractPin Contract { get; init; }
    public string Mode { get; init; } = DataSourceDocumentSelectionModes.Latest;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcquisitionId { get; init; }
    public Guid? AcquisitionUid { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReadModelRevisionUid { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StoreMaterializationReference? StorePublication { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Direct { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool PreferCompatibleModel { get; init; }
}

public sealed record DataSourceDocumentDescription(DataSourceDocumentSelection Selection,
    string AcquisitionId, Guid AcquisitionUid, string PublicationId, StorageDocumentDescription Documents);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DataSourceDocumentQueryRequest
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StorageQueryProfilePin? Profile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Query { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PageSize { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcquisitionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Cursor { get; init; }
}

public sealed record DataSourceDocumentQueryResult(string AcquisitionId, Guid AcquisitionUid,
    string PublicationId, DataSourceDocumentContractPin Contract, StorageDocumentPage Page,
    string? NextCursor = null, DateTimeOffset? CursorExpiresAt = null)
{
    // A native read receipt for this page only. Never publish it in a Tool result or API payload.
    [JsonIgnore] public string? DirectPageEvidence { get; init; }
    [JsonIgnore] public string? MaterializedPageEvidence { get; init; }
    [JsonIgnore] public string? StandalonePageEvidence { get; init; }
    [JsonIgnore] public string? SnapshotPageEvidence { get; init; }
    public override string ToString() => "[data source document result]";
    public string? ArtifactId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? StoreUid { get; init; }
    public IReadOnlyList<DataSourceDocumentRecord> Records { get; init; } = [];
}
public sealed record DataSourceDocumentRecord(string DocumentId, int MemberOrdinal);

public sealed record PublishDataSourceDocumentToolRequest(string Version, StorageQueryProfilePin Profile,
    string Mode = DataSourceDocumentSelectionModes.Latest, bool RequiresApproval = false);

public interface IDataSourceDocumentCursorProtector
{
    string Protect(string value);
    string Unprotect(string value);
}
