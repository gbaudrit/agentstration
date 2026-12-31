using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapCompositionPreview> PreviewAepToolMaterializationAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        if (selection.Target is not null || selection.Composition is not null || selection.Profiles.Count != 0
            || selection.Source is not null || selection.Variant is not null || selection.Applications is { Count: > 0 }
            || selection.Bindings is { Count: > 0 } || selection.Inputs is { Count: > 0 } || selection.ExpectedProfiles is { Count: > 0 })
            throw new DeclarativeBootstrapException("bootstrap_aep_tool_selection_invalid");

        using var system = scopes.PushSystem();
        IReadOnlyList<BootstrapDeclarativePlanAction> actions;
        try
        {
            actions = await (aepTools ?? throw new BootstrapApprovedPreflightException("bootstrap_aep_tool_unavailable"))
                .InspectAsync(options.MaterializeAepTool!, cancellationToken);
        }
        catch (BootstrapApprovedPreflightException exception)
        {
            throw new DeclarativeBootstrapException(exception.Code);
        }
        var target = new BootstrapDeclarativePlanTarget(BootstrapProfileScope.Instance, ResourceScopeRef.Instance, null);
        var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, target, null, [], actions, [], cancellationToken);
        return new([], BootstrapProfileScope.Instance, null, [], plan.Fingerprint, []) { DeclarativePlan = plan };
    }
}
