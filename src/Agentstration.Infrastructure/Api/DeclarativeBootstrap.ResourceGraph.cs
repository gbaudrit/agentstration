using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class DeclarativeBootstrapService
{
    private sealed record GraphSource(LoadedBootstrapProfile Profile, BootstrapResourceSource Source,
        IReadOnlyList<ResourceGraphIssue> Issues);

    private async Task<IReadOnlyList<GraphSource>> OrderGraphResourcesAsync(IReadOnlyList<LoadedBootstrapProfile> profiles,
        IReadOnlyList<BootstrapBindingSelection> bindings, BootstrapApplicationTarget? target, CancellationToken ct)
    {
        var sources = profiles.SelectMany(profile => profile.Resources.Select(source => new GraphSource(profile, source, []))).ToArray();
        if (graphPlanner is null) return sources;
        var declarations = new List<BootstrapGraphResource>();
        foreach (var entry in sources)
        {
            try
            {
                var resource = ResolveResource(entry.Source, entry.Profile, bindings);
                var operation = new BootstrapResourceOperationContext(entry.Profile.Summary.Name, entry.Profile.DirectoryPath, entry.Profile.Summary.Scope, target);
                declarations.Add(new(entry.Source.Location, resource, BootstrapExtensionReferencePreparation.ConsumerScope(operation)));
            }
            catch (Exception exception) when (exception is DeclarativeBootstrapException or InvalidOperationException)
            { /* The owning per-resource preview below preserves the original binding diagnostic. */ }
        }
        var plan = await graphPlanner.PlanAsync(declarations, ct);
        var lookup = sources.ToDictionary(entry => entry.Source.Location, StringComparer.Ordinal);
        var ordered = plan.Order.Select(key => lookup[key] with
        {
            // External checks remain with existing family Plan/Prepare commands; graph calculation performs no privileged reads.
            Issues = plan.Issues[key].Where(issue => issue.Code is not ("external-reference-unverified" or "physical-reference-unverified")).ToArray()
        }).ToList();
        ordered.AddRange(sources.Where(entry => !plan.Order.Contains(entry.Source.Location, StringComparer.Ordinal)));
        return ordered;
    }
}
