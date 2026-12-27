using System.Text.Json.Serialization;

namespace Agentstration.Knowledge.Contracts;

/// <summary>Publication dates form a half-open interval. A continuation inherits the initial filters.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record KnowledgeSnapshotListRequest(DateTimeOffset? PublishedFrom = null,
    DateTimeOffset? PublishedBefore = null, int? PageSize = null, string? Cursor = null);

public sealed record KnowledgeSnapshotListMember(KnowledgeContributionSelection Contribution, string ArtifactId);

public sealed record KnowledgeSnapshotListItem(string SnapshotId, DateTimeOffset PublishedAt, string ProducingVersion,
    IReadOnlyList<KnowledgeSnapshotListMember> Members);

public sealed record KnowledgeSnapshotListPage(IReadOnlyList<KnowledgeSnapshotListItem> Items, string? NextCursor)
{
    public DateTimeOffset? CursorExpiresAt { get; init; }
}
