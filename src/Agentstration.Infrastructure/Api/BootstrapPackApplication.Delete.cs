using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapPackApplication
{
    internal async Task<BootstrapPackDeleteEvidence> ReadPackDeleteEvidenceAsync(BootstrapPackDeleteSelection selection,
        ResourceLifecycleTarget target, BootstrapCompositionDependencyRevision revision, ResourceGovernance governance,
        CancellationToken cancellationToken)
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
        if (supplier.ManagedInventory.SingleOrDefault(receipt => At(receipt.Native)) is not { Native: var managed }
            || managed.Uid != revision.Uid || managed.Generation != revision.Generation || managed.Version != revision.Version
            || managed.ETag != revision.ETag)
            throw new BootstrapApprovedPreflightException("bootstrap_delete_target_changed");
        if (active.Profiles.SelectMany(profile => profile.BorrowedReferences).Any(reference => At(reference.Native))
            || attempt.Effects.Any(effect => effect.Kind == PackDeploymentEffectKind.Borrowed && At(effect.Resource.Native)))
            throw new BootstrapApprovedPreflightException("bootstrap_delete_in_use");

        return new(selection, active.ApplicationId, deployment.ETag);

        bool At(ResourceIdentitySnapshot native) => native.ScopeRef == address.ScopeRef && native.Namespace == address.Namespace
            && native.Kind == address.Kind && native.Name == address.Name;
    }
}
