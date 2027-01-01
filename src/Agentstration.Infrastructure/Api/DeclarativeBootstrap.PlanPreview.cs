using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using NativeGraph = Agentstration.ResourceGraph.ResourceGraph;

namespace Agentstration.Web.Hosting;

public sealed partial class DeclarativeBootstrapService
{
    internal async Task<LoadedBootstrapSelection> InspectProspectiveWorkspaceAsync(BootstrapVersionedComposition composition,
        ResourceScopeRef tenant, string? variant, CancellationToken cancellationToken)
    {
        var loaded = await (compositions ?? throw new DeclarativeBootstrapException("Versioned Bootstrap compositions are not configured."))
            .InspectWorkspacePlanAsync(composition, tenant, variant, cancellationToken);
        try
        {
            if (versionHistory is not null)
                await versionHistory.ValidateAsync(loaded.Profiles, loaded.SourceProvenance, cancellationToken);
            return loaded;
        }
        catch
        {
            await loaded.DisposeAsync();
            throw;
        }
    }

    private static IReadOnlyList<LoadedBootstrapProfile> OrderPlanProfiles(LoadedBootstrapSelection selection,
        BootstrapProfileScope scope, ResourceScopeRef target)
    {
        var dependencies = selection.Composition?.Dependencies;
        if (dependencies?.IsComplete != true) return selection.Profiles;
        var sourceProfiles = new Dictionary<ScopedResourceAddress, LoadedBootstrapProfile>();
        foreach (var profile in selection.Profiles)
            foreach (var source in profile.Resources)
            {
                var resource = source.Resource;
                var address = new ScopedResourceAddress(target, resource.Metadata.Namespace, resource.Kind, resource.Metadata.Name);
                sourceProfiles.Add(address, profile with { Resources = [source] });
            }
        foreach (var dependent in dependencies.Discovered)
        {
            var address = dependent.Target;
            var document = selection.DependencyDocuments![address].Document;
            var source = new BootstrapResourceSource(document, $"@dependencies/{NativeGraph.Id(address)}");
            var profile = new LoadedBootstrapProfile(new("@dependencies", "Required resources", null, scope, 0, 1, dependent.ContentDigest,
                []), string.Empty, [source])
            { UnitOnly = true };
            sourceProfiles.Add(address, profile);
        }
        return dependencies.Order.Select(address => sourceProfiles[address]).ToArray();
    }

    private static ScopedResourceAddress? PlanAddress(BootstrapProfileSelection selection, BootstrapResourceOperationContext operation,
        BootstrapResourceDocument resource) => selection.DeclarativePlanOptions is null ? null
        : new(BootstrapExtensionReferencePreparation.ConsumerScope(operation), resource.Metadata.Namespace, resource.Kind, resource.Metadata.Name);

    private static bool HasDeferredGraphDependency(LoadedBootstrapSelection selection, ScopedResourceAddress? consumer,
        IReadOnlySet<ScopedResourceAddress> retainedTargets, bool allowRetainedOutputs) =>
        consumer is not null && selection.Composition?.Dependencies is { IsComplete: true } graph
        && graph.Edges.Any(edge => edge.Consumer == consumer && edge.OrdersApplication
            && (edge.State == "DeferredOutput" && !allowRetainedOutputs || edge.State is "DeferredOutput" or "Declared"
                && (edge.TargetAddress is not { } target || !retainedTargets.Contains(target))));
}
