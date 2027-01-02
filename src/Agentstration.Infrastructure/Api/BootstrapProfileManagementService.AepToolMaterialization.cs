using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapCompositionPreview> PreviewAepToolMaterializationAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        if (selection.Composition is not null || selection.Profiles.Count != 0
            || selection.Source is not null || selection.Variant is not null || selection.Applications is { Count: > 0 }
            || selection.Bindings is { Count: > 0 } || selection.Inputs is { Count: > 0 } || selection.ExpectedProfiles is { Count: > 0 })
            throw new DeclarativeBootstrapException("bootstrap_aep_tool_selection_invalid");

        var owner = AepToolOwner(selection.Target);
        _ = await ResolveTargetContextAsync(selection.Target, actor, cancellationToken);
        using var system = scopes.PushSystem();
        IReadOnlyList<BootstrapDeclarativePlanAction> actions;
        try
        {
            actions = await (aepTools ?? throw new BootstrapApprovedPreflightException("bootstrap_aep_tool_unavailable"))
                .InspectAsync(options.MaterializeAepTool!, owner, cancellationToken);
        }
        catch (BootstrapApprovedPreflightException exception)
        {
            throw new DeclarativeBootstrapException(exception.Code);
        }
        var target = new BootstrapDeclarativePlanTarget(BootstrapAepToolMaterialization.ProfileScope(owner), owner, null);
        var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, target, null, [], actions, [], cancellationToken);
        return new([], target.Scope, selection.Target, [], plan.Fingerprint, []) { DeclarativePlan = plan };
    }

    private static ResourceScopeRef AepToolOwner(BootstrapApplicationTarget? target) => target switch
    {
        null => ResourceScopeRef.Instance,
        { TenantId: { } tenant, WorkspaceId: { } workspace } when tenant != Guid.Empty && workspace != Guid.Empty =>
            ResourceScopeRef.Workspace(workspace),
        { TenantId: { } tenant, WorkspaceId: null } when tenant != Guid.Empty => ResourceScopeRef.Tenant(tenant),
        _ => throw new DeclarativeBootstrapException("bootstrap_aep_tool_selection_invalid")
    };
}
