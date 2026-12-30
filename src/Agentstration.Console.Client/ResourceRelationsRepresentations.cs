using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Web.Console;

public sealed record ResourceRelationsRepresentation(string Id, string? Version);

internal static class ResourceRelationsRepresentations
{
    internal static IReadOnlyList<ResourceRelationsRepresentation> Choices(SystemGraphPage observation, string root)
    {
        if (observation.Nodes.FirstOrDefault(node => node.Id == root && node.State == "definition") is null) return [];
        var publications = observation.Relations.Where(edge => IsPublicationOf(edge, root))
            .Select(edge => edge.Target).ToHashSet(StringComparer.Ordinal);
        return
        [
            new(root, null),
            .. observation.Nodes.Where(node => publications.Contains(node.Id) && node.State == "publication"
                    && node.Evidence?.Publication is not null)
                .Select(node => new ResourceRelationsRepresentation(node.Id, node.Evidence!.Publication))
                .OrderByDescending(choice => choice.Version, StringComparer.Ordinal)
                .ThenBy(choice => choice.Id, StringComparer.Ordinal)
        ];
    }

    internal static bool IsPublicationOf(SystemGraphRelation edge, string root) =>
        edge.Source == root && edge.Kind is ("publication" or "knowledge-publication");

    internal static SystemGraphPage Restrict(SystemGraphPage observation, IReadOnlySet<string> excluded, bool definitionsOnly)
    {
        if (excluded.Count == 0 && !definitionsOnly) return observation;
        var nodes = definitionsOnly ? DefinitionNodes(observation) : observation.Nodes.Where(node => !excluded.Contains(node.Id));
        var kept = nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return observation with
        {
            Nodes = kept.Values.ToArray(),
            Relations = observation.Relations.Where(edge => kept.ContainsKey(edge.Source) && kept.ContainsKey(edge.Target)
                && (edge.ViaNodeId is null || kept.ContainsKey(edge.ViaNodeId)))
                .Select(edge => edge.RestrictPath(kept.ContainsKey)).Distinct().ToArray()
        };
    }

    private static IEnumerable<SystemGraphNode> DefinitionNodes(SystemGraphPage observation)
    {
        var definitions = observation.Nodes.Where(node => node.State == "definition"
            && node.Id == SystemGraphIds.Definition(node.Identity.ResourceUid) && node.Deployment is null && node.ExternalService is null
            && node.Identity.Kind is not "KnowledgeInstance").ToDictionary(node => node.Identity);
        return observation.Nodes.Where(node => definitions.TryGetValue(node.Identity, out var definition)
            && (node.Id == definition.Id
                || node.PartKind == "KnowledgeUnit" && node.Identity.Kind == "Knowledge"
                // The summary can use a pin to the same saved definition, preserving the original edge evidence.
                || node.State == "recorded-generation" && node.Evidence?.Generation is { } generation
                    && definition.Evidence?.Generation == generation));
    }
}
