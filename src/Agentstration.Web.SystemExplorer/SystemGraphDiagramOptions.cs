namespace Agentstration.Web.SystemExplorer;

public sealed record SystemGraphDiagramOptions(string Mode, string? Root = null,
    IReadOnlyList<SystemGraphObservedPlacement>? Placements = null)
{
    public IReadOnlyDictionary<string, SystemGraphOverviewCard>? OverviewCards { get; init; }
}
public sealed record SystemGraphOverviewCard(string ScopeMarker, string ScopeLabel, string? DetailsHref, bool HasQuickActions = false)
{
    public string? Subtitle { get; init; }
    public string? SubtitleTooltip { get; init; }
}
public sealed record SystemGraphOverviewAction(string Id, string Icon, string Label, string Href);
public sealed record SystemGraphObservedPlacement(Guid WorkerId, Guid SessionId, string RunId, Guid AssignmentId,
    Guid AttemptId, DateTimeOffset LastHeartbeatAt, DateTimeOffset LeaseExpiresAt, string Presence);
