using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Components.Pages;

public partial class BootstrapProfiles
{
    private bool CanConfirmPreview => CanApplyLegacyPreview || CanApplyDeclarativePreview;

    private bool CanApplyDeclarativePreview => screen == BootstrapScreen.Preview && !busy && !inputsChanged
        && preview is { CanApply: true } && previewSelection is { } selection
        && (MaintenanceAction != "pack-variant" || selection.DeclarativePlanOptions?.PackVariantSwitch is not null)
        && AuthoritativePlan is { CanApprove: true } plan && preview.Scope == plan.Target.Scope
        && SupportsDeclarativeApproval(plan, selection) && MatchesDeclarativeSelection(plan, selection)
        && MatchesMaintenanceSelection(plan, selection);

    private static bool SupportsDeclarativeApproval(BootstrapDeclarativePlan plan, BootstrapProfileSelection? selection) =>
        plan.Target.Scope == BootstrapProfileScope.Workspace || IsAepSelection(selection) || IsMaintenanceSelection(selection);

    private static bool IsAepSelection(BootstrapProfileSelection? selection) => selection?.Composition is { } composition
        && (composition.Profiles.Any(profile => profile.Aep is not null || profile.ProvisionalAep is not null)
            || composition.UnitRoots.Any(unit => unit.Aep is not null || unit.ProvisionalAep is not null));

    private static bool MatchesDeclarativeSelection(BootstrapDeclarativePlan plan, BootstrapProfileSelection selection)
    {
        if (selection.Composition is { } composition)
        {
            var requestedStages = composition.Profiles.Select(profile => profile.ProvisionalAep?.Catalogue.Installation)
                .Concat(composition.UnitRoots.Select(unit => unit.ProvisionalAep?.Installation))
                .Where(stage => stage is not null).Distinct().ToArray();
            if (requestedStages.Length > 0 && (requestedStages is not [var requested] || AepEnrollmentStage(plan) != requested))
                return false;
        }
        if (plan.Target.Scope == BootstrapProfileScope.Workspace) return MatchesWorkspaceSelection(plan, selection);
        if (plan.Target.PlannedWorkspace is not null || selection.DeclarativePlanOptions is not { PlannedWorkspace: null }
            || plan.Actions.Any(action => action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace))
            return false;
        return plan.Target.Scope switch
        {
            BootstrapProfileScope.Instance => selection.Target is null or { TenantId: null, WorkspaceId: null }
                && plan.Target.ExistingScope == ResourceScopeRef.Instance,
            BootstrapProfileScope.Tenant => selection.Target is { TenantId: { } tenant, WorkspaceId: null }
                && tenant != Guid.Empty && plan.Target.ExistingScope == ResourceScopeRef.Tenant(tenant),
            _ => false
        };
    }

