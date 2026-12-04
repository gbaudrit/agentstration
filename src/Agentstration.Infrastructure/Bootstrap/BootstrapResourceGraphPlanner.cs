using Agentstration.ResourceGraph;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed record BootstrapGraphResource(string Key, BootstrapResourceDocument Resource, ResourceScopeRef Scope);

public sealed record BootstrapGraphPlan(IReadOnlyList<string> Order,
    IReadOnlyDictionary<string, IReadOnlyList<ResourceGraphIssue>> Issues,
    IReadOnlyList<string> UnmodeledKinds, ResourceApplicationPlan Graph)
{
    public bool IsComplete => UnmodeledKinds.Count == 0 && Graph.IsComplete;
}

/// <summary>Bootstrap adaptation only. Family commands remain responsible for external and physical validation.</summary>
public sealed class BootstrapResourceGraphPlanner(IEnumerable<IResourceGraphFamily> families, IResourceScopeResolver? scopes = null)
{
    private readonly IReadOnlyList<IResourceGraphFamily> families = families.ToArray();

    public async Task<BootstrapGraphPlan> PlanAsync(IReadOnlyList<BootstrapGraphResource> resources, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resources);
        var supported = families.Select(family => family.Kind).ToHashSet(StringComparer.Ordinal);
        var hierarchy = new Dictionary<ResourceScopeRef, IReadOnlyList<ResourceScopeRef>>();
        foreach (var owner in resources.Select(resource => resource.Scope).Distinct())
        {
            var resolved = scopes is null ? null : await scopes.ResolveAsync(owner, cancellationToken);
            hierarchy[owner] = resolved is null ? [owner] : [owner, .. resolved.Ancestors.Select(ancestor => ancestor.Ref)];
        }
        var graph = new Agentstration.ResourceGraph.ResourceGraph(families, owner => hierarchy[owner]);
        foreach (var resource in resources.Where(resource => supported.Contains(resource.Resource.Kind)))
            graph.Add(Address(resource), resource.Resource.Definition);
        var plan = await graph.GetApplicationPlanAsync(cancellationToken);
        var issues = plan.Validation.Issues.ToList();
        var byResource = resources.ToDictionary(resource => resource.Key, resource => (IReadOnlyList<ResourceGraphIssue>)issues
            .Where(issue => issue.Resource == Address(resource)).ToArray(), StringComparer.Ordinal);
        var rank = plan.Order.Select((node, index) => (node.Id, index)).ToDictionary(item => item.Id, item => item.index, StringComparer.Ordinal);
        var unmodeled = resources.Select(resource => resource.Resource.Kind).Where(kind => !supported.Contains(kind))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var orderedKnown = new Queue<BootstrapGraphResource>(resources.Where(resource => supported.Contains(resource.Resource.Kind))
            .OrderBy(resource => rank.GetValueOrDefault(Agentstration.ResourceGraph.ResourceGraph.Id(Address(resource)), int.MaxValue))
            .ThenBy(resource => Agentstration.ResourceGraph.ResourceGraph.Id(Address(resource)), StringComparer.Ordinal).ToArray());
        // A partially modeled composition retains its WHOLE original sequence: moving a known node
        // across an opaque producer could violate a dependency that this projection cannot describe.
        var order = unmodeled.Length == 0 ? orderedKnown.Select(resource => resource.Key).ToArray() : resources.Select(resource => resource.Key).ToArray();
        return new(order, byResource, unmodeled, plan);
    }

    private static ScopedResourceAddress Address(BootstrapGraphResource resource) => new(resource.Scope,
        resource.Resource.Metadata.Namespace, resource.Resource.Kind, resource.Resource.Metadata.Name);
}
