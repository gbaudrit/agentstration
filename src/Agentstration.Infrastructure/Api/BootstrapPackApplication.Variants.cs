using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs.Contracts;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapPackApplication
{
    private static BootstrapPackVariantComparison CompareVariants(PackDeploymentActivation active, PackArchivePin archive,
        IReadOnlyList<string> profiles, string? requestedVariant, IReadOnlyList<BootstrapProfileSummary>? summaries)
    {
        var comparison = new BootstrapPackVariantComparison(active.ApplicationId, active.Variant, requestedVariant);
        if (summaries is null || !active.RequiresVariantReconfiguration(requestedVariant) || !MatchesArchive(active.Release, archive)
            || !OrderedProfiles(active).Select(profile => profile.Profile).SequenceEqual(profiles))
            return comparison;

        var changes = new List<BootstrapPackVariantModelChange>();
        foreach (var profile in profiles)
        {
            var summary = summaries.SingleOrDefault(summary => summary.Name == profile);
            var before = Bindings(summary, active.Variant);
            var after = Bindings(summary, requestedVariant);
            foreach (var role in before.Keys.Union(after.Keys).Order())
            {
                var previous = before.GetValueOrDefault(role);
                var requested = after.GetValueOrDefault(role);
                if (previous != requested)
                    changes.Add(new(profile, role, previous, requested));
            }
        }
        return changes.Count == 0 ? comparison : comparison with { ModelChanges = changes };
    }

    private static Dictionary<BootstrapModelRole, BootstrapPackVariantModelBinding> Bindings(BootstrapProfileSummary? summary, string? variant)
    {
        var modelRoles = summary?.Infrastructure?.Variants.SingleOrDefault(item => item.Name == variant)?.ModelRoles ?? [];
        return modelRoles.ToDictionary(role => role.Role, role =>
        {
            var input = summary?.InfrastructureModelInputs?.SingleOrDefault(input => input.Variant == variant && input.Role == role.Role);
            return new BootstrapPackVariantModelBinding(role.ModelProfile, input?.Provider, input?.Configuration, input?.FixedModel,
                input?.DefaultModel, input?.OutputFormat);
        });
    }
}
