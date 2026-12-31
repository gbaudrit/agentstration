using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Components.Pages;

public partial class BootstrapProfiles
{
    [SupplyParameterFromQuery(Name = "aepSelection")] public Guid? AepSelectionId { get; set; }

    private BootstrapAepSelectionHandoff.Entry? aepSelection;
    private BootstrapAepSelectionHandoff? AepHandoff => Services.GetService<BootstrapAepSelectionHandoff>();

    private void ReadAepHandoff()
    {
        if (AepSelectionId is not { } id)
        {
            if (aepSelection is not null)
            {
                aepSelection = null;
                preview = null;
                previewSelection = null;
                confirmApply = false;
            }
            return;
        }
        if (id == aepSelection?.Id) return;
        if (AepHandoff?.Find(id) is not { } entry || Stage != "preview" || MaintenanceMode || PackProfileLink is not null || sourceSelection is not null)
        {
            aepSelection = null;
            preview = null;
            previewSelection = null;
            confirmApply = false;
            error = T("AepSelectionUnavailable");
            return;
        }
        aepSelection = entry;
        previewSelection = entry.Selection.Selection;
        preview = entry.Selection.Preview;
        inputSelections = previewSelection.Inputs ?? [];
        inputsChanged = false;
        requestId = Guid.NewGuid();
    }

    private async Task ReturnToAepSelectionAsync()
    {
        if (aepSelection is not { } entry || busy) return;
        if (AepEnrollmentStage(entry.Selection.Preview.DeclarativePlan) is { } stage)
        {
            busy = true;
            try
            {
                if (!await Client.CancelAepCatalogueAsync(new(entry.Selection.Selection.Target, stage), lifetime.Token))
                {
                    error = T("AepStageCancellationUnavailable");
                    return;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                error = ApplicationError(exception.Message);
                return;
            }
            finally { busy = false; }
        }
        ClearAepHandoff();
        Navigation.NavigateTo(entry.ReturnHref, replace: true);
    }

    private void ClearAepHandoff()
    {
        if (aepSelection is not { } entry) return;
        AepHandoff?.Forget(entry.Id);
        aepSelection = null;
    }

    private static AepProvisionalInstallationPin? AepEnrollmentStage(BootstrapDeclarativePlan? plan)
    {
        if (plan?.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Enroll).ToArray() is not [var enroll]
            || enroll.ProvisionalCatalogues is not { Count: > 0 } catalogues)
            return null;
        var stage = catalogues[0].Installation;
        return enroll.Owner == stage.TargetScope && catalogues.All(release => release.Installation == stage) ? stage : null;
    }
}
