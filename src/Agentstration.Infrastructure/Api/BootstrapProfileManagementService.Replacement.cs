using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using NativeGraph = Agentstration.ResourceGraph.ResourceGraph;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapCompositionPreview> PreviewReplacementAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        var request = options.Replace!;
        if (request.AepPredecessor is not null)
            return await PreviewAepReplacementAsync(selection, options, request, actor, cancellationToken);
        var target = request.Predecessor;
        if (request.SuccessorPublicationVersion is { } version)
        {
            if (planSchemas is null || planGovernance is null)
                throw new DeclarativeBootstrapException("bootstrap_replacement_publication_unavailable");
            try { SchemaManagementService.ValidatePublicationVersion(version); }
            catch (SchemaValidationException exception) { throw new DeclarativeBootstrapException("bootstrap_replacement_publication_version_invalid", exception); }
        }
        if (target is not { Version: null, Address.Kind: SchemaResourceKinds.Schema }
            || selection.Composition is not { Profiles: [var pin], UnitRoots: [], Selections: null or [], DependencyCandidates: null or [] }
            || pin is not { LocalProfile: { } local, Source: null, Pack: null, Aep: null, ProvisionalAep: null, Variant: null }
            || selection.Profiles is not [] || selection.Source is not null || selection.Variant is not null
            || selection.Bindings is { Count: > 0 } || selection.Applications is { Count: > 0 } || selection.Inputs is { Count: > 0 }
            || selection.ExpectedProfiles is { Count: > 0 })
            throw new DeclarativeBootstrapException("bootstrap_replacement_selection_invalid");
        var owner = UnlistOwner(selection.Target, target);
        if (request.SchemaMigration is { } requestedMigration)
            ValidateSchemaMigrationSelection(requestedMigration, owner, request.SuccessorPublicationVersion);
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
            var publication = request.SuccessorPublicationVersion is { } requestedVersion
                ? SchemaPublicationAction(creation, manifest.Target, requestedVersion)
                : null;
            if (publication is not null
                && await planSchemas!.GetVersionAsync(owner, manifest.Target.Namespace, manifest.Target.Name,
                    publication.SchemaPublication!.Version, cancellationToken) is not null)
                throw new BootstrapApprovedPreflightException("bootstrap_replacement_publication_exists");

            var migrationPreview = request.SchemaMigration is { } migrationRequest
                ? await PreviewSchemaMigrationAsync(target, migrationRequest, resource, publication!.SchemaPublication!, cancellationToken)
                : null;
            var migration = migrationPreview is { Selection.ApplyRebind: true }
                ? await PrepareSchemaMigrationAsync(withdrawal, publication!, migrationPreview, cancellationToken) : null;
            withdrawal = withdrawal with
            {
                DependsOn = [migration?.Id ?? publication?.Id ?? creation.Id],
                Reasons = ["replacement"],
                Unlist = withdrawal.Unlist! with
                {
                    SuccessorActionId = creation.Id,
                    SuccessorPublicationActionId = publication?.Id,
                    SchemaMigration = migrationPreview
                }
            };
            BootstrapDeclarativePlanAction[] actions = publication is null ? [creation, withdrawal]
                : migration is null ? [creation, publication, withdrawal] : [creation, publication, migration, withdrawal];
            var issues = migrationPreview switch
            {
                { Selection.ApplyRebind: false } => [.. creationPlan.Issues, new("bootstrap_replacement_schema_migration_preview_only", withdrawal.Id)],
                { Selection.ApplyRebind: true } when migration is null =>
                    [.. creationPlan.Issues, new("bootstrap_replacement_schema_migration_unverified", withdrawal.Id)],
                _ => creationPlan.Issues
            };
            var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, creationPlan.Target, preview.ActiveVariant,
                creationPlan.Profiles, actions, issues, cancellationToken, creationPlan.NativeEvidenceDigest);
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
            await VerifyReplacementBeforeEffectsAsync(execution, withdrawal, cancellationToken);
        }
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
    }

    private async Task RequireReplacementSuccessorAsync(BootstrapDeclarativeExecution execution, BootstrapUnlistApproval approval,
        CancellationToken cancellationToken)
    {
        if (approval.SuccessorActionId is not { }) return;
        if (approval.AepPredecessor is not null)
        {
            await RequireAepReplacementSuccessorAsync(execution, approval, cancellationToken);
            return;
        }
        var draft = await RequireReplacementDraftAsync(execution, approval, cancellationToken);
        if (approval.SuccessorPublicationActionId is null) return;
        var publication = await RequireReplacementPublicationAsync(execution, approval, draft, cancellationToken);
        if (ReplacementSchemaMigration(execution, approval) is { } migration)
            await RequireCommittedSchemaMigrationAsync(execution, approval, migration, publication, draft, cancellationToken);
    }

    private async Task<BootstrapDeclarativeEffectReceipt> RequireReplacementPublicationAsync(BootstrapDeclarativeExecution execution,
        BootstrapUnlistApproval approval, StoredResource<SchemaResource> draft, CancellationToken cancellationToken)
    {
        var publicationId = approval.SuccessorPublicationActionId;
        var action = execution.ApprovedPlan.Actions.SingleOrDefault(candidate => candidate.Id == publicationId);
        var step = execution.Steps.SingleOrDefault(candidate => candidate.Id == publicationId);
        if (action is null || step is not { State: BootstrapDeclarativeStepState.Committed, Receipt: { } receipt })
            throw new BootstrapApprovedPreflightException("bootstrap_replacement_publication_unconfirmed");

        var current = await ObserveReplacementPublicationAsync(execution, action, draft, step.Key, cancellationToken);
        if (current != receipt)
            throw new BootstrapApprovedPreflightException("bootstrap_replacement_publication_changed");
        return receipt;
    }

    private async Task<StoredResource<SchemaResource>> RequireReplacementDraftAsync(BootstrapDeclarativeExecution execution,
        BootstrapUnlistApproval approval, CancellationToken cancellationToken)
    {
        var successorId = approval.SuccessorActionId;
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

        var draft = await store.GetExactAsync<SchemaResource>(address, cancellationToken);
        if (draft is null || draft.Value.Uid != revision.Uid || draft.Value.Generation != revision.Generation
            || draft.ETag != revision.ETag || draft.Value.Governance != current.Governance)
            throw new BootstrapApprovedPreflightException("bootstrap_replacement_successor_changed");
        return draft;
    }

    private static BootstrapDeclarativePlanAction SchemaPublicationAction(BootstrapDeclarativePlanAction creation,
        ScopedResourceAddress draft, string version)
    {
        var address = new ScopedResourceAddress(draft.ScopeRef, draft.Namespace, SchemaResourceKinds.SchemaVersion,
            SchemaManagementService.VersionResourceName(draft.Name, version));
        return new(NativeGraph.Id(address), BootstrapDeclarativeActionKind.Create, address.Address, address.ScopeRef,
            null, null, ResourceGovernance.User, [creation.Id], ["replacement-publication"])
        { SchemaPublication = new(creation.Id, draft, version) };
    }
}
