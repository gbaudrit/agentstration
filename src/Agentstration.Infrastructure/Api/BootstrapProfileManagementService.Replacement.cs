using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapCompositionPreview> PreviewReplacementAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        var target = options.Replace!.Predecessor;
        if (target is not { Version: null, Address.Kind: SchemaResourceKinds.Schema }
            || selection.Composition is not { Profiles: [var pin], UnitRoots: [], Selections: null or [], DependencyCandidates: null or [] }
            || pin is not { LocalProfile: { } local, Source: null, Pack: null, Aep: null, ProvisionalAep: null, Variant: null }
            || selection.Profiles is not [] || selection.Source is not null || selection.Variant is not null
            || selection.Bindings is { Count: > 0 } || selection.Applications is { Count: > 0 } || selection.Inputs is { Count: > 0 }
            || selection.ExpectedProfiles is { Count: > 0 })
            throw new DeclarativeBootstrapException("bootstrap_replacement_selection_invalid");
        var owner = UnlistOwner(selection.Target, target);
        var profile = await catalog.LoadPinnedAsync(local, long.MaxValue, cancellationToken);
        if (pin.Version != profile.Summary.Version || pin.Digest != profile.Summary.Digest)
            throw new DeclarativeBootstrapException(DeclarativeBootstrapService.ProfileRevisionChanged);
        if (profile.Summary is not { UnitRoots: null or [], Bindings: [], Infrastructure: null }
            || profile.Resources is not [{ Resource: { Kind: SchemaResourceKinds.Schema } resource }]
            || resource.Definition.TryGetProperty("publishVersion", out _))
            throw new DeclarativeBootstrapException("bootstrap_replacement_successor_invalid");

        var creationOptions = options with { Replace = null };
        var preview = await PreviewDeclarativePlanAsync(selection with { DeclarativePlanOptions = creationOptions }, creationOptions, actor, cancellationToken);
        var creationPlan = preview.DeclarativePlan!;
        if (creationPlan is not
            {
                Actions: [
                {
                    Kind: BootstrapDeclarativeActionKind.Create, Manifest: { } manifest,
                    Deferred: false, DependsOn: [], ExpectedPack: null
                } creation]
            }
            || creation.ExpectedGovernance != ResourceGovernance.User || creationPlan.Target.ExistingScope != owner
            || manifest.Target.ScopeRef != owner || manifest.Target.Kind != SchemaResourceKinds.Schema || manifest.Target == target.Address
            || preview.Inputs.Count != 0 || !preview.CanApply)
            throw new DeclarativeBootstrapException("bootstrap_replacement_successor_invalid");
        try
        {
            using var actorScope = PushStagedActorScope(owner, actor, await ResolveTargetContextAsync(selection.Target, actor, cancellationToken));
            var withdrawal = await ReadUnlistPlanActionAsync(target, cancellationToken);
            if (withdrawal.ExpectedGovernance?.Origin.Kind != ResourceOriginKind.User)
                throw new BootstrapApprovedPreflightException("bootstrap_unlist_authority_required");
            withdrawal = withdrawal with
            {
                DependsOn = [creation.Id],
                Reasons = ["replacement"],
                Unlist = withdrawal.Unlist! with { SuccessorActionId = creation.Id }
            };
            var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, creationPlan.Target, preview.ActiveVariant,
                creationPlan.Profiles, [creation, withdrawal], creationPlan.Issues, cancellationToken, creationPlan.NativeEvidenceDigest);
            return preview with { Digest = plan.Fingerprint, DeclarativePlan = plan };
        }
        catch (BootstrapApprovedPreflightException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
    }

    private async Task RequireCreationFenceAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecution execution,
        BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction creation, Guid actor, CancellationToken cancellationToken)
    {
        if (execution.ApprovedPlan.Actions.SingleOrDefault(action => action.Unlist?.SuccessorActionId == creation.Id) is
            { Unlist: { } approval } withdrawal)
        {
            using var actorScope = PushStagedActorScope(approval.Target.Address.ScopeRef, actor,
                await ResolveTargetContextAsync(application.Definition.Selection?.Target, actor, cancellationToken));
            await VerifyUnlistPreflightAsync(withdrawal, cancellationToken);
        }
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
    }

    private async Task RequireReplacementSuccessorAsync(BootstrapDeclarativeExecution execution, BootstrapUnlistApproval approval,
        CancellationToken cancellationToken)
    {
        if (approval.SuccessorActionId is not { } successorId) return;
        var creation = execution.ApprovedPlan.Actions.SingleOrDefault(action => action.Id == successorId);
        var step = execution.Steps.SingleOrDefault(candidate => candidate.Id == successorId);
        if (creation is not { Kind: BootstrapDeclarativeActionKind.Create, Manifest: { } manifest }
            || step is not { State: BootstrapDeclarativeStepState.Committed, Receipt: { Address: { } address, Revision: { Generation: 1, Version: null } revision } }
            || address != manifest.Target || address == approval.Target.Address || revision.Uid == approval.Target.Uid
            || execution.ApprovedPlan.Profiles is not [var profile])
            throw new BootstrapApprovedPreflightException("bootstrap_replacement_successor_unconfirmed");

        var current = await ReadUnlistTargetAsync(new ResourceLifecycleTarget(revision.Uid, address), cancellationToken);
        if (current.Revision != revision || !current.State.IsListed || current.Governance.Origin.Kind != ResourceOriginKind.User
            || current.Governance.AppliedBy is not { } applied || applied.ApplicationId != execution.ApplicationId
            || applied.TargetScope != address.ScopeRef || applied.ProfileId != BootstrapVersionHistory.DeclarativeProfileId(profile))
            throw new BootstrapApprovedPreflightException("bootstrap_replacement_successor_changed");
    }
}
