using Agentstration.Extensions.Contracts;
using Agentstration.Web.Console;
using Microsoft.JSInterop;

namespace Agentstration.Web.Components.Pages;

public partial class Extensions
{
    private static bool HasLegacyEnrollmentIntent(AepEnrollmentRequestResource enrollment) => enrollment.Definition is
    { TargetScopeRef: not null, ProvisionalStageId: null, ProvisioningState: null, State: not AepEnrollmentState.Unpaired };

    private bool CanStageCatalogue(AepEnrollmentRequestResource enrollment) => CanAdministerEnrollments
        && enrollment.Definition is { State: AepEnrollmentState.Pending, TargetScopeRef: null, ProvisionalStageId: null } definition
        && (definition.EnrollmentMode == AepEnrollmentMode.SharedKeyFile && enrollmentSettings?.SharedKeyFileEnabled == true
            || definition.EnrollmentMode == AepEnrollmentMode.PairingCode && definition.SupportsProvisionalCatalogue && enrollmentSettings?.PairingCodeEnabled == true);

    private async Task StageCatalogueAsync(AepEnrollmentRequestResource enrollment)
    {
        if (pairingBusy || !CanStageCatalogue(enrollment) || EnrollmentScope(enrollment) is not { } target) return;
        var exactContext = CurrentCatalogContext;
        pairingBusy = true;
        error = null;
        try
        {
            var stage = await Client.StageEnrollmentCatalogueAsync(enrollment.Definition.InstanceId, target, cancellation.Token);
            if (disposed || exactContext != CurrentCatalogContext) return;
            if (stage.RequestId != enrollment.Definition.InstanceId || stage.TargetScope != target || stage.Mode != enrollment.Definition.EnrollmentMode)
                throw new AgentstrationApiException(T("Provisioning.StageUnavailable"), Guid.NewGuid().ToString("N"));
            if (stage.Mode == AepEnrollmentMode.PairingCode) await IssuePairingCodeAsync(enrollment);
            await LoadAsync();
        }
        catch (JSException) { if (exactContext == CurrentCatalogContext) clipboardFallback = true; }
        catch (AgentstrationApiException exception) { if (exactContext == CurrentCatalogContext) error = exception; }
        finally { if (exactContext == CurrentCatalogContext) pairingBusy = false; }
    }

    private async Task IssuePairingCodeAsync(AepEnrollmentRequestResource enrollment)
    {
        var pairingUri = enrollment.Definition.PairingUri
            ?? throw new InvalidOperationException("A PairingCode enrollment has no pairing URI.");
        var exactContext = CurrentCatalogContext;
        var result = await Client.RotateEnrollmentCodeAsync(enrollment.Definition.InstanceId, cancellation.Token);
        if (disposed || exactContext != CurrentCatalogContext) return;
        activePairingCode = result.Code;
        activePairingExpiry = result.ExpiresAt;
        activePairingUri = pairingUri;
        activeEnrollmentId = enrollment.Definition.InstanceId;
        var opened = await JavaScript.InvokeAsync<bool>("agentstrationEnrollment.postAndOpen", cancellation.Token, result.Code, pairingUri.AbsoluteUri);
        if (disposed || exactContext != CurrentCatalogContext) return;
        clipboardFallback = !opened;
        if (opened) { activePairingCode = null; activePairingExpiry = null; activePairingUri = null; }
    }
}
