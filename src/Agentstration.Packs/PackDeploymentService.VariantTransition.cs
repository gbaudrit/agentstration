using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Packs;

public sealed partial class PackDeploymentService
{
    private static void RequireAdmittedVariant(PackDeploymentActivation? active, PackDeploymentAttempt attempt) =>
        RequireAdmittedVariant(active, attempt.Release, attempt.Profiles.Select(item => item.Profile).ToArray(), attempt.Variant, attempt.VariantTransition);

    private static void RequireAdmittedVariant(PackDeploymentActivation? active, PackDeploymentRelease release,
        IReadOnlyList<string> profiles, string? variant, PackDeploymentVariantTransition? transition)
    {
        if (transition is null)
        {
            RequireUnchangedVariant(active, variant);
            return;
        }

        if (active is null || active.ApplicationId != transition.PreviousApplicationId || active.Release != release
            || active.Variant is null || variant is null || !active.RequiresVariantReconfiguration(variant)
            || !active.Profiles.Select(item => item.Deployment.Profile).SequenceEqual(profiles, StringComparer.Ordinal)
            || transition.Effects.Count == 0 || !transition.Effects.Any(item => item.DeclaredModel is not null)
            || transition.Effects.Select(item => (item.ProfileDeploymentUid, item.Kind, item.Target)).Distinct().Count() != transition.Effects.Count
            || (transition.SupersededModelDependencies ?? []).Any(item => item.Kind is not ("ModelProvider" or "ExtensionRegistration")
                || !active.Profiles.SelectMany(profile => profile.BorrowedReferences).Any(dependency => dependency.Native == item))
            || transition.Effects.Any(item => !MatchesVariantSource(active, transition, item)))
            throw Invalid("pack_deployment_variant_transition_stale", "The authorized variant transition no longer matches the active Pack release.");
    }

    private static bool MatchesVariantSource(PackDeploymentActivation active, PackDeploymentVariantTransition transition,
        PackDeploymentVariantEffect claim)
    {
        var profile = active.Profiles.SingleOrDefault(item => item.Deployment.Uid == claim.ProfileDeploymentUid);
        if (profile is null) return false;
        if (claim.Kind == PackDeploymentEffectKind.Borrowed)
            return claim.Previous is null && claim.DeclaredModel is null && claim.ProducerProjection is null
                && claim.Borrowed is { } borrowed && Address(borrowed) == claim.Target
                && borrowed.ScopeRef == ResourceScopeRef.Instance && borrowed.Kind is "ModelProvider" or "ExtensionRegistration";
        if (claim.Kind != PackDeploymentEffectKind.Managed || claim.Borrowed is not null || claim.Previous is not { } previous
            || !profile.ManagedInventory.Any(item => item.Native == previous) || previous.Kind != claim.Target.Kind)
            return false;
        if (claim.ProducerProjection is { } projection)
            return claim.DeclaredModel is null && claim.Target.Kind == "Store" && claim.Target == Address(previous)
                && projection.Kind == "Projection" && projection.ScopeRef == claim.Target.ScopeRef
                && transition.Effects.Any(item => item.ProfileDeploymentUid == claim.ProfileDeploymentUid
                    && item.Kind == PackDeploymentEffectKind.Managed && item.Target == projection);
        if (claim.DeclaredModel is { } declared)
        {
            var selected = active.VariantModels?.SingleOrDefault(item => item.Declared == declared)?.Selected;
            return declared.Kind == "ModelProfile" && declared.ScopeRef == claim.Target.ScopeRef && declared.Namespace == claim.Target.Namespace
                && (selected is not null ? previous == selected : Address(previous) == declared)
                && Address(previous) != claim.Target && !profile.ManagedInventory.Any(item => Address(item.Native) == claim.Target);
        }
        return claim.Target.Kind is "Agent" or "Flow" or "Projection" && claim.Target == Address(previous);
    }

    private static bool MatchesVariantEffect(PackDeploymentVariantTransition transition, PackDeploymentEffect effect)
    {
        var observed = effect.Resource.Native;
        var claim = transition.Effects.SingleOrDefault(item => item.ProfileDeploymentUid == effect.ProfileDeploymentUid
            && item.Kind == effect.Kind && item.Target == Address(observed));
        if (claim is null) return false;
        if (claim.Borrowed is { } borrowed) return borrowed == observed;
        var previous = claim.Previous!;
        if (claim.DeclaredModel is not null) return observed.Uid != previous.Uid && observed.Generation == 1 && observed.Version is null;
        return previous.Uid == observed.Uid && previous.ETag != observed.ETag
            && (claim.ProducerProjection is not null ? observed.Generation == previous.Generation && observed.Version is null
                : previous.Kind == "Flow" ? observed.Version is not null && observed.Version != previous.Version
                : previous.Generation < long.MaxValue && observed.Generation == previous.Generation + 1);
    }