    private static bool MatchesWorkspaceSelection(BootstrapDeclarativePlan plan, BootstrapProfileSelection selection)
    {
        if (plan.Target.PlannedWorkspace is { } future)
            return selection.Target is null && selection.DeclarativePlanOptions?.PlannedWorkspace == future
                && plan.Target.ExistingScope is null
                && plan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace).ToArray() is [var create]
                && create.Owner == ResourceScopeRef.Tenant(future.TenantId);
        return selection.DeclarativePlanOptions?.PlannedWorkspace is null
            && selection.Target?.WorkspaceId is { } workspace && workspace != Guid.Empty
            && plan.Target.ExistingScope == ResourceScopeRef.Workspace(workspace)
            && !plan.Actions.Any(action => action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace);
    }

    private static IReadOnlyList<ResourceLifecycleTarget> DeletionTargets(BootstrapDeclarativePlan plan) =>
        plan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Delete)
            .Select(action => action.Delete?.Target).OfType<ResourceLifecycleTarget>().ToArray();

    private string ApprovalButton(BootstrapDeclarativePlan plan) => DeletionTargets(plan).Count > 0 ? M("ApproveDeletion")
        : IsMaintenanceSelection(previewSelection) ? M("ApproveMaintenance")
        : T(AepEnrollmentStage(plan) is not null ? "ApproveAepEnrollment"
            : plan.Target.Scope != BootstrapProfileScope.Workspace ? "ApproveAepApplication"
            : plan.Target.PlannedWorkspace is null ? "ApproveExistingWorkspace" : "ApproveNewWorkspace");

    private string ApprovalText(BootstrapDeclarativePlan plan) => DeletionTargets(plan) switch
    {
        [var deleted] => M("ApproveDeletionText", deleted.Address, deleted.Uid.ToString("D")),
        { Count: > 1 } deleted => M("ApprovePackDeletionText", deleted.Count, ApprovalTargetLabel(plan.Target)),
        _ => IsMaintenanceSelection(previewSelection) ? M("ApproveMaintenanceText", ApprovalTargetLabel(plan.Target))
            : AepEnrollmentStage(plan) is { } stage ? T("ApproveAepEnrollmentText", stage.ExtensionId, ApprovalTargetLabel(plan.Target))
            : T(plan.Target.PlannedWorkspace is null ? "ApproveExistingWorkspaceText" : "ApproveNewWorkspaceText", ApprovalTargetLabel(plan.Target))
    };

    private string ApprovalTargetLabel(BootstrapDeclarativePlanTarget target)
    {
        if (target.PlannedWorkspace is { } workspace)
        {
            var tenant = view?.Tenants.FirstOrDefault(value => value.Id == workspace.TenantId)?.DisplayName ?? workspace.TenantId.ToString("D");
            return $"{tenant} / {workspace.DisplayName ?? workspace.Name}";
        }
        if (target.Scope == BootstrapProfileScope.Instance) return T("Instance");
        if (target.Scope == BootstrapProfileScope.Tenant)
            return view?.Tenants.FirstOrDefault(value => value.Id == target.ExistingScope?.TargetId)?.DisplayName
                ?? target.ExistingScope?.Value ?? string.Empty;
        var selected = view?.Workspaces.FirstOrDefault(value => value.WorkspaceId == target.ExistingScope?.TargetId);
        return selected is null ? target.ExistingScope?.Value ?? string.Empty : $"{selected.TenantDisplayName} / {selected.WorkspaceDisplayName}";
    }

    private static bool MatchesAcceptedApproval(BootstrapApplicationResource application, BootstrapDeclarativePlan plan) =>
        application.Definition.DeclarativeExecution is { } execution
        && execution.ApprovedPlan.Target == plan.Target
        && execution.ApprovedPlan.Fingerprint == plan.Fingerprint
        && application.Definition.Digest == plan.Fingerprint
        && application.ScopeRef == (plan.Target.PlannedWorkspace is { } future
            ? ResourceScopeRef.Tenant(future.TenantId) : plan.Target.ExistingScope)
        && Guid.TryParseExact(application.Metadata.Name, "N", out var applicationId)
        && applicationId == execution.ApplicationId;

    private static Guid? ConfirmedWorkspaceId(BootstrapApplicationResource application)
    {
        if (application.Definition.DeclarativeExecution is not { ApprovedPlan.Target.PlannedWorkspace: { } planned } execution
            || execution.CreatedWorkspace is not { WorkspaceId: { } workspace } created || workspace == Guid.Empty
            || execution.ReservedWorkspaceUid != workspace || created.TenantId != planned.TenantId)
            return null;

        var create = execution.ApprovedPlan.Actions.SingleOrDefault(action => action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace);
        var step = create is null ? null : execution.Steps.SingleOrDefault(value => value.Id == create.Id);
        return step is { State: BootstrapDeclarativeStepState.Committed, Receipt: { } receipt }
            && receipt.ActionKey == step.Key && receipt.CreatedWorkspace == created && receipt.WorkspaceName == planned.Name
            ? workspace : null;
    }
}
