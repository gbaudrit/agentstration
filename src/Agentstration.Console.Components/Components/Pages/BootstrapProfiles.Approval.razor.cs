using Agentstration.Bootstrap.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Components.Pages;

public partial class BootstrapProfiles
{
    private bool CanConfirmPreview => CanApplyLegacyPreview || CanApplyWorkspacePreview;

    private bool CanApplyWorkspacePreview => screen == BootstrapScreen.Preview && !busy && !inputsChanged
        && preview is { CanApply: true, Scope: BootstrapProfileScope.Workspace }
        && previewSelection is { } selection
        && AuthoritativePlan is { CanApprove: true, Target.Scope: BootstrapProfileScope.Workspace } plan
        && MatchesWorkspaceSelection(plan, selection);

    private bool MatchesWorkspaceSelection(BootstrapDeclarativePlan plan, BootstrapProfileSelection selection)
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

    private string WorkspaceApprovalButton(BootstrapDeclarativePlan plan) =>
        T(plan.Target.PlannedWorkspace is null ? "ApproveExistingWorkspace" : "ApproveNewWorkspace");

    private string ApprovalTargetLabel(BootstrapDeclarativePlanTarget target)
    {
        if (target.PlannedWorkspace is { } workspace)
        {
            var tenant = view?.Tenants.FirstOrDefault(value => value.Id == workspace.TenantId)?.DisplayName ?? workspace.TenantId.ToString("D");
            return $"{tenant} / {workspace.DisplayName ?? workspace.Name}";
        }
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
