using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Flows;

public sealed class ScopedFlowPublicationAuthorizer(
    ICurrentRequestContext requestContext, IScopedAuthorizationService authorization) : IFlowPublicationAuthorizer
{
    public static ScopedPermissionDefinition Publish { get; } = new("flow-versions/publish",
        [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace],
        AuthorizationPermissions.ResourcesWrite, AllowLegacyTokenGrant: false);

    public static ScopedPermissionDefinition Activate { get; } = new("flow-versions/set-active",
        [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace],
        AuthorizationPermissions.ResourcesWrite, AllowLegacyTokenGrant: false);

    public async Task EnsureAllowedAsync(ResourceScopeRef ownerScopeRef, bool publish, bool activate, CancellationToken cancellationToken)
    {
        if (requestContext.AccessMode == ControlPlaneAccessMode.System) return;
        var current = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId),
            _ => default
        };
        if (current != ownerScopeRef)
            throw new AuthorizationDeniedException(publish ? Publish.Name : Activate.Name);
        if (publish) await authorization.EnsureAsync(Publish.Name, ownerScopeRef, cancellationToken);
        if (activate) await authorization.EnsureAsync(Activate.Name, ownerScopeRef, cancellationToken);
    }
}
