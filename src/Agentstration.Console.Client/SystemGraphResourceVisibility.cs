using System.Security.Cryptography;
using System.Text;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Web.Console;

/// <summary>Presentation only: never changes the received graph or its authorization.</summary>
public static class SystemGraphResourceVisibility
{
    public static bool IsTechnicalKind(string kind) => kind is "StorageType" or "ConnectedServiceType"
        or "ConnectedServiceOperationType" or "FunctionKind" or "ModelProvider" or "ToolProvider" or "ExtensionRegistration";

    public static bool IsVisible(SystemGraphNode node, bool showTechnicalResources, string? root,
        IReadOnlySet<string>? pinnedNodes = null) =>
        showTechnicalResources || node.Id == root || pinnedNodes?.Contains(node.Id) == true
            || node.ExternalService is not null || !IsTechnicalKind(node.Identity.Kind);

    public static SystemExplorerSummary Apply(SystemExplorerSummary input, bool showTechnicalResources, string? root,
        IReadOnlySet<string>? pinnedNodes = null)
    {
        if (showTechnicalResources) return input;
        var visible = input.Graph.Nodes.Where(node => IsVisible(node, false, root, pinnedNodes)).ToDictionary(node => node.Id, StringComparer.Ordinal);
        if (visible.Count == input.Graph.Nodes.Count) return input;
        var hidden = input.Graph.Nodes.Where(node => !visible.ContainsKey(node.Id)).ToDictionary(node => node.Id, StringComparer.Ordinal);
        var outgoing = input.Links.ToLookup(link => link.Source.Id);
        var links = input.Links.Where(link => visible.ContainsKey(link.Source.Id) && visible.ContainsKey(link.Target.Id))
            .GroupBy(link => (link.Source.Id, link.Target.Id))
            .ToDictionary(group => group.Key, group => group.First() with
            {
                Paths = group.SelectMany(link => link.Paths).ToArray(),
                ToolDefinitions = group.SelectMany(link => link.ToolDefinitions).DistinctBy(node => node.Id).ToArray(),
                Provenance = group.SelectMany(link => link.Provenance).Distinct().ToArray()
            });
        foreach (var source in visible.Values)
        {
            var queue = new Queue<(SystemGraphNode Via, SystemExplorerLink[] Links, SystemExplorerLinkPath[] Paths, HashSet<string> Seen)>();
            foreach (var first in outgoing[source.Id])
                if (hidden.TryGetValue(first.Target.Id, out var via))
                    foreach (var path in first.Paths)
                        queue.Enqueue((via, [first], [path], new(StringComparer.Ordinal) { source.Id, via.Id }));
            // Bound display shortcuts independently of metadata discovery; retain only witnessed paths.
            var examined = 0;
            while (queue.TryDequeue(out var current) && examined++ < 128)
            {
                if (current.Links.Length >= 8) continue;
                foreach (var next in outgoing[current.Links[^1].Target.Id])
                {
                    if (current.Seen.Contains(next.Target.Id)) continue;
                    foreach (var path in next.Paths)
                    {
                        var chain = current.Links.Append(next).ToArray();
                        var paths = current.Paths.Append(path).ToArray();
                        if (hidden.ContainsKey(next.Target.Id))
                        {
                            queue.Enqueue((current.Via, chain, paths, new(current.Seen, StringComparer.Ordinal) { next.Target.Id }));
                            continue;
                        }
                        if (!visible.ContainsKey(next.Target.Id)) continue;
                        var key = (source.Id, next.Target.Id);
                        var shortcut = new SystemExplorerLinkPath("technical-path", current.Via, paths.SelectMany(value => value.Steps).ToArray());
                        var definitions = chain.SelectMany(value => value.ToolDefinitions).DistinctBy(node => node.Id).ToArray();
                        var provenance = chain.SelectMany(value => value.Provenance).Distinct().ToArray();
                        if (links.TryGetValue(key, out var existing))
                        {
                            if (existing.Paths.Any(value => value.Kind == shortcut.Kind && value.Steps.SequenceEqual(shortcut.Steps))) continue;
                            links[key] = existing with
                            {
                                Paths = [.. existing.Paths, shortcut],
                                ToolDefinitions = existing.ToolDefinitions.Concat(definitions).DistinctBy(node => node.Id).ToArray(),
                                Provenance = existing.Provenance.Concat(provenance).Distinct().ToArray()
                            };
                        }
                        else
                            links[key] = new("summary:technical-path:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.Id + "\n" + next.Target.Id))),
                                source, next.Target, [shortcut])
                            { ToolDefinitions = definitions, Provenance = provenance };
                    }
                }
            }
        }
        var displayedLinks = links.Values.ToArray();
        return input with
        {
            Graph = input.Graph with
            {
                Nodes = visible.Values.ToArray(),
                Relations = displayedLinks.Select(link => new SystemGraphRelation(link.Source.Id, link.Target.Id, link.Id)).ToArray()
            },
            Links = displayedLinks,
            RepresentedNodes = input.RepresentedNodes.Where(pair => visible.ContainsKey(pair.Key)).ToDictionary()
        };
    }
}
