using Agentstration.Bootstrap.Contracts;
using Agentstration.Web.Console;

namespace Agentstration.Web.Components.Pages;

public partial class BootstrapProfiles
{
    private BootstrapProfileSelection? replacementSelection;
    private Guid? supersedesApplicationId;

    private bool SelectedApplicationNeedsReconciliation =>
        selectedApplication?.Definition.DeclarativeExecution?.Steps.Any(step => step.State == BootstrapDeclarativeStepState.Uncertain) == true;

    private bool CanResumeSelectedApplication =>
        selectedApplication?.Definition is { Status: BootstrapApplicationStatus.Interrupted, CancellationRequested: false, DeclarativeExecution: { } execution }
        && !execution.Steps.Any(step => step.State is BootstrapDeclarativeStepState.AwaitingApproval
            or BootstrapDeclarativeStepState.Failed or BootstrapDeclarativeStepState.Blocked);

    private bool CanReapproveSelectedApplication =>
        selectedApplication?.Definition is
        {
            Status: BootstrapApplicationStatus.Interrupted or BootstrapApplicationStatus.PartiallyApplied or BootstrapApplicationStatus.Failed,
            CancellationRequested: false, Selection: { } selection, DeclarativeExecution: { } execution
        }
        && (selection.Composition is not null || IsMaintenanceSelection(selection))
        && SupportsDeclarativeApproval(execution.ApprovedPlan, selection)
        && !SelectedApplicationNeedsReconciliation
        && execution.Steps.Any(step => step.State is BootstrapDeclarativeStepState.AwaitingApproval
            or BootstrapDeclarativeStepState.Failed or BootstrapDeclarativeStepState.Blocked);

    private bool CanCancelSelectedApplication =>
        selectedApplication?.Definition is { Status: BootstrapApplicationStatus.Running, CancellationRequested: false }
        or { Status: BootstrapApplicationStatus.Interrupted, CancellationRequested: false, DeclarativeExecution: not null };

    private bool AcceptRecoveryObservation(BootstrapApplicationResource previous, BootstrapApplicationResource? observed)
    {
        if (selectedApplication?.Metadata.Name != previous.Metadata.Name) return false;
        if (observed?.Metadata.Name != previous.Metadata.Name
            || previous.Definition.DeclarativeExecution is { } exact
            && (observed.Definition.DeclarativeExecution is not { } current || current.ApplicationId != exact.ApplicationId
                || current.ApprovedPlan.Fingerprint != exact.ApprovedPlan.Fingerprint))
        {
            observationInterrupted = true;
            return false;
        }
        UpdateApplication(observed);
        observationInterrupted = false;
        return true;
    }

    private async Task ReconnectApplicationAsync()
    {
        if (busy || selectedApplication is not { } exact) return;
        busy = true;
        try
        {
            AcceptRecoveryObservation(exact, await Client.GetApplicationAsync(exact.Metadata.Name, lifetime.Token));
        }
        catch (AgentstrationApiException exception) when (exception.StatusCode == System.Net.HttpStatusCode.Forbidden) { Deny(); }
        catch (Exception exception) when (exception is not OperationCanceledException) { observationInterrupted = true; }
        finally { busy = false; }
    }

    private async Task ResumeSelectedApplicationAsync()
    {
        if (busy || !CanResumeSelectedApplication
            || selectedApplication is not { Definition.DeclarativeExecution: { } execution } exact) return;
        busy = true;
        error = null;
        try
        {
            var observed = await Client.ResumeAsync(exact.Metadata.Name, execution.ApprovedPlan.Fingerprint, lifetime.Token);
            if (!AcceptRecoveryObservation(exact, observed) && observed is null) error = T("HistoryUnavailable");
        }
        catch (AgentstrationApiException exception) when (exception.StatusCode == System.Net.HttpStatusCode.Forbidden) { Deny(); }
        catch (Exception exception) when (exception is not OperationCanceledException) { error = ApplicationError(exception.Message); }
        finally { busy = false; }
    }

    private async Task ReviewReplacementAsync()
    {
        if (busy || !CanReapproveSelectedApplication || selectedApplication is not
            { Definition: { Selection: { DeclarativePlanOptions: { } options } selection, DeclarativeExecution: { } execution } } active)
            return;
        if (execution.CreatedWorkspace is { } created)
        {
            if (ConfirmedWorkspaceId(active) != created.WorkspaceId) return;
            selection = selection with { Target = created, DeclarativePlanOptions = options with { PlannedWorkspace = null } };
        }
        if (AepEnrollmentStage(execution.ApprovedPlan) is { } stage)
        {
            var enrollment = execution.ApprovedPlan.Actions.Single(action => action.Kind == BootstrapDeclarativeActionKind.Enroll);
            var step = execution.Steps.SingleOrDefault(value => value.Id == enrollment.Id);
            if (step is { State: BootstrapDeclarativeStepState.Committed })
            {
                if (step.Receipt is not { AepEnrollment: { } receipt } evidence || evidence.ActionKey != step.Key
                    || receipt.Installation.InstanceId != stage.RequestId || receipt.Installation.Enrollment.Uid != stage.EnrollmentUid
                    || receipt.Installation.ExtensionId != stage.ExtensionId || receipt.Installation.ExtensionVersion != stage.ExtensionVersion)
                    return;
                selection = selection with { Composition = receipt.Composition };
            }
        }
        replacementSelection = selection;
        supersedesApplicationId = execution.ApplicationId;
        inputSelections = selection.Inputs ?? [];
        await PreviewAsync();
    }
}
