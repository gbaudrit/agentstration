using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Web.Console;

public sealed record ResourceRelationshipMapLink(SystemExplorerLink Evidence, string Caption);
public enum ExtensionProviderTarget { Resource, Implementation, Type }
public sealed record ResourceExtensionProvider(string Name, ExtensionProviderTarget Target);
public sealed record ResourceRelationshipMap(SystemGraphPage Graph, IReadOnlyList<ResourceRelationshipMapLink> Links,
    IReadOnlyDictionary<string, IReadOnlyList<SystemGraphNode>> RepresentedNodes,
    IReadOnlyDictionary<string, IReadOnlyList<ResourceExtensionProvider>> ExtensionProviders, bool Limited)
{
    public bool HasContent => Links.Count > 0 || ExtensionProviders.Count > 0;
}

/// <summary>Projects the same authorized relationships for any overview root; it does not resolve references.</summary>
public static class ResourceRelationshipMaps
{
    private const int NodeLimit = 28;
    private const int CallerLimit = 6;
    public static IReadOnlyList<string> ContributorFamilies { get; } = Array.AsReadOnly(new[]
    {
        "agent-information", "agents", "connected-services", "data-sources-and-queries", "extensions", "flows", "knowledge", "storage", "stores", "tools"
    });

    // The logical Agent-to-Storage chain includes exact generation nodes. Observe its
    // implementation publication and provider registration too, including the saved name.
    public static SystemGraphStreamQuery CreateQuery(ResourceNamespace ns, string root) =>
        new(ns, root, MaximumDepth: 11)
        {
            IncludeRootPublications = true,
            ContributorFamilies = ContributorFamilies
        };

    private static readonly HashSet<string> CardKinds = new(StringComparer.Ordinal)
    {
        "Flow", "Agent", "AgentRevision", "Knowledge", "KnowledgeVersion", "DataSource", "Store", "StoreProfileVersion",
        "Storage", "ConnectedService", "ExternalService"
    };
    private static readonly HashSet<string> IntermediateKinds = new(StringComparer.Ordinal)
    { "KnowledgeBinding", "KnowledgeBoundUnit", "ConnectedServiceOperation" };

