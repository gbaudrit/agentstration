using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Web.Console;

public sealed record ResourceRelationshipMapLink(SystemExplorerLink Evidence, string Caption);
public sealed record ResourceRelationshipMap(SystemGraphPage Graph, IReadOnlyList<ResourceRelationshipMapLink> Links,
    IReadOnlyDictionary<string, IReadOnlyList<SystemGraphNode>> RepresentedNodes, bool Limited)
{
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ExternalOrigins { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
}

/// <summary>Projects the same authorized relationships for any overview root; it does not resolve references.</summary>
public static class ResourceRelationshipMaps
{
    private const int NodeLimit = 28;
    private const int CallerLimit = 6;
    public static IReadOnlyList<string> ContributorFamilies { get; } = Array.AsReadOnly(new[]
    {
        "agent-information", "agents", "connected-services", "data-sources-and-queries", "flows", "knowledge", "storage", "stores", "tools"
    });

    // Recorded generations can add steps between the resources shown on the map.
    public static SystemGraphStreamQuery CreateQuery(ResourceNamespace ns, string root) =>
        new(ns, root, MaximumDepth: 11)
        {
            IncludeRootPublications = true,
            IncludePublicationOwners = true,
            ContributorFamilies = ContributorFamilies
        };

    private static readonly HashSet<string> CardKinds = new(StringComparer.Ordinal)
    {
        "Flow", "Agent", "KnowledgeVersion", "DataSource", "Store", "StoreProfileVersion",
        "DataSourceProfile", "Storage", "ConnectedService", "ExternalService"
    };
    private static readonly HashSet<string> IntermediateKinds = new(StringComparer.Ordinal)
    { "KnowledgeBinding", "KnowledgeBoundUnit", "ConnectedServiceOperation" };

    public static ResourceRelationshipMap Create(SystemGraphPage observation, string root)
    {
        var window = observation with
        {
            Nodes = observation.Nodes.Where(node => CardKinds.Contains(node.DisplayKind) || IntermediateKinds.Contains(node.DisplayKind) || node.DisplayKind == "AgentRevision").ToArray()
        };
        var summary = SystemExplorerSummaries.Create(observation, window, root,
            restrictAgentAccess: false, mergeKnowledgeUnits: false, preferDefinitions: true);
        var nodes = summary.Graph.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        if (!nodes.TryGetValue(root, out var focus)) return new(window with { Nodes = [], Relations = [] }, [], summary.RepresentedNodes, false);
        var observed = window.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        bool SameGeneration(string first, string second) => first == second ||
            observed.TryGetValue(first, out var left) && observed.TryGetValue(second, out var right) && SameRecordedGeneration(left, right);

        var rootLinks = summary.Links.Where(link => link.Source.Id == root).SelectMany(link => link.Paths).SelectMany(path => path.Steps).ToArray();
        var revisionOwners = summary.Links.Where(link => link.Source.DisplayKind == "Agent" && link.Target.DisplayKind == "AgentRevision"
                && link.Paths.Any(path => path.Steps is [{ Kind: "publication" }]))
            .GroupBy(link => link.Target.Id, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Source, StringComparer.Ordinal);
        // Keep only the exact local binding selected by this consumer of the publication.
        var selectedBindings = rootLinks.Where(edge => edge.ViaNodeId is not null &&
                edge.Kind is (SystemGraphRelationKinds.AgentKnowledgeExploitation or "agent-knowledge-version"))
            .Select(edge => (edge.Target, edge.ViaNodeId!)).ToHashSet();

        var transitions = new List<(SystemGraphNode From, SystemGraphNode To, string Caption, SystemExplorerLinkPath Path)>();
        foreach (var link in summary.Links)
            foreach (var path in link.Paths)
            {
                if (path.Steps.Count != 1) continue;
                var step = path.Steps[0];
                // Revision edges remain inspectable as evidence on a single logical Agent card.
                // The Agent's own overview still follows its saved selection for outgoing links.
                if (focus.DisplayKind == "Agent" && link.Source.DisplayKind == "AgentRevision") continue;
                var source = link.Source.DisplayKind == "AgentRevision" ? revisionOwners.GetValueOrDefault(link.Source.Id) : link.Source;
                var target = link.Target.DisplayKind == "AgentRevision" ? revisionOwners.GetValueOrDefault(link.Target.Id) : link.Target;
                if (source is null || target is null || source.Id == target.Id) continue;
                var caption = Caption(source, target, step);
                if (caption is null) continue;
                if (step.Kind == "knowledge-local-binding" && focus.DisplayKind is ("Agent" or "AgentRevision")
                    && !selectedBindings.Contains((step.Source, step.Target))) continue;
                transitions.Add((source, target, caption, path));
            }

        var outgoing = transitions.ToLookup(item => item.From.Id, StringComparer.Ordinal);
        var candidates = new List<ResourceRelationshipMapLink>();
        foreach (var card in nodes.Values.Where(node => CardKinds.Contains(node.DisplayKind)))
        {
            var pending = new Queue<(SystemGraphNode Node, SystemGraphNode? Via, SystemGraphRelation[] Steps, string Caption)>();
            foreach (var first in outgoing[card.Id])
                pending.Enqueue((first.To, IntermediateKinds.Contains(first.To.DisplayKind) ? first.To : null, [.. first.Path.Steps], first.Caption));
            var examined = 0;
            while (pending.TryDequeue(out var path) && examined++ < 128)
            {
                if (CardKinds.Contains(path.Node.DisplayKind))
                {
                    var evidence = new SystemExplorerLink(SystemExplorerSummaries.LinkId(card.Id, path.Node.Id), card, path.Node,
                        [new(path.Caption, path.Via, path.Steps)]);
                    candidates.Add(new(evidence, path.Caption));
                    continue;
                }
                if (path.Steps.Length >= 4) continue;
                foreach (var next in outgoing[path.Node.Id].Where(item => item.To.Id != card.Id))
                {
                    if (path.Node.DisplayKind == "ConnectedServiceOperation" &&
                        !SameGeneration(path.Steps[^1].Target, next.Path.Steps[0].Source)) continue;
                    pending.Enqueue((next.To, path.Via, [.. path.Steps, .. next.Path.Steps], next.Caption));
                }
            }
        }

        var grouped = candidates.GroupBy(item => item.Evidence.Id, StringComparer.Ordinal).Select(group =>
        {
            var first = group.First();
            return first with { Evidence = first.Evidence with { Paths = group.SelectMany(item => item.Evidence.Paths).ToArray() } };
        }).ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal) { root };
        bool limited = false;
        // Incoming callers are shown alongside the outgoing neighborhood. They cannot introduce
        // unrelated dependencies of their own into this resource's overview.
        var forward = grouped.Where(item => item.Evidence.Target.DisplayKind != "ExternalService")
            .ToLookup(item => item.Evidence.Source.Id, item => item.Evidence.Target.Id, StringComparer.Ordinal);
        var incoming = grouped.Where(item => item.Evidence.Target.Id == root).Select(item => item.Evidence.Source.Id)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(CallerLimit + 1).ToArray();
        limited = incoming.Length > CallerLimit;
        foreach (var id in incoming.Take(CallerLimit)) Add(id);
        var expanded = new HashSet<string>(StringComparer.Ordinal) { root };
        var queue = new Queue<string>();
        queue.Enqueue(root);
        while (queue.TryDequeue(out var current))
            foreach (var next in forward[current].Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                if (Add(next) && expanded.Add(next)) queue.Enqueue(next);

        var links = grouped.Where(item => item.Evidence.Target.DisplayKind != "ExternalService" &&
            ids.Contains(item.Evidence.Source.Id) && ids.Contains(item.Evidence.Target.Id)).ToList();
        var servicePins = links.Where(item => item.Evidence.Target.DisplayKind == "ConnectedService" && expanded.Contains(item.Evidence.Source.Id))
            .ToLookup(item => item.Evidence.Target.Id, item => item.Evidence.Paths, StringComparer.Ordinal);
        var externalOrigins = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var endpoint in grouped.Where(item => item.Evidence.Target.ExternalService is not null && expanded.Contains(item.Evidence.Source.Id)))
        {
            // Enrich the connected service only with declarations matching a generation reached by the map.
            var service = endpoint.Evidence.Source;
            var declaringNode = endpoint.Evidence.Paths[0].Steps[0].Source;
            if (!(service.Id == root && SameGeneration(root, declaringNode)) &&
                !servicePins[service.Id].SelectMany(paths => paths).Any(path => SameGeneration(path.Steps[^1].Target, declaringNode))) continue;
            if (!externalOrigins.TryGetValue(service.Id, out var origins))
                externalOrigins[service.Id] = origins = new(StringComparer.Ordinal);
            origins.Add(endpoint.Evidence.Target.ExternalService!.Origin);
        }
        var graph = window with
        {
            Nodes = ids.Select(id => nodes[id]).ToArray(),
            Relations = links.Select(item => new SystemGraphRelation(item.Evidence.Source.Id, item.Evidence.Target.Id, item.Evidence.Id)).ToArray()
        };
        return new(graph, links, summary.RepresentedNodes, limited)
        {
            ExternalOrigins = externalOrigins.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value.ToArray(), StringComparer.Ordinal)
        };

        bool Add(string id)
        {
            if (ids.Contains(id)) return true;
            if (ids.Count < NodeLimit) return ids.Add(id);
            limited = true;
            return false;
        }
    }

    private static bool SameRecordedGeneration(SystemGraphNode left, SystemGraphNode right) =>
        left.Identity == right.Identity && left.Evidence?.Generation is { } generation && generation == right.Evidence?.Generation;

    private static string? Caption(SystemGraphNode source, SystemGraphNode target, SystemGraphRelation relation) =>
        (source.DisplayKind, target.DisplayKind, relation.Kind) switch
        {
            ("Flow", "Agent" or "Flow", "exact-dependency") when source.State == "publication" => "Calls",
            ("Flow", "Flow", "publication") => "Publishes",
            ("Agent", "KnowledgeVersion", SystemGraphRelationKinds.AgentKnowledgeExploitation or "agent-knowledge-version") => "Knowledge",
            ("Agent", "Store", "agent-private-store") => "PrivateMemory",
            ("Agent", "StoreProfileVersion", "agent-private-store-profile") => "PrivateMemory",
            ("KnowledgeVersion", "KnowledgeBinding", "knowledge-local-binding") => "UsesData",
            ("KnowledgeBinding", "KnowledgeBoundUnit", "knowledge-unit") => "UsesData",
            ("KnowledgeBoundUnit", "DataSource" or "Store", "exact-dependency") => "UsesData",
            ("DataSource", "DataSourceProfile", "dynamic-dependency") when relation.SourceField == "definition.profile" => "UsesProfile",
            ("DataSource", "Store", "store-producer-output") => "Feeds",
            ("Store" or "StoreProfileVersion" or "DataSource", "Storage", "exact-dependency") => "UsesStorage",
            ("DataSource", "ConnectedServiceOperation", "exact-dependency") when relation.SourceField == "definition.dataset.acquisition.operation" => "AcquiresFrom",
            ("ConnectedServiceOperation", "ConnectedService", "exact-dependency") when relation.SourceField == "definition.service" => "AcquiresFrom",
            ("Storage", "ConnectedService", "exact-dependency") when relation.SourceField == "definition.connectedService" => "UsesService",
            ("ConnectedService", "ExternalService", "declared-external-service") => "DeclaredEndpoint",
            _ => null
        };
}
