using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Web.Console;

public sealed record ResourceRelationsView(SystemExplorerSummary Summary, bool CanExpand, bool Limited)
{
    public IReadOnlyList<string> Kinds { get; init; } = [];
    public int TotalCount { get; init; }
    public int HiddenCount { get; init; }
    public int TechnicalHiddenCount { get; init; }
}
public sealed record ResourceRelationsFocus(ResourceScopeRef Context, ResourceNamespace Namespace, string Root, SystemGraphDirection Direction, int Depth);

/// <summary>Bounds a presentation of received, authorized metadata. Never discovers grants.</summary>
public static class ResourceRelationsPresentation
{
    public const int NodeLimit = 80;
    public const int MaximumDepth = 8;

    public static ResourceRelationsView Create(SystemGraphPage observation, string root, SystemGraphDirection direction, int depth, IReadOnlySet<string>? hiddenKinds = null, bool showTechnicalResources = false)
    {
        if (direction is not (SystemGraphDirection.Dependencies or SystemGraphDirection.Usages)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (depth is < 1 or > MaximumDepth) throw new ArgumentOutOfRangeException(nameof(depth));
        var summary = SystemExplorerSummaries.Create(observation, observation, root,
            restrictAgentAccess: direction == SystemGraphDirection.Dependencies, mergeKnowledgeUnits: false);
        var forwardLinks = summary.Links
            .Where(link => link.Paths.Any(path => path.Steps.Any(step => step.Kind is "knowledge-publication" or "knowledge-local-binding")))
            .Select(link => link.Id)
            .ToHashSet(StringComparer.Ordinal);
        bool Reverse(SystemGraphRelation edge) => direction == SystemGraphDirection.Usages && !forwardLinks.Contains(edge.Kind);
        var correspondenceLinks = summary.Links.Where(link => link.Paths.All(path => path.Kind == SystemGraphRelationKinds.KnowledgeUnitCorrespondence))
            .Select(link => link.Id).ToHashSet(StringComparer.Ordinal);
        var outgoing = summary.Graph.Relations.Where(edge => !correspondenceLinks.Contains(edge.Kind))
            .ToLookup(edge => Reverse(edge) ? edge.Target : edge.Source);
        string Next(SystemGraphRelation edge) => Reverse(edge) ? edge.Source : edge.Target;
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var order = new List<string>();
        var queue = new Queue<(string Id, int Depth)>();
        if (summary.Graph.Nodes.Any(node => node.Id == root)) { selected.Add(root); order.Add(root); queue.Enqueue((root, 0)); }
        var expandable = false;
        while (queue.TryDequeue(out var current))
            foreach (var edge in outgoing[current.Id].OrderBy(Next, StringComparer.Ordinal))
            {
                var next = Next(edge);
                if (selected.Contains(next)) continue;
                if (current.Depth == depth) { expandable = true; continue; }
                selected.Add(next); order.Add(next); queue.Enqueue((next, current.Depth + 1));
            }
        var nodes = summary.Graph.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var neighborhood = selected;
        summary = SystemExplorerSummaries.MergeKnowledgeUnits(summary with
        {
            Graph = summary.Graph with
            {
                Nodes = order.Select(id => nodes[id]).ToArray(),
                Relations = summary.Graph.Relations.Where(edge => neighborhood.Contains(edge.Source) && neighborhood.Contains(edge.Target)).ToArray()
            },
            Links = summary.Links.Where(link => neighborhood.Contains(link.Source.Id) && neighborhood.Contains(link.Target.Id)).ToArray()
        }, root);
        var totalCount = summary.Graph.Nodes.Count;
        var technicalHiddenCount = summary.Graph.Nodes.Count(node => !SystemGraphResourceVisibility.IsVisible(node, showTechnicalResources, root));
        summary = SystemGraphResourceVisibility.Apply(summary, showTechnicalResources, root);
        var filtered = summary.Graph.Nodes.Where(node => node.Id == root || hiddenKinds?.Contains(node.DisplayKind) != true).ToArray();
        var limited = filtered.Length > NodeLimit;
        var displayed = filtered.Take(NodeLimit).ToArray();
        selected = displayed.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        var graph = summary.Graph with
        {
            Nodes = displayed,
            Relations = summary.Graph.Relations.Where(edge => selected.Contains(edge.Source) && selected.Contains(edge.Target)).ToArray(),
            GloballyComplete = false
        };
        return new(summary with
        {
            Graph = graph,
            Links = summary.Links.Where(link => selected.Contains(link.Source.Id) && selected.Contains(link.Target.Id)).ToArray(),
            RepresentedNodes = summary.RepresentedNodes.Where(pair => selected.Contains(pair.Key)).ToDictionary()
        }, expandable && depth < MaximumDepth && !limited, limited)
        {
            TechnicalHiddenCount = technicalHiddenCount,
            Kinds = summary.Graph.Nodes.Select(node => node.DisplayKind).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            TotalCount = totalCount,
            HiddenCount = totalCount - filtered.Length
        };
    }
}
