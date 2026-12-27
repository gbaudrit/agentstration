using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Reconciliation.Contracts;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Reconciliation;

public sealed class ReconciliationPreviewException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>Read-only, selected reconciliation review. Never owns publication or Agent-adoption policy.</summary>
public sealed class ReconciliationPreviewService(ISystemGraphImpactService impact, ISystemGraphQueryService inventory,
    ISystemGraphAuthorization authorization, IReconciliationExecutionFamilies? executionFamilies = null) : IReconciliationPreviewService
{
    public async Task<ReconciliationPreview> PreviewAsync(ReconciliationPreviewRequest request, CancellationToken ct) =>
        (await ReviewAsync(request, ct)).Preview;

    internal async Task<(ReconciliationPreview Preview, ReviewedReconciliationCohort? Cohort, ReviewedToolSetReconciliation? ToolSet,
        ReviewedToolRelayPublication? ToolRelay, ReviewedAgentToolSetAdoption? AgentToolSet)> ReviewAsync(
        ReconciliationPreviewRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidId(request.From) || !ValidId(request.To) || request.Consumers is null || request.Consumers.Count is < 1 or > 32
            || request.Consumers.Any(id => !ValidId(id)) || request.TargetVersions?.Count > 32
            || request.TargetVersions?.Any(pair => !request.Consumers.Contains(pair.Key, StringComparer.Ordinal)
                || string.IsNullOrWhiteSpace(pair.Value) || pair.Value.Length > 128 || pair.Value.Any(char.IsControl)) == true)
            throw new ReconciliationPreviewException("reconciliation_request_invalid");
        var consumers = request.Consumers.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var versions = request.TargetVersions?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var context = await authorization.GetContextAsync(ct);
        var change = new SystemGraphChangeQuery(request.From, request.To, request.Namespace, 32, 1000);
        // Only a shared source can supply pages from this exact comparison. Keep separate
        // adapters authoritative when inventory and impact have different implementations.
        var observation = ReferenceEquals(impact, inventory) && impact is ISystemGraphChangeReader reader
            ? await reader.CompareWithNeighborhoodsAsync(change, SelectRoots, ct)
            : null;
        var comparison = observation?.Comparison ?? await impact.CompareAsync(change, ct);
        var blockers = new SortedSet<string>(StringComparer.Ordinal) { "partial-coverage", "execution-not-available" };
        var nodes = comparison.Previous.Nodes.Concat(comparison.Current.Nodes).GroupBy(node => node.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var selected = consumers.Where(nodes.ContainsKey).ToHashSet(StringComparer.Ordinal);
        if (comparison.Assessment == "unavailable") blockers.Add("source-unavailable");
        if (selected.Count != consumers.Length) blockers.Add("selection-unavailable");
        if (comparison.Previous.Truncated || comparison.Current.Truncated) blockers.Add("analysis-truncated");
        if (comparison.Previous.HasCycles || comparison.Current.HasCycles) blockers.Add("dependency-cycle");
        var before = comparison.Previous.Paths.Where(path => selected.Contains(path.Nodes[^1])).ToArray();
        var after = comparison.Current.Paths.Where(path => selected.Contains(path.Nodes[^1])).ToArray();
        var paths = before.Concat(after).ToArray();
        var retainedIds = paths.SelectMany(path => path.Nodes).ToHashSet(StringComparer.Ordinal);
        foreach (var root in new[] { request.From, request.To }) if (nodes.ContainsKey(root)) retainedIds.Add(root);
        var edges = paths.SelectMany(path => path.Relations).Distinct().ToList();
        var authoringSources = new Dictionary<string, SystemGraphNode>(StringComparer.Ordinal);
        // Current authoring identities are distinct from selected immutable publications. Read only
        // bounded authorized pages; require one observation while constructing this review.
        foreach (var consumer in selected.Order(StringComparer.Ordinal))
        {
            var node = nodes[consumer];
            var sourceId = SystemGraphIds.Definition(node.Identity.ResourceUid);
            ct.ThrowIfCancellationRequested();
            var root = AuthoringRoot(node);
            var page = observation is null
                ? await inventory.QueryAsync(new(request.Namespace, root, 200), ct)
                : observation.Neighborhoods[root];
            if (node.Identity.Kind == "AgentRevision")
            {
                // Use the authorized native publication relationship, never a revision-name join.
                var parentIds = page.Relations.Where(edge => edge.Kind == "publication" && edge.Target == consumer).Select(edge => edge.Source).ToHashSet(StringComparer.Ordinal);
                var parents = page.Nodes.Where(candidate => candidate.Identity.Kind == "Agent" && parentIds.Contains(candidate.Id)).ToArray();
                sourceId = parents.Length == 1 ? parents[0].Id : "";
            }
            if (page.HasMore) blockers.Add("authoring-evidence-truncated");
            var source = page.Nodes.FirstOrDefault(candidate => candidate.Id == sourceId);
            if (source is null) blockers.Add("authoring-evidence-unavailable");
            else { nodes[source.Id] = source; retainedIds.Add(source.Id); authoringSources[consumer] = source; }
            edges.AddRange(page.Relations.Where(edge => retainedIds.Contains(edge.Source) && retainedIds.Contains(edge.Target)));
        }
        // Neighbor pages have their own slice digests. Recompare the full authorized
        // observation after all authoring reads instead of equating unlike slice hashes.
        var finalObservation = await impact.CompareAsync(change, ct);
        var finalContext = await authorization.GetContextAsync(ct);
        if (finalObservation.Current.Snapshot != comparison.Current.Snapshot || finalContext.AuthorizationKey != context.AuthorizationKey)
            throw new ReconciliationPreviewException("reconciliation_observation_changed");
        var steps = new List<ReconciliationPreviewStep>();
        foreach (var consumer in DependencyOrder(selected, paths, blockers))
        {
            ct.ThrowIfCancellationRequested();
            var node = nodes[consumer];
            var consumerPaths = after.Where(path => path.Nodes[^1] == consumer).ToArray();
            var compatible = consumerPaths.Length > 0 && consumerPaths.All(path => path.Assessment == "compatible-dynamic-no-republication");
            var mismatch = consumerPaths.Any(path => path.Assessment == "contract-mismatch");
            var (action, status, reason) = compatible ? ("no-op", "no-op", "compatible-dynamic-no-republication")
                : mismatch ? ("publish", "blocked", "contract-mismatch")
                : comparison.Assessment == "same-observation" ? ("no-op", "no-op", "same-observation")
                : node.Identity.Kind is "Agent" or "AgentRevision" ? ("adopt", "blocked", "agent-adoption-policy-unavailable")
                : node.Identity.Kind is "ToolDefinition" or "ToolSet" or "Flow" ? ("publish", "blocked", "conditional-family-command-unavailable")
                : ("review", "unknown", "family-action-unsupported");
            if (status is "blocked" or "unknown") blockers.Add(reason);
            versions.TryGetValue(consumer, out var targetVersion);
            steps.Add(new(consumer, node.Identity, action, status, reason, targetVersion,
                before.SelectMany(path => path.Relations).Where(edge => edge.Source == consumer).Distinct().OrderBy(edge => edge.SourceField, StringComparer.Ordinal).ThenBy(edge => edge.Target, StringComparer.Ordinal).ToArray(),
                after.SelectMany(path => path.Relations).Where(edge => edge.Source == consumer).Distinct().OrderBy(edge => edge.SourceField, StringComparer.Ordinal).ThenBy(edge => edge.Target, StringComparer.Ordinal).ToArray())
            { AuthoringSource = authoringSources.GetValueOrDefault(consumer) });
        }
        var readSet = retainedIds.Where(nodes.ContainsKey).Select(id => nodes[id]).OrderBy(node => node.Id, StringComparer.Ordinal).ToArray();
        var relations = edges.Where(edge => retainedIds.Contains(edge.Source) && retainedIds.Contains(edge.Target)).Distinct()
            .OrderBy(edge => edge.Source, StringComparer.Ordinal).ThenBy(edge => edge.Target, StringComparer.Ordinal).ThenBy(edge => edge.Kind, StringComparer.Ordinal)
            .ThenBy(edge => edge.SourceField, StringComparer.Ordinal).ThenBy(edge => JsonSerializer.Serialize(edge), StringComparer.Ordinal).ToArray();
        ReviewedReconciliationCohort? cohort = null;
        ReviewedToolSetReconciliation? toolSet = null;
        ReviewedToolRelayPublication? toolRelay = null;
        ReviewedAgentToolSetAdoption? agentToolSet = null;
        if (executionFamilies is not null && consumers.Length == request.Consumers.Count
            && FirstCohort(request, comparison.Assessment, nodes, steps, relations, blockers) is { } selection)
        {
            cohort = await executionFamilies.ReviewAsync(selection, ct);
            if (cohort is not null)
            {
                blockers.Remove("execution-not-available");
                blockers.Remove("agent-adoption-policy-unavailable");
                blockers.Remove("conditional-family-command-unavailable");
                steps[0] = steps[0] with { Status = "ready", Reason = "profile-adoption-reviewed" };
                steps[1] = steps[1] with { Status = "ready", Reason = "flow-publication-reviewed" };
            }
        }
        if (executionFamilies is not null && consumers.Length == request.Consumers.Count
            && ToolSetSelection(request, nodes, steps, blockers) is { } toolSetSelection)
        {
            toolSet = await executionFamilies.ReviewToolSetAsync(toolSetSelection, ct);
            if (toolSet is not null)
            {
                blockers.Remove("execution-not-available");
                blockers.Remove("conditional-family-command-unavailable");
                steps[0] = steps[0] with
                {
                    Status = "ready",
                    Reason = "tool-set-publication-reviewed",
                    AfterBindings = [new(steps[0].Consumer, toolSetSelection.ToRelay.Id, "exact-dependency", toolSetSelection.SourceField)]
                };
            }
        }
        if (executionFamilies is not null && consumers.Length == request.Consumers.Count
            && ToolRelaySelection(request, comparison.Assessment, nodes, steps, blockers) is { } relaySelection)
        {
            toolRelay = await executionFamilies.ReviewToolRelayAsync(relaySelection, ct);
            if (toolRelay is not null)
            {
                blockers.Remove("execution-not-available");
                blockers.Remove("conditional-family-command-unavailable");
                steps[0] = steps[0] with
                {
                    Status = "ready",
                    Reason = "tool-relay-publication-reviewed",
                    AfterBindings = [new(steps[0].Consumer, relaySelection.CurrentUpstream.Id, "exact-dependency", "source.tool")]
                };
            }
        }
        if (executionFamilies is not null && consumers.Length == request.Consumers.Count
            && AgentToolSetSelection(request, nodes, steps, blockers) is { } agentToolSetSelection)
        {
            agentToolSet = await executionFamilies.ReviewAgentToolSetAsync(agentToolSetSelection, ct);
            if (agentToolSet is not null)
            {
                blockers.Remove("execution-not-available");
                blockers.Remove("agent-adoption-policy-unavailable");
                steps[0] = steps[0] with
                {
                    Status = "ready",
                    Reason = "agent-tool-set-adoption-reviewed",
                    ProposedVersion = agentToolSetSelection.PreparedAgent.Evidence!.Generation!.Value.ToString(CultureInfo.InvariantCulture),
                    AfterBindings = [new(steps[0].Consumer, agentToolSetSelection.TargetToolSet.Id, "exact-dependency", "definition.toolSets")]
                };
                if (agentToolSetSelection.Flow is not null)
                {
                    blockers.Remove("conditional-family-command-unavailable");
                    steps[1] = steps[1] with { Status = "ready", Reason = "flow-publication-reviewed" };
                }
            }
        }
        // Bind only relevant authorized evidence and explicit choices, never the global graph digest
        // or sample time. Unrelated changes therefore need not invalidate an unchanged review.
        var reviewEvidence = new
        {
            context.AuthorizationKey,
            request.From,
            request.To,
            request.Namespace,
            Consumers = consumers,
            TargetVersions = versions,
            ReadSet = readSet,
            Relations = relations,
            Steps = steps,
            Blockers = blockers.ToArray(),
            AgentEvidence = cohort?.AgentEvidence,
            FlowEvidence = cohort?.FlowEvidence,
            ToolSetEvidence = toolSet?.Evidence
        };
        var reviewBytes = agentToolSet switch
        {
            { FlowEvidence: { } flowEvidence } => JsonSerializer.SerializeToUtf8Bytes(new
            { Review = reviewEvidence, AgentToolSetEvidence = agentToolSet.Evidence, FlowEvidence = flowEvidence }),
            { } adoption => JsonSerializer.SerializeToUtf8Bytes(new { Review = reviewEvidence, AgentToolSetEvidence = adoption.Evidence }),
            _ when toolRelay is not null => JsonSerializer.SerializeToUtf8Bytes(new { Review = reviewEvidence, RelayEvidence = toolRelay.Evidence }),
            _ => JsonSerializer.SerializeToUtf8Bytes(reviewEvidence)
        };
        var digest = Convert.ToHexString(SHA256.HashData(reviewBytes));
        return (new(digest, finalObservation.Current.ObservedAt, comparison.Assessment, readSet, relations, steps,
            blockers.ToArray(), cohort is not null || toolSet is not null || toolRelay is not null || agentToolSet is not null, false),
            cohort, toolSet, toolRelay, agentToolSet);

        IReadOnlyList<string> SelectRoots(SystemGraphChangeResult result) =>
            result.Previous.Nodes.Concat(result.Current.Nodes)
                .Where(node => consumers.Contains(node.Id, StringComparer.Ordinal))
                .DistinctBy(node => node.Id, StringComparer.Ordinal)
                .Select(AuthoringRoot).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static ReconciliationFirstCohort? FirstCohort(ReconciliationPreviewRequest request, string assessment,
        IReadOnlyDictionary<string, SystemGraphNode> nodes, IReadOnlyList<ReconciliationPreviewStep> steps,
        IReadOnlyList<SystemGraphRelation> relations, SortedSet<string> blockers)
    {
        if (assessment != "generation-drift" || steps.Count != 2 || request.TargetVersions?.Count != 1
            || blockers.Any(reason => reason is not ("partial-coverage" or "execution-not-available"
                or "agent-adoption-policy-unavailable" or "conditional-family-command-unavailable"))
            || steps[0] is not { Identity.Kind: "AgentRevision", Action: "adopt", AuthoringSource.Identity.Kind: "Agent" }
            || steps[1] is not { Identity.Kind: "Flow", Action: "publish", AuthoringSource.Identity.Kind: "Flow", ProposedVersion: { } target }
            || !nodes.TryGetValue(request.From, out var previous) || previous.Identity.Kind != "ModelProfile"
            || !nodes.TryGetValue(request.To, out var current) || current.Identity != previous.Identity
            || previous.Evidence?.Generation is not { } before || current.Evidence?.Generation is not { } after || after <= before)
            return null;

        var agent = nodes[steps[0].Consumer];
        var flow = nodes[steps[1].Consumer];
        if (flow.State != "publication" || flow.Identity.OwnerScope != agent.Identity.OwnerScope
            || !relations.Any(relation => relation.Source == agent.Id && relation.Target == previous.Id
                && relation.Kind == "exact-dependency" && relation.SourceField == "definition.modelProfile")
            || !relations.Any(relation => relation.Source == flow.Id && relation.Target == agent.Id && relation.Kind == "exact-dependency"))
            return null;

        return new(previous, current, steps[0].AuthoringSource!, agent, steps[1].AuthoringSource!, flow, target);
    }

    private static ReconciliationToolSetSelection? ToolSetSelection(ReconciliationPreviewRequest request,
        IReadOnlyDictionary<string, SystemGraphNode> nodes, IReadOnlyList<ReconciliationPreviewStep> steps, SortedSet<string> blockers)
    {
        if (steps.Count != 1 || request.TargetVersions?.Count != 1
            || blockers.Any(reason => reason is not ("partial-coverage" or "execution-not-available" or "conditional-family-command-unavailable"))
            || steps[0] is not { Identity.Kind: "ToolSet", Action: "publish", AuthoringSource: { Identity.Kind: "ToolSet" } draft, ProposedVersion: { } target }
            || !nodes.TryGetValue(request.From, out var from) || from is not { State: "definition", Identity.Kind: "Tool" }
            || !nodes.TryGetValue(request.To, out var to) || to is not { State: "definition", Identity.Kind: "Tool" }
            || from.Identity.ResourceUid == to.Identity.ResourceUid || nodes[steps[0].Consumer] is not { State: "publication" } source)
            return null;

        var oldBindings = steps[0].BeforeBindings.Where(edge => edge.Kind == "exact-dependency"
            && edge.SourceField?.EndsWith("].tool", StringComparison.Ordinal) == true
            && nodes.TryGetValue(edge.Target, out var pin) && pin.Identity == from.Identity
            && pin.Evidence?.Generation == from.Evidence?.Generation).ToArray();
        return oldBindings is [{ SourceField: { } field }] ? new(from, to, draft, source, target, field) : null;
    }

    private static string AuthoringRoot(SystemGraphNode node) =>
        node.Identity.Kind == "AgentRevision" ? node.Id : SystemGraphIds.Definition(node.Identity.ResourceUid);

    private static ReconciliationAgentToolSetSelection? AgentToolSetSelection(ReconciliationPreviewRequest request,
        IReadOnlyDictionary<string, SystemGraphNode> nodes, IReadOnlyList<ReconciliationPreviewStep> steps, SortedSet<string> blockers)
    {
        if (steps.Count is not (1 or 2) || request.From == request.To
            || blockers.Any(reason => reason is not ("partial-coverage" or "execution-not-available"
                or "agent-adoption-policy-unavailable" or "conditional-family-command-unavailable"))
            || steps[0] is not { Identity.Kind: "AgentRevision", Action: "adopt", AuthoringSource: { Identity.Kind: "Agent", Evidence.Generation: > 0 } agent }
            || !nodes.TryGetValue(request.From, out var from) || from is not { State: "publication", Identity.Kind: "ToolSet" }
            || !nodes.TryGetValue(request.To, out var to) || to.State != "publication" || from.Identity != to.Identity
            || nodes[steps[0].Consumer] is not { State: "publication" } revision
            || !steps[0].BeforeBindings.Any(edge => edge.Target == from.Id && edge.Kind == "exact-dependency" && edge.SourceField == "definition.toolSets"))
            return null;

        if (steps.Count == 1)
            return request.TargetVersions is not { Count: > 0 } ? new(from, to, agent, revision) : null;

        if (request.TargetVersions?.Count != 1
            || steps[1] is not
            {
                Identity.Kind: "Flow", Action: "publish", AuthoringSource: { Identity.Kind: "Flow" } flow,
                ProposedVersion: { } target
            }
            || nodes[steps[1].Consumer] is not { State: "publication" } publication || publication.Identity != flow.Identity
            || flow.Identity.OwnerScope != revision.Identity.OwnerScope
            || !steps[1].BeforeBindings.Any(edge => edge.Target == revision.Id && edge.Kind == "exact-dependency"
                && edge.SourceField == "definition.targets[0]"))
            return null;

        return new(from, to, agent, revision, new(flow, publication, target));
    }

    private static ReconciliationToolRelaySelection? ToolRelaySelection(ReconciliationPreviewRequest request, string assessment,
        IReadOnlyDictionary<string, SystemGraphNode> nodes, IReadOnlyList<ReconciliationPreviewStep> steps, SortedSet<string> blockers)
    {
        if (assessment != "generation-drift" || steps.Count != 1 || request.TargetVersions?.Count != 1
            || blockers.Any(reason => reason is not ("partial-coverage" or "execution-not-available" or "conditional-family-command-unavailable"))
            || steps[0] is not { Identity.Kind: "ToolDefinition", Action: "publish", AuthoringSource: { Identity.Kind: "ToolDefinition" } draft, ProposedVersion: { } target }
            || !nodes.TryGetValue(request.From, out var from) || from is not { State: "recorded-generation", Identity.Kind: "Tool" }
            || !nodes.TryGetValue(request.To, out var to) || to.State != "definition" || to.Identity != from.Identity
            || from.Evidence?.Generation is not { } before || to.Evidence?.Generation is not { } after || after <= before
            || nodes[steps[0].Consumer] is not { State: "publication" } source || source.Identity != draft.Identity
            || !steps[0].BeforeBindings.Any(edge => edge.Target == from.Id && edge.Kind == "exact-dependency" && edge.SourceField == "source.tool"))
            return null;

        return new(from, to, draft, source, target);
    }

    public async Task<ReconciliationPreview> RevalidateAsync(ReconciliationRevalidationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ExpectedDigest is null || request.ExpectedDigest.Length != 64 || !request.ExpectedDigest.All(Uri.IsHexDigit))
            throw new ReconciliationPreviewException("reconciliation_request_invalid");
        var fresh = await PreviewAsync(request.Request, ct);
        if (!string.Equals(fresh.Digest, request.ExpectedDigest, StringComparison.Ordinal)) throw new ReconciliationPreviewException("reconciliation_review_stale");
        return fresh;
    }
    private static IReadOnlyList<string> DependencyOrder(HashSet<string> selected, SystemGraphImpactPath[] paths, SortedSet<string> blockers)
    {
        var requirements = selected.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var preceding = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in path.Nodes.Where(selected.Contains))
            {
                requirements[id].UnionWith(preceding);
                preceding.Add(id);
            }
        }
        var pending = new SortedSet<string>(selected, StringComparer.Ordinal);
        var result = new List<string>();
        while (pending.Count > 0)
        {
            var ready = pending.FirstOrDefault(id => !requirements[id].Overlaps(pending));
            if (ready is null) { blockers.Add("dependency-cycle"); result.AddRange(pending); break; }
            pending.Remove(ready); result.Add(ready);
        }
        return result;
    }
    private static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 512;
}
