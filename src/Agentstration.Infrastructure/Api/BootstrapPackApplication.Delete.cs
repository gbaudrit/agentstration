using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapPackApplication
{
    internal bool SupportsDefinitionRemoval => deployments.SupportsDefinitionRemoval;

    internal Task<PackDefinitionRemovalImpact> ReadDefinitionRemovalImpactAsync(ResourceIdentitySnapshot target, CancellationToken cancellationToken) =>
        deployments.ReadDefinitionRemovalImpactAsync(target, cancellationToken);

    internal async Task<BootstrapPackDeleteEvidence> ReadPackDeleteEvidenceAsync(BootstrapPackDeleteSelection selection,
        ResourceLifecycleTarget target, BootstrapCompositionDependencyRevision revision, ResourceGovernance governance,
        CancellationToken cancellationToken, PackDefinitionRemovalReceipt? proposed = null)
    {
        var address = target.Address;
        var deployment = await deployments.GetAsync(address.ScopeRef, selection.Identity, cancellationToken);
        if (deployment?.Value is not { } native || native.Uid != selection.DeploymentUid || native.Definition.Active is not { } active
            || active.Profiles.SingleOrDefault(profile => profile.Deployment.Uid == selection.ProfileDeploymentUid) is not { } supplier
            || !MatchesOwner(selection.Identity, active.Release.Version, selection.DeploymentUid, supplier.Deployment.Uid,
                address.ScopeRef, governance))
            throw new BootstrapApprovedPreflightException("bootstrap_delete_authority_required");
        var attempt = native.Definition.LatestAttempt;
        if (attempt.Status == PackDeploymentAttemptStatus.Running)
            throw new BootstrapApprovedPreflightException("pack_deployment_attempt_in_progress");
        if (proposed is not null && !proposed.MatchesDeploymentRevision(deployment))
            throw new BootstrapApprovedPreflightException("bootstrap_delete_target_changed");
        if (supplier.ManagedInventory.SingleOrDefault(receipt => At(receipt.Native)) is not { Native: var managed }
            || managed.Uid != revision.Uid || managed.Generation != revision.Generation || managed.Version != revision.Version
            || managed.ETag != revision.ETag)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_target_changed");
        if (native.Definition.Borrows(address) || address.Kind is (ToolResourceKinds.ToolCategory or SchemaResourceKinds.Schema
                or StorageResourceKinds.Storage or StoreProfileKinds.Definition) && SupportsDefinitionRemoval
            && await deployments.IsBorrowedAsync(address, cancellationToken))
            throw new BootstrapApprovedPreflightException("bootstrap_delete_in_use");

        return new(selection, active.ApplicationId, proposed?.DeploymentETag ?? deployment.ETag);

        bool At(ResourceIdentitySnapshot native) => native.ScopeRef == address.ScopeRef && native.Namespace == address.Namespace
            && native.Kind == address.Kind && native.Name == address.Name;
    }

    internal async Task RemoveDefinitionAsync(BootstrapPackDeleteEvidence approval, PackDefinitionRemovalReceipt receipt,
        ResourceGovernance expectedGovernance, CancellationToken cancellationToken)
    {
        try { await deployments.RemoveDefinitionAsync(approval.Selection.Identity, receipt, expectedGovernance, cancellationToken); }
        catch (PackValidationException exception) { throw new BootstrapApprovedPreflightException(exception.Code, exception); }
        catch (PackDefinitionInUseException exception) { throw new BootstrapApprovedPreflightException("bootstrap_delete_in_use", exception); }
    }

    internal async Task<bool> HasDefinitionRemovalAsync(BootstrapPackDeleteEvidence approval, PackDefinitionRemovalReceipt receipt,
        CancellationToken cancellationToken)
    {
        var stored = await deployments.GetAsync(receipt.Native.ScopeRef, approval.Selection.Identity, cancellationToken);
        return stored?.Value is { } recorded && recorded.Uid == receipt.DeploymentUid
            && recorded.Definition.GetRemovalReceipts().Any(recordedReceipt => recordedReceipt.MatchesApproval(receipt));
    }
}