    public static ResourceRelationshipMap Create(SystemGraphPage observation, string root)
    {
        var window = observation with
        {
            Nodes = observation.Nodes.Where(node => CardKinds.Contains(node.DisplayKind) || IntermediateKinds.Contains(node.DisplayKind)).ToArray()
        };
        var summary = SystemExplorerSummaries.Create(observation, window, root,
            restrictAgentAccess: false, mergeKnowledgeUnits: false, preferDefinitions: true);
        var nodes = summary.Graph.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        if (!nodes.TryGetValue(root, out var focus)) return new(window with { Nodes = [], Relations = [] }, [], summary.RepresentedNodes,
            new Dictionary<string, IReadOnlyList<ResourceExtensionProvider>>(), false);
        var observed = observation.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        bool SameGeneration(string first, string second) => first == second ||
            observed.TryGetValue(first, out var left) && observed.TryGetValue(second, out var right) && SameRecordedGeneration(left, right);

        var rootLinks = summary.Links.Where(link => link.Source.Id == root).SelectMany(link => link.Paths).SelectMany(path => path.Steps).ToArray();
        var revisions = rootLinks.Where(edge => edge.Kind == "publication" && nodes.GetValueOrDefault(edge.Target)?.DisplayKind == "AgentRevision")
            .Select(edge => edge.Target).ToHashSet(StringComparer.Ordinal);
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
                var target = revisions.Contains(link.Target.Id) && link.Source.DisplayKind == "Flow" ? focus : link.Target;
                var caption = Caption(link.Source, target, step);
                if (caption is null) continue;
                if (step.Kind == "knowledge-local-binding" && focus.DisplayKind is ("Agent" or "AgentRevision")
                    && !selectedBindings.Contains((step.Source, step.Target))) continue;
                transitions.Add((link.Source, target, caption, path));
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
        foreach (var endpoint in grouped.Where(item => item.Evidence.Target.DisplayKind == "ExternalService" && expanded.Contains(item.Evidence.Source.Id)))
        {
            // The currently declared origin only completes a path that reaches this service generation.
            var service = endpoint.Evidence.Source;
            var declaringNode = endpoint.Evidence.Paths[0].Steps[0].Source;
            if ((service.Id == root && SameGeneration(root, declaringNode) ||
                 servicePins[service.Id].SelectMany(paths => paths).Any(path => SameGeneration(path.Steps[^1].Target, declaringNode))) &&
                Add(endpoint.Evidence.Target.Id))
                links.Add(endpoint);
        }
        var graph = window with
        {
            Nodes = ids.Select(id => nodes[id]).ToArray(),
            Relations = links.Select(item => new SystemGraphRelation(item.Evidence.Source.Id, item.Evidence.Target.Id, item.Evidence.Id)).ToArray()
        };
        return new(graph, links, summary.RepresentedNodes, ExtensionProviders(graph.Nodes, observed, observation.Relations), limited);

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

    private static Dictionary<string, IReadOnlyList<ResourceExtensionProvider>> ExtensionProviders(IReadOnlyList<SystemGraphNode> cards,
        IReadOnlyDictionary<string, SystemGraphNode> observed, IReadOnlyList<SystemGraphRelation> relations)
    {
        var result = new Dictionary<string, IReadOnlyList<ResourceExtensionProvider>>(StringComparer.Ordinal);
        var outgoing = relations.Where(relation => relation.Role is SystemGraphRelationRoles.Implementation
                or SystemGraphRelationRoles.ImplementationType or SystemGraphRelationRoles.ExtensionProvider)
            .ToLookup(relation => relation.Source, StringComparer.Ordinal);
        var definitions = observed.Values.Where(node => node.State == "definition" && node.Id == SystemGraphIds.Definition(node.Identity.ResourceUid))
            .ToDictionary(node => node.Identity);
        foreach (var card in cards)
        {
            var providers = new HashSet<ResourceExtensionProvider>();
            var visited = new HashSet<(string Id, ExtensionProviderTarget Subject)> { (card.Id, ExtensionProviderTarget.Resource) };
            var pending = new Queue<(SystemGraphNode Node, ExtensionProviderTarget Subject)>();
            pending.Enqueue((card, ExtensionProviderTarget.Resource));
            while (pending.TryDequeue(out var item))
            {
                var (current, subject) = item;
                // Follow the recorded implementation. A current definition can complete the path only for the same generation.
                var matching = definitions.GetValueOrDefault(current.Identity);
                var edges = matching is not null && matching.Id != current.Id && SameRecordedGeneration(current, matching)
                    ? outgoing[current.Id].Concat(outgoing[matching.Id]) : outgoing[current.Id];
                foreach (var edge in edges)
                {
                    if (!observed.TryGetValue(edge.Target, out var target)) continue;
                    if (edge.Role == SystemGraphRelationRoles.ExtensionProvider)
                    {
                        if (target.DisplayKind == "ExtensionRegistration" &&
                            (definitions.GetValueOrDefault(target.Identity)?.DisplayName ?? target.DisplayName) is { } name &&
                            !string.IsNullOrWhiteSpace(name))
                            providers.Add(new(name, subject));
                        continue;
                    }

                    var targetSubject = edge.Role == SystemGraphRelationRoles.ImplementationType || subject == ExtensionProviderTarget.Type
                        ? ExtensionProviderTarget.Type : ExtensionProviderTarget.Implementation;
                    if (visited.Add((target.Id, targetSubject))) pending.Enqueue((target, targetSubject));
                }
            }
            if (providers.Count > 0)
                result.Add(card.Id, providers.OrderBy(provider => provider.Target).ThenBy(provider => provider.Name, StringComparer.Ordinal).ToArray());
        }
        return result;
    }

    private static string? Caption(SystemGraphNode source, SystemGraphNode target, SystemGraphRelation relation) =>
        (source.DisplayKind, target.DisplayKind, relation.Kind) switch
        {
            ("Flow", "Agent" or "AgentRevision" or "Flow", "exact-dependency") when source.State == "publication" => "Calls",
            ("Flow", "Flow", "publication") => "Publishes",
            ("Agent" or "AgentRevision", "KnowledgeVersion", SystemGraphRelationKinds.AgentKnowledgeExploitation or "agent-knowledge-version") => "Knowledge",
            ("Agent" or "AgentRevision", "Store", "agent-private-store") => "PrivateMemory",
            ("Agent" or "AgentRevision", "StoreProfileVersion", "agent-private-store-profile") => "PrivateMemory",
            ("Knowledge", "KnowledgeVersion", "knowledge-publication") => "Publishes",
            ("KnowledgeVersion", "KnowledgeBinding", "knowledge-local-binding") => "UsesData",
            ("KnowledgeBinding", "KnowledgeBoundUnit", "knowledge-unit") => "UsesData",
            ("KnowledgeBoundUnit", "DataSource" or "Store", "exact-dependency") => "UsesData",
            ("DataSource", "Store", "store-producer-output") => "Feeds",
            ("Store" or "StoreProfileVersion" or "DataSource", "Storage", "exact-dependency") => "UsesStorage",
            ("DataSource", "ConnectedServiceOperation", "exact-dependency") when relation.SourceField == "definition.dataset.acquisition.operation" => "AcquiresFrom",
            ("ConnectedServiceOperation", "ConnectedService", "exact-dependency") when relation.SourceField == "definition.service" => "AcquiresFrom",
            ("Storage", "ConnectedService", "exact-dependency") when relation.SourceField == "definition.connectedService" => "UsesService",
            ("ConnectedService", "ExternalService", "declared-external-service") => "DeclaredEndpoint",
            _ => null
        };
}
