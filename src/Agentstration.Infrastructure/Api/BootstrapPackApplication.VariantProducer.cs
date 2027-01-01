using Agentstration.Bootstrap.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapPackApplication
{
    internal async Task<IReadOnlyDictionary<ScopedResourceAddress, BootstrapRetainedProjectionFlow>?> ReadUpgradeProjectionFlowsAsync(
        BootstrapPackUpgradeRequest request, ResourceScopeRef workspace, Guid? tenantId, CancellationToken cancellationToken)
    {
        if (workspace.Kind != ResourceScopeKind.Workspace || upgradeResources is null || upgradeFlows is null) return null;
        var deployment = await deployments.GetAsync(workspace, request.PreviousArchive.Identity, cancellationToken);
        if (deployment?.Value.Uid != request.DeploymentUid || deployment.Value.Definition.Active is not { } active
            || !MatchesArchive(active.Release, request.PreviousArchive) || active.DerivedEffectsApplicationId is null)
            return null;
        var execution = await ReadSuccessfulPackExecutionAsync(active.ApplicationId, request.PreviousArchive, workspace, tenantId, cancellationToken);
        if (execution?.ApprovedPlan.PackDeployments is not [{ VariantTransition: not null } approved]
            || approved.Archive != request.PreviousArchive || approved.DeploymentUid != request.DeploymentUid || approved.Variant != active.Variant)
            return null;

        var result = new Dictionary<ScopedResourceAddress, BootstrapRetainedProjectionFlow>();
        foreach (var action in execution.ApprovedPlan.Actions.Where(item => item.PackVariant?.Kind == BootstrapPackVariantEffectKind.RebindProjection))
        {
            var address = action.PackVariant!.Declaration;
            if (address.ScopeRef != workspace || action.ExpectedPack?.Selection.Archive != request.PreviousArchive
                || execution.Steps.SingleOrDefault(step => step.Id == action.Id) is not
                {
                    Key: var key, State: BootstrapDeclarativeStepState.Committed,
                    Receipt: { Address: { } changed, Revision: { } revision, VariantPublication: { } flow } receipt
                }
                || receipt.ActionKey != key || changed != address || flow.Address.ScopeRef != workspace
                || !active.Profiles.SelectMany(item => item.ManagedInventory).Any(item => item.Native.Uid == revision.Uid
                    && item.Native.Generation == revision.Generation && item.Native.ETag == revision.ETag
                    && new ScopedResourceAddress(item.Native.ScopeRef, item.Native.Namespace, item.Native.Kind, item.Native.Name) == address)
                || execution.ApprovedPlan.Actions.SingleOrDefault(item => action.DependsOn.Contains(item.Id)
                    && item.PackVariant?.Kind == BootstrapPackVariantEffectKind.QualifyWorkflow)?.PackVariant?.SourcePublication
                    is not { Revision.Version: { } source } original || original.Address != flow.Address
                || await upgradeResources.GetExactAsync<ProjectionResource>(address, cancellationToken) is not { } native
                || native.Value.Uid != revision.Uid || native.Value.Generation != revision.Generation || native.ETag != revision.ETag
                || native.Value.PackVariantReceipt is not { } proof || proof.ApplicationId != active.ApplicationId
                || proof.ActionKey != receipt.ActionKey || proof.FlowUid != flow.Revision.Uid
                || proof.FlowVersion != flow.Revision.Version || proof.FlowETag != flow.Revision.ETag
                || await upgradeFlows.GetVersionExactAsync(workspace, new(flow.Address.Name, flow.Address.Namespace), proof.FlowVersion, cancellationToken)
                    is not { } selected || selected.ETag != proof.FlowETag || selected.Value.ResourceUid != proof.FlowUid
                || selected.Value.DefinitionHash != proof.FlowDefinitionHash)
                return null;
            BootstrapDeclarativeJournal.ValidateReceipt(execution, action, receipt);
            result.Add(address, new(active.ApplicationId, receipt.ActionKey, source, new(address, revision), flow, proof.FlowDefinitionHash));
        }
        return result;
    }

    internal async Task<bool> MatchesVariantStorePublicationAsync(PackDeploymentActivation active, BootstrapApprovedPackDeployment approval,
        ResourceScopeRef workspace, Guid? tenantId, ScopedResourceAddress declaration, ResourceIdentitySnapshot ledger,
        StoredResource<StoreResource> store, Guid bindingUid, CancellationToken cancellationToken)
    {
        var prior = await ReadSuccessfulPackExecutionAsync(active.DerivedEffectsApplicationId ?? active.ApplicationId,
            approval.Archive, workspace, tenantId, cancellationToken);
        var binding = prior?.ApprovedPlan.Actions.SingleOrDefault(item => item.Resource == declaration.Address
            && item.ExpectedPack?.Selection.Archive == approval.Archive);
        var root = binding is null ? null : BootstrapPackStoreProducerBinding.StoreAction(prior!.ApprovedPlan.Actions, binding);
        if (binding is null || root is not { Kind: BootstrapDeclarativeActionKind.Create }
            || prior!.Steps.SingleOrDefault(step => step.Id == root.Id)?.Receipt?.NativeStateDigest is not { } baseline
            || prior.Steps.SingleOrDefault(step => step.Id == binding.Id) is not
            { State: BootstrapDeclarativeStepState.Committed, Receipt: { Derived: { OperationUid: var uid, Outputs: [var output] } } receipt }
            || uid != bindingUid || output.Address != new ScopedResourceAddress(ledger.ScopeRef, ledger.Namespace, ledger.Kind, ledger.Name) || output.Revision.Uid != ledger.Uid
            || output.Revision.Generation != ledger.Generation || output.Revision.ETag != ledger.ETag)
            return false;
        BootstrapDeclarativeJournal.ValidateReceipt(prior, binding, receipt);
        return BootstrapPackStoreProducerBinding.StateDigest(store.Value with
        { Producers = store.Value.Producers.Where(item => item.Uid != bindingUid).ToArray() }) == baseline;
    }

    private async Task<BootstrapDeclarativeExecution?> ReadSuccessfulPackExecutionAsync(Guid applicationId, PackArchivePin archive,
        ResourceScopeRef workspace, Guid? tenantId, CancellationToken cancellationToken)
    {
        if (upgradeResources is not { } resources) return null;
        var name = applicationId.ToString("N");
        var stored = await resources.GetExactAsync<BootstrapApplicationResource>(
            new(workspace, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, name), cancellationToken);
        if (stored is null && tenantId is { } tenant)
            stored = await resources.GetExactAsync<BootstrapApplicationResource>(
                new(ResourceScopeRef.Tenant(tenant), ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, name), cancellationToken);
        return stored?.Value.Definition is { Status: BootstrapApplicationStatus.Succeeded, DeclarativeExecution: { } execution }
            && execution.ApplicationId == applicationId
            && (execution.ApprovedPlan.Target.ExistingScope ?? (execution.CreatedWorkspace?.WorkspaceId is { } created
                ? ResourceScopeRef.Workspace(created) : null)) == workspace
            && execution.ApprovedPlan.PackDeployments?.Any(item => item.Archive == archive) == true ? execution : null;
    }
}
