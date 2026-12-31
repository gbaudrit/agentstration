using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public sealed record FlowPublicationCandidate(Guid FlowUid, ResourceScopeRef Owner, FlowId FlowId, string Version)
{
    public static FlowPublicationCandidate Create(FlowResource flow, string version) => new(flow.Uid, flow.ScopeRef, flow.Id, version);
}

public sealed record FlowCataloguePublication(string? ActiveVersion, string? PreferredVersion);

public sealed partial class FlowService
{
    public async Task<IReadOnlyList<StoredFlowVersion>> ListCatalogueVersionsAsync(FlowResource flow, CancellationToken cancellationToken)
    {
        if (discoveryPolicy is not null && (await discoveryPolicy.FindUnlistedFlowsAsync([flow.Uid], cancellationToken)).Contains(flow.Uid))
            return [];

        var versions = await repository.ListVersionsExactAsync(flow.ScopeRef, flow.Id, cancellationToken);
        if (discoveryPolicy is null) return versions;
        var unlisted = new HashSet<FlowPublicationCandidate>();
        foreach (var batch in versions.Select(version => FlowPublicationCandidate.Create(flow, version.Value.Version)).Chunk(200))
            unlisted.UnionWith(await discoveryPolicy.FindUnlistedPublicationsAsync(batch, cancellationToken));
        return versions.Where(version => !unlisted.Contains(FlowPublicationCandidate.Create(flow, version.Value.Version))).ToArray();
    }

    public async Task<IReadOnlyDictionary<(ResourceScopeRef ScopeRef, FlowId FlowId), FlowCataloguePublication>> ListCataloguePublicationsAsync(
        IReadOnlyCollection<FlowResource> visibleFlows, CancellationToken cancellationToken)
    {
        var latest = await ListPublishedVersionsAsync(visibleFlows.Where(flow => flow.ActiveVersion is null).ToArray(), cancellationToken);
        var candidates = visibleFlows.Select(flow => (Flow: flow, Version: flow.ActiveVersion ?? latest.GetValueOrDefault((flow.ScopeRef, flow.Id)))).ToArray();
        var proposed = candidates.Where(candidate => candidate.Version is not null)
            .Select(candidate => FlowPublicationCandidate.Create(candidate.Flow, candidate.Version!)).ToArray();
        var unlisted = discoveryPolicy is null || proposed.Length == 0 ? null
            : await discoveryPolicy.FindUnlistedPublicationsAsync(proposed, cancellationToken);

        var publications = new Dictionary<(ResourceScopeRef, FlowId), FlowCataloguePublication>();
        foreach (var (flow, version) in candidates)
        {
            if (version is null || unlisted?.Contains(FlowPublicationCandidate.Create(flow, version)) != true)
            {
                publications.Add((flow.ScopeRef, flow.Id), new(flow.ActiveVersion, version));
                continue;
            }

            var fallback = (await ListCatalogueVersionsAsync(flow, cancellationToken))
                .OrderByDescending(item => item.UpdatedAt).ThenByDescending(item => item.Value.Version, StringComparer.Ordinal).FirstOrDefault();
            publications.Add((flow.ScopeRef, flow.Id), new(null, fallback?.Value.Version));
        }
        return publications;
    }
}
