using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapDeclarativeEffectReceipt> ExecuteReplacementPublicationAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action,
        string key, Guid actor, CancellationToken cancellationToken)
    {
        if (planSchemas is null || planGovernance is null || action.SchemaPublication is not { } publication)
            throw new BootstrapApprovedPreflightException("bootstrap_replacement_publication_unavailable");
        var withdrawal = ReplacementWithdrawal(execution, action);
        var address = ExactAddress(execution, action);
        using var actorScope = PushStagedActorScope(address.ScopeRef, actor,
            await ResolveTargetContextAsync(application.Definition.Selection?.Target, actor, cancellationToken));
        await VerifyReplacementBeforeEffectsAsync(execution, withdrawal, cancellationToken);
        var draft = await RequireReplacementDraftAsync(execution, withdrawal.Unlist!, cancellationToken);
        using var authority = planGovernance.PushBootstrap(ReplacementPublicationProvenance(execution, action, address.ScopeRef),
            (kind, ns, name, _) => kind == address.Kind && ns == address.Namespace && name == address.Name, (_, _, _, _, _) => { });
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
        try
        {
            _ = await planSchemas.PublishApprovedAsync(address.ScopeRef, publication.Draft.Namespace, publication.Draft.Name,
                publication.Version, draft.Value.Uid, draft.Value.Generation, draft.ETag, cancellationToken);
        }
        catch (SchemaValidationException exception)
        {
            throw new BootstrapApprovedPreflightException(exception.Code == "schema_version_immutable"
                ? "bootstrap_replacement_publication_exists" : "bootstrap_replacement_publication_unavailable", exception);
        }
        return await ObserveReplacementPublicationAsync(execution, action, draft, key, cancellationToken)
            ?? throw new ResourceConcurrencyException("The approved Schema publication has no matching native receipt.");
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ReconcileReplacementPublicationAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action, string key, Guid actor, CancellationToken cancellationToken)
    {
        try
        {
            var withdrawal = ReplacementWithdrawal(execution, action);
            var address = ExactAddress(execution, action);
            using var actorScope = PushStagedActorScope(address.ScopeRef, actor,
                await ResolveTargetContextAsync(application.Definition.Selection?.Target, actor, cancellationToken));
            var draft = await RequireReplacementDraftAsync(execution, withdrawal.Unlist!, cancellationToken);
            return await ObserveReplacementPublicationAsync(execution, action, draft, key, cancellationToken);
        }
        catch (Exception exception) when (exception is BootstrapApprovedPreflightException or DeclarativeBootstrapException or ResourceScopeAccessDeniedException)
        { return null; }
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ObserveReplacementPublicationAsync(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, StoredResource<SchemaResource> draft, string key, CancellationToken cancellationToken)
    {
        if (action.SchemaPublication is not { } approval || lifecycleState is null)
            return null;
        var address = ExactAddress(execution, action);
        var published = await store.GetExactAsync<SchemaVersionResource>(address, cancellationToken);
        if (published is null || published.Value.Uid == Guid.Empty || published.Value.Version != approval.Version
            || published.Value.SchemaUid != draft.Value.Uid || published.Value.SchemaGeneration != draft.Value.Generation
            || published.Value.SchemaName != approval.Draft.Name || published.Value.SchemaNamespace != approval.Draft.Namespace
            || published.Value.DefinitionHash != SchemaManagementService.DefinitionHash(draft.Value)
            || published.Value.Governance.Origin.Kind != ResourceOriginKind.User || published.Value.Governance.IsManaged
            || published.Value.Governance.AppliedBy != ReplacementPublicationProvenance(execution, action, address.ScopeRef))
            return null;

        var target = new ResourceLifecycleTarget(published.Value.Uid, address, published.Value.Version);
        if ((await lifecycleState.GetAsync(target, cancellationToken))?.State.IsListed == false)
            return null;
        return new(key, address, new(published.Value.Uid, published.Value.Generation, published.ETag, published.Value.Version));
    }

    private static BootstrapDeclarativePlanAction ReplacementWithdrawal(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action) =>
        execution.ApprovedPlan.Actions.SingleOrDefault(candidate => candidate.Kind == BootstrapDeclarativeActionKind.Unlist
            && candidate.Unlist?.SuccessorPublicationActionId == action.Id)
        ?? throw new BootstrapApprovedPreflightException("bootstrap_replacement_publication_unavailable");

    private static ResourceBootstrapApplication ReplacementPublicationProvenance(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, ResourceScopeRef owner)
    {
        var profile = execution.ApprovedPlan.Profiles.Single();
        return new(BootstrapVersionHistory.DeclarativeProfileId(profile), profile.Profile, profile.Version,
            execution.ApplicationId, owner, action.Id);
    }
}
