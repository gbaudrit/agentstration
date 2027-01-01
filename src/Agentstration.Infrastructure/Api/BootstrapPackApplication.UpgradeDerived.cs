using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapPackApplication
{
    private async Task<IReadOnlyList<BootstrapPackDerivedUpgradeEvidence>?> DescribeRetainedDerivedEffectsAsync(
        BootstrapPackUpgradeEvidence upgrade, Guid sourceApplicationId, ResourceScopeRef owner, Guid? tenantId, string? variant,
        IReadOnlyList<BootstrapProfileRevisionEvidence> profiles, IReadOnlyList<BootstrapDeclarativePlanAction> actions,
        CancellationToken cancellationToken)
    {
        var retained = actions.Where(action => IsDerivedUpgradeAction(action) && action.Kind == BootstrapDeclarativeActionKind.Retain).ToArray();
        if (retained.Length == 0) return [];
        if (upgradeResources is not { } resources) return null;

        var name = sourceApplicationId.ToString("N");
        var application = await resources.GetExactAsync<BootstrapApplicationResource>(
            new(owner, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, name), cancellationToken);
        if (application is null && tenantId is { } tenant)
            application = await resources.GetExactAsync<BootstrapApplicationResource>(
                new(ResourceScopeRef.Tenant(tenant), ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, name), cancellationToken);
        if (application?.Value.Definition is not { Status: BootstrapApplicationStatus.Succeeded, DeclarativeExecution: { } prior }
            || prior.ApplicationId != sourceApplicationId
            || sourceApplicationId == upgrade.ActiveApplicationUid && prior.ApprovedPlan.Variant != variant
            || (prior.ApprovedPlan.Target.ExistingScope ?? (prior.CreatedWorkspace?.WorkspaceId is { } created
                ? ResourceScopeRef.Workspace(created) : null)) != owner
            || prior.ApprovedPlan.PackDeployments?.SingleOrDefault(deployment => deployment.Archive == upgrade.PreviousArchive) is not { } priorPack)
            return null;

        var activeVariant = sourceApplicationId == upgrade.ActiveApplicationUid ? null
            : await ReadSuccessfulPackExecutionAsync(upgrade.ActiveApplicationUid, upgrade.PreviousArchive, owner, tenantId, cancellationToken);
        if (activeVariant?.ApprovedPlan.Variant != variant
            || activeVariant?.ApprovedPlan.PackDeployments is not [{ VariantTransition: { } transition }]
            || transition.PreviousApplicationId != sourceApplicationId)
            activeVariant = null;

        var evidence = new List<BootstrapPackDerivedUpgradeEvidence>();
        foreach (var action in retained.OrderBy(action => action.Id, StringComparer.Ordinal))
        {
            var profile = profiles.SingleOrDefault(item => item.Pack == action.ExpectedPack);
            var previous = prior.ApprovedPlan.Actions.SingleOrDefault(item =>
                item.Resource == action.Resource && (item.Owner ?? owner) == owner);
            if (previous is null || profile is null || previous.ExpectedPack?.Selection.Archive != priorPack.Archive
                || !prior.ApprovedPlan.Profiles.Any(item => item.Profile == profile.Profile && item.Pack == previous.ExpectedPack)
                || previous.Manifest is null && previous.UnboundPublication is null
                || ManifestFingerprint(previous) != ManifestFingerprint(action)
                || prior.Steps.SingleOrDefault(item => item.Id == previous.Id) is not
                { Key: var key, State: BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained, Receipt: { Derived: { } receipt } stepReceipt }
                || stepReceipt.ActionKey != key)
                return null;
            try { BootstrapDeclarativeJournal.ValidateReceipt(prior, previous, stepReceipt); }
            catch (DeclarativeBootstrapException) { return null; }

            var historic = receipt.Outputs.Where(IsDiscoveryHistory)
                .Concat(priorPack.Upgrade?.RetainedDerivedEffects?.SingleOrDefault(item => item.ActionId == previous.Id)?.DiscoveryHistory ?? []).ToArray();
            var outputs = receipt.Outputs.Where(output => !IsDiscoveryHistory(output)).ToArray();
            if (activeVariant is not null && BootstrapPackStoreProducerBinding.IsBinding(action))
            {
                var declaration = new ScopedResourceAddress(owner, action.Resource!.Value.Namespace, action.Resource.Value.Kind, action.Resource.Value.Name);
                var change = activeVariant.ApprovedPlan.Actions.SingleOrDefault(item => item.PackVariant?.StoreProducer?.Declaration == declaration);
                if (change?.PackVariant?.StoreProducer is { } binding)
                {
                    if (outputs is not [var priorOutput] || priorOutput.Address != binding.Ledger.Address
                        || priorOutput.Revision != binding.Ledger.Revision || receipt.OperationUid != binding.BindingUid
                        || activeVariant.Steps.SingleOrDefault(step => step.Id == change.Id) is not
                            { Key: var variantKey, State: BootstrapDeclarativeStepState.Committed, Receipt: { VariantStoreProducer: { } selected } variantReceipt }
                        || variantReceipt.ActionKey != variantKey)
                        return null;
                    try { BootstrapDeclarativeJournal.ValidateReceipt(activeVariant, change, variantReceipt); }
                    catch (DeclarativeBootstrapException) { return null; }
                    outputs = [new(selected.Address, selected.Revision)];
                }
            }
            foreach (var output in outputs.Concat(historic))
                if (!await MatchesCurrentDerivedRevisionAsync(output, cancellationToken)) return null;
            evidence.Add(new(action.Id, outputs, historic));
        }
        return evidence;
    }

    private async Task<bool> MatchesCurrentDerivedRevisionAsync(BootstrapDerivedNativeRevision output, CancellationToken cancellationToken)
    {
        var current = await upgradeResources!.GetExactAsync<UpgradeDefinition>(output.Address, cancellationToken);
        // The family handler proves the publication version. Its exact ETag also fences the content at activation.
        return current is not null && current.Value.ScopeRef == output.Address.ScopeRef && current.Value.Address == output.Address.Address
            && current.Value.Uid == output.Revision.Uid && current.Value.Generation == output.Revision.Generation
            && current.ETag == output.Revision.ETag;
    }

    internal static bool IsDerivedUpgradeAction(BootstrapDeclarativePlanAction action) =>
        action.ExpectedPack is not null && action.Resource is { } resource && BootstrapPackResourceAuthority.RequiresFamilyReceipt(resource.Kind);

    internal static bool MatchesApprovedDerivedOutputs(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action,
        BootstrapDerivedEffectReceipt receipt)
    {
        var expected = UpgradeDerivedEvidence(execution, action);
        return expected is null || receipt.Outputs.Count == expected.Outputs.Count && receipt.Outputs.ToHashSet().SetEquals(expected.Outputs);
    }

    private static BootstrapPackDerivedUpgradeEvidence? UpgradeDerivedEvidence(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action) => action.ExpectedPack is { } pack
        ? execution.ApprovedPlan.PackDeployments?.SingleOrDefault(item => item.Archive == pack.Selection.Archive)
            ?.Upgrade?.RetainedDerivedEffects?.SingleOrDefault(item => item.ActionId == action.Id)
        : null;

    private static IEnumerable<BootstrapDerivedNativeRevision> DeploymentOutputs(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, BootstrapDerivedEffectReceipt receipt) =>
        receipt.Outputs.Concat(UpgradeDerivedEvidence(execution, action)?.DiscoveryHistory ?? []);

    private static bool IsDiscoveryHistory(BootstrapDerivedNativeRevision output) =>
        output.Address.Kind == ConnectedServiceResourceKinds.ConnectedServiceOperationDiscovery;

    private static bool CanCreateDerivedUpgradeEffect(IReadOnlyList<BootstrapDeclarativePlanAction> actions,
        BootstrapDeclarativePlanAction action)
    {
        if (BootstrapPackStoreProducerBinding.IsBinding(action)) return BootstrapPackStoreProducerBinding.StoreAction(actions, action) is not null;
        var nativeRootKind = action.Resource?.Kind switch
        {
            ConnectedServiceResourceKinds.ConnectedServiceOperationDiscovery => ConnectedServiceResourceKinds.ConnectedService,
            DataSourceQueryExposureBootstrapHandler.ResourceKind => DataSourceResourceKinds.DataSource,
            _ => null
        };
        // The command can create or alter its generated outputs only for a native root created in this approval.
        return nativeRootKind is not null && actions.Count(candidate => candidate.Resource?.Kind == nativeRootKind
            && candidate.Kind == BootstrapDeclarativeActionKind.Create && candidate.Owner == action.Owner
            && candidate.ExpectedPack == action.ExpectedPack && action.DependsOn.Contains(candidate.Id, StringComparer.Ordinal)) == 1;
    }
}