    private static bool MatchesVariantEffects(PackDeploymentVariantTransition transition, IReadOnlyList<PackDeploymentEffect> effects) =>
        effects.Count == transition.Effects.Count && effects.All(effect => MatchesVariantEffect(transition, effect))
        && effects.Select(effect => (effect.ProfileDeploymentUid, effect.Kind, Address(effect.Resource.Native))).Distinct().Count() == effects.Count;

    private static PackDeploymentActivation BuildVariantActivation(PackDeploymentActivation previous, PackDeploymentAttempt attempt, DateTimeOffset completed)
    {
        var activation = BuildActivation(attempt, completed);
        var superseded = attempt.VariantTransition!.Effects.Where(item => item.DeclaredModel is not null).ToArray();
        var supersededDependencies = attempt.VariantTransition.SupersededModelDependencies ?? [];
        var archived = (previous.HistoricalVariantModels ?? []).Concat(superseded.Select(item =>
            new PackDeploymentVariantModelBinding(item.DeclaredModel!.Value, item.Previous!))).ToArray();
        var profiles = activation.Profiles.Select(profile =>
        {
            var before = previous.Profiles.Single(item => item.Deployment == profile.Deployment);
            return profile with
            {
                ManagedInventory = Merge(before.ManagedInventory.Where(item => !superseded.Any(change => change.Previous == item.Native)),
                    profile.ManagedInventory),
                BorrowedReferences = Merge(before.BorrowedReferences.Where(item => !supersededDependencies.Contains(item.Native)),
                    profile.BorrowedReferences)
            };
        }).ToArray();
        var selected = (previous.VariantModels ?? []).ToDictionary(item => item.Declared);
        foreach (var claim in superseded)
        {
            var recorded = attempt.Effects.Single(effect => effect.ProfileDeploymentUid == claim.ProfileDeploymentUid
                && effect.Kind == PackDeploymentEffectKind.Managed && claim.Target == Address(effect.Resource.Native));
            selected[claim.DeclaredModel!.Value] = new(claim.DeclaredModel.Value, recorded.Resource.Native);
        }
        return activation with
        {
            Profiles = profiles,
            VariantModels = selected.Values.OrderBy(item => item.Declared.ToString(), StringComparer.Ordinal).ToArray(),
            HistoricalVariantModels = archived,
            DerivedEffectsApplicationId = previous.DerivedEffectsApplicationId ?? previous.ApplicationId,
            HistoricalVariantModelDependencies = (previous.HistoricalVariantModelDependencies ?? [])
                .Concat(supersededDependencies.Select(item => new PackDeployedResource(item))).Distinct().ToArray()
        };

        static PackDeployedResource[] Merge(IEnumerable<PackDeployedResource> before, IEnumerable<PackDeployedResource> after) =>
            before.Concat(after).GroupBy(item => Address(item.Native)).Select(group => group.Last()).ToArray();
    }

    private static bool SameVariantTransition(PackDeploymentVariantTransition? left, PackDeploymentVariantTransition? right) =>
        left is null ? right is null : right is not null && left.PreviousApplicationId == right.PreviousApplicationId
            && left.Effects.SequenceEqual(right.Effects)
            && (left.SupersededModelDependencies ?? []).SequenceEqual(right.SupersededModelDependencies ?? []);

    private static PackDeploymentActivation PreserveVariantModels(PackDeploymentActivation? previous, PackDeploymentActivation activation)
    {
        if (previous?.VariantModels is not { Count: > 0 } bindings) return activation;
        var current = activation.Profiles.SelectMany(item => item.ManagedInventory).ToLookup(item => Address(item.Native));
        foreach (var binding in bindings)
            if (current[Address(binding.Selected)].ToArray() is not [var exact] || exact.Native != binding.Selected)
                throw Invalid("pack_deployment_variant_receipts_incomplete", "The activation must retain the exact selected Model Profile revisions.");
        return activation with
        {
            VariantModels = bindings,
            HistoricalVariantModels = previous.HistoricalVariantModels,
            HistoricalVariantModelDependencies = previous.HistoricalVariantModelDependencies
        };
    }

    private static ScopedResourceAddress Address(ResourceIdentitySnapshot value) =>
        new(value.ScopeRef, value.Namespace, value.Kind, value.Name);
}
