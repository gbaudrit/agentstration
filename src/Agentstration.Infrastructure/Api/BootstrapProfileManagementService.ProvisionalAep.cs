using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    public async Task<BootstrapAepSelectionCatalogue> BrowseAepCatalogueAsync(BootstrapAepCatalogueBrowseRequest request,
        Guid actorPrincipalId, CancellationToken cancellationToken)
    {
        await EnsurePlatformAdministratorAsync(actorPrincipalId, cancellationToken);
        if (aepCatalogues is null || string.IsNullOrWhiteSpace(request.ExtensionId) || request.ExtensionId.Length > 256
            || (request.InstanceId is null) == (request.StageId is null) || request.InstanceId == Guid.Empty || request.StageId == Guid.Empty)
            throw new DeclarativeBootstrapException("bootstrap_aep_catalogue_selection_invalid");
        var context = await ResolveTargetContextAsync(request.Target, actorPrincipalId, cancellationToken);
        var target = context is not null ? ResourceScopeRef.Workspace(context.WorkspaceId)
            : request.Target?.TenantId is { } tenant ? ResourceScopeRef.Tenant(tenant) : ResourceScopeRef.Instance;
        using var operationScope = PushStagedActorScope(target, actorPrincipalId, context);
        context ??= new(actorPrincipalId, target.Kind == ResourceScopeKind.Tenant ? target.TargetId!.Value : Guid.Empty, Guid.Empty);
        try
        {
            return await aepCatalogues.BrowseSelectionAsync(request, target, context, cancellationToken);
        }
        catch (AepEnrollmentException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
        catch (Agentstration.Aep.Client.AepProtocolException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
    }

    public async Task<bool> CancelAepCatalogueAsync(BootstrapAepCatalogueCancellation request, Guid actorPrincipalId,
        CancellationToken cancellationToken)
    {
        await EnsurePlatformAdministratorAsync(actorPrincipalId, cancellationToken);
        if (provisionalEnrollments is null || request.Stage is null || request.Stage.StageId == Guid.Empty)
            throw new DeclarativeBootstrapException("bootstrap_aep_catalogue_selection_invalid");
        var context = await ReadAepStageContextAsync(request.Stage, request.Target, actorPrincipalId, cancellationToken);
        using var operationScope = PushStagedActorScope(request.Stage.TargetScope, actorPrincipalId, context);
        try { return await provisionalEnrollments.CancelProvisionalAsync(context, request.Stage, cancellationToken); }
        catch (AepEnrollmentException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
    }

    public async Task<BootstrapProfileSummary> GetAepProfileAsync(BootstrapAepProfilePreviewRequest request, Guid actorPrincipalId,
        CancellationToken cancellationToken)
    {
        await EnsurePlatformAdministratorAsync(actorPrincipalId, cancellationToken);
        var target = request.Target?.WorkspaceId is { } workspace && workspace != Guid.Empty ? ResourceScopeRef.Workspace(workspace)
            : request.Target?.TenantId is { } tenant && tenant != Guid.Empty ? ResourceScopeRef.Tenant(tenant) : ResourceScopeRef.Instance;
        var actorContext = await ResolveTargetContextAsync(request.Target, actorPrincipalId, cancellationToken);
        using var operationScope = PushStagedActorScope(target, actorPrincipalId, actorContext);
        try
        {
            return await bootstrap.ReadAepProfileSummaryAsync(request, target, cancellationToken);
        }
        catch (AepEnrollmentException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
        catch (Agentstration.Aep.Client.AepProtocolException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
    }

    private IDisposable PushStagedActorScope(ResourceScopeRef scope, Guid actor, RequestContext? context) => scope.Kind switch
    {
        ResourceScopeKind.Instance => scopes.PushInstance(new(actor, Guid.Empty, Guid.Empty)),
        ResourceScopeKind.Tenant => scopes.PushTenant(actor, scope.TargetId!.Value),
        ResourceScopeKind.Workspace when context is not null && context.WorkspaceId == scope.TargetId => scopes.Push(context),
        _ => throw new BootstrapApprovedPreflightException("bootstrap_provisional_aep_scope_unavailable")
    };

    private async Task<BootstrapDeclarativeEffectReceipt> ExecuteApprovedAepEnrollmentAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action,
        string key, Guid actor, CancellationToken cancellationToken)
    {
        if (provisionalEnrollments is null || aepCatalogues is null || application.Definition.Selection is not { } selection
            || action.ProvisionalCatalogues is not { Count: > 0 } pins || action.Owner != pins[0].Installation.TargetScope)
            throw new BootstrapApprovedPreflightException("bootstrap_provisional_aep_unavailable");

        try
        {
            if (execution.Steps.Any(step => step.Receipt?.AepEnrollment is { Plan: null }))
                throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale");
            var confirmed = BootstrapProvisionalAepPlan.ConfirmedInstallations(execution);
            if (selection.Composition is not { } composition)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable");
            var preview = await PreviewAsync(selection with { Composition = BootstrapProvisionalAepPlan.Bind(composition, confirmed) }, actor, cancellationToken);
            if (preview.DeclarativePlan is not { CanApprove: true } current || !MatchesAepPreflight(execution.ApprovedPlan, current, confirmed))
                throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale");
        }
        catch (Exception exception) when (exception is DeclarativeBootstrapException or AepEnrollmentException)
        {
            throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale", exception);
        }

        var staged = pins[0].Installation;
        var context = await ReadAepStageContextAsync(staged, selection.Target, actor, cancellationToken);
        using (PushStagedActorScope(staged.TargetScope, actor, context))
        {
            foreach (var pin in pins)
                await aepCatalogues.VerifyProvisionalAsync(context, BootstrapAepCompositionReader.Select(pin), cancellationToken);
            await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
            var finalized = await provisionalEnrollments.FinalizeApprovedAsync(context, staged, cancellationToken);
            if (finalized.InstanceId != staged.RequestId || finalized.TargetScope != staged.TargetScope
                || finalized.ExtensionId != staged.ExtensionId || finalized.ExtensionVersion != staged.ExtensionVersion)
                throw new InvalidOperationException("The enrolled installation does not match the approved staged identity.");
        }

        return await ObserveApprovedAepEnrollmentAsync(application, execution, action, key, actor, cancellationToken)
            ?? throw new InvalidOperationException("The approved enrollment has no exact native confirmation.");
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ObserveApprovedAepEnrollmentAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action, string key, Guid actor, CancellationToken cancellationToken)
    {
        if (aepCatalogues is null || application.Definition.Selection is not { Composition: { } composition } selection
            || action.ProvisionalCatalogues is not { Count: > 0 } pins)
            return null;

        var staged = pins[0].Installation;
        BootstrapAepInstallationPin installed;
        try
        {
            var context = await ReadAepStageContextAsync(staged, selection.Target, actor, cancellationToken);
            using var actorScope = PushStagedActorScope(staged.TargetScope, actor, context);
            var current = await aepCatalogues.BrowseAsync(new BootstrapExtensionSelector { Id = staged.ExtensionId, InstanceId = staged.RequestId },
                staged.TargetScope, cancellationToken);
            if (current is null || current.Installation.ConsumerScope != staged.TargetScope) return null;
            var exact = current.Installation;
            installed = new(exact.ExtensionId, exact.ExtensionVersion, exact.InstanceId,
                new(exact.RegistrationUid, exact.RegistrationGeneration, exact.RegistrationETag),
                new(exact.EnrollmentUid, exact.EnrollmentGeneration, exact.EnrollmentETag));
            if (!BootstrapProvisionalAepPlan.MatchesInstallation(staged, installed)) return null;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or ResourceConcurrencyException)) { return null; }

        var confirmed = new Dictionary<Guid, BootstrapAepInstallationPin>(BootstrapProvisionalAepPlan.ConfirmedInstallations(execution))
        { [staged.StageId] = installed };
        var bound = BootstrapProvisionalAepPlan.Bind(composition, confirmed);
        BootstrapDeclarativePlan? nativePlan = null;
        if (!execution.CancellationRequested)
        {
            try
            {
                var preview = await PreviewAsync(selection with { Composition = bound }, actor, cancellationToken);
                if (preview.DeclarativePlan is { } candidate
                    && BootstrapProvisionalAepPlan.Equivalent(execution.ApprovedPlan, candidate, confirmed))
                    nativePlan = candidate;
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or ResourceConcurrencyException))
            {
                // A proven enrollment is retained even when the approved business effects cannot be resolved.
            }
        }

        return new(key, null, null) { AepEnrollment = new(installed, bound, nativePlan) };
    }

    private async Task CancelUnstartedAepEnrollmentAsync(BootstrapApplicationResource application, Guid actor, CancellationToken cancellationToken)
    {
        if (provisionalEnrollments is null || application.Definition.DeclarativeExecution is not { } execution)
            return;

        var cancelled = execution.Steps.Where(step => step.State == BootstrapDeclarativeStepState.Cancelled)
            .Select(step => step.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var enrollment in execution.ApprovedPlan.Actions.Where(action => action.ProvisionalCatalogues is { Count: > 0 } && cancelled.Contains(action.Id)))
        {
            var staged = enrollment.ProvisionalCatalogues![0].Installation;
            var context = await ReadAepStageContextAsync(staged, application.Definition.Selection?.Target, actor, cancellationToken);
            using var stageScope = PushStagedActorScope(staged.TargetScope, actor, context);
            _ = await provisionalEnrollments.CancelProvisionalAsync(context, staged, cancellationToken);
        }
    }

    private async Task<RequestContext> ReadAepStageContextAsync(AepProvisionalInstallationPin staged, BootstrapApplicationTarget? target,
        Guid actor, CancellationToken cancellationToken)
    {
        if (staged.TargetScope.Kind == ResourceScopeKind.Workspace)
            return await ResolveTargetContextAsync(target, actor, cancellationToken)
                ?? throw new BootstrapApprovedPreflightException("bootstrap_provisional_aep_scope_unavailable");
        return new(actor, staged.TargetScope.Kind == ResourceScopeKind.Tenant ? staged.TargetScope.TargetId!.Value : Guid.Empty, Guid.Empty);
    }

    private static (BootstrapProfileSelection Selection, BootstrapDeclarativeExecution Execution, BootstrapDeclarativePlanAction Action)
        ReadAepExecutionSelection(BootstrapProfileSelection selection, BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action)
    {
        if (execution.ApprovedPlan.Actions.All(item => item.ProvisionalCatalogues is null)) return (selection, execution, action);
        var binding = execution.Steps.LastOrDefault(step => step.Receipt?.AepEnrollment is not null)?.Receipt?.AepEnrollment;
        if (binding is not { Plan: { } plan } || plan.Actions.Any(item => item.ProvisionalCatalogues is not null)
            || plan.Actions.SingleOrDefault(item => item.Id == action.Id) is not { } mapped)
            throw new BootstrapApprovedPreflightException("bootstrap_plan_approval_stale");
        return (selection with { Composition = binding.Composition }, execution with { ApprovedPlan = plan }, mapped);
    }

    private static bool MatchesAepPreflight(BootstrapDeclarativePlan approved, BootstrapDeclarativePlan candidate,
        IReadOnlyDictionary<Guid, BootstrapAepInstallationPin> confirmed) => confirmed.Count == 0
        ? candidate.Fingerprint == (approved.AutomaticAep?.PlanFingerprint ?? approved.Fingerprint)
        : BootstrapProvisionalAepPlan.Equivalent(approved, candidate, confirmed);
}
