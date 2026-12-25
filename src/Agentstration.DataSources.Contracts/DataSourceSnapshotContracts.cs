using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentstration.DataSources.Contracts;

/// <summary>The Query publisher selects a logical Projection and the direct contributions it may serve.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DataSourceSnapshotPolicy(string Knowledge, string Unit, int Major,
    IReadOnlyList<string> Members, bool Current, bool Exact)
{
    public static string VersionName(string name, string version) =>
        "query-" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { name, version }, JsonSerializerOptions.Web)));

    public Guid KnowledgeUid { get; init; }
    public required string Projection { get; init; }
    public Guid ProjectionUid { get; init; }
    public bool Discovery { get; init; }
}

/// <summary>Reviewed relay literal. The public Tool never accepts this object from its caller.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DataSourceSnapshotTool(string Name, string Version, string Release,
    IReadOnlyList<string> Members, bool Current, bool Exact)
{
    public IReadOnlyList<DataSourceQueryField>? FieldRights { get; init; }
    public bool FollowMajor { get; init; } = true;
    public bool Discovery { get; init; }
    public string? FixedSnapshotId { get; init; }
    public string? FixedArtifactId { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DataSourceSnapshotSearch(DateTimeOffset? PublishedFrom = null,
    DateTimeOffset? PublishedBefore = null, int? PageSize = null, string? Cursor = null);

public sealed record DataSourceSnapshotEvidence(string Knowledge, string Release, string ReleaseDigest, string Projection,
    string SnapshotId, string ProducingVersion, string Contribution, string ArtifactId, string PublicationDigest,
    Guid ReadModelRevisionUid, string? Tool, string? ToolVersion);
