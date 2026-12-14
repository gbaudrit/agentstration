using Agentstration.Identity.Contracts;
using Microsoft.AspNetCore.Authorization;

namespace Agentstration.Web.Security;

public sealed record WorkspacePermissionRequirement(string Permission, bool AllowsInstanceContext = false) : IAuthorizationRequirement;

public sealed record PlatformAdministratorRequirement : IAuthorizationRequirement;
public sealed record InteractiveUserRequirement : IAuthorizationRequirement;
public sealed record ScopedOperationRequirement : IAuthorizationRequirement;

/// <summary>Requires a trusted caller context before a family service checks its specific action and target.</summary>
public sealed class ScopedOperationHandler(ICurrentRequestContext requestContext, IHttpContextAccessor httpContextAccessor)
    : AuthorizationHandler<ScopedOperationRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ScopedOperationRequirement requirement)
    {
        var feature = httpContextAccessor.HttpContext?.Features.Get<ResolvedPrincipalFeature>();
        if (feature is not null && requestContext.ActorPrincipalId == feature.PrincipalId
            && requestContext.AccessMode is ControlPlaneAccessMode.Workspace or ControlPlaneAccessMode.Tenant
                or ControlPlaneAccessMode.TenantAdministration or ControlPlaneAccessMode.Instance)
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

public sealed class InteractiveUserHandler : AuthorizationHandler<InteractiveUserRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, InteractiveUserRequirement requirement)
    {
        if (!context.User.HasClaim(claim => claim.Type == PersonalAccessTokenClaimTypes.TokenId))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

public sealed class PlatformAdministratorHandler(
    IPlatformAuthorizationService authorization,
    IHttpContextAccessor httpContextAccessor) : AuthorizationHandler<PlatformAdministratorRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, PlatformAdministratorRequirement requirement)
    {
        var feature = httpContextAccessor.HttpContext?.Features.Get<ResolvedPrincipalFeature>();
        if (!context.User.HasClaim(claim => claim.Type == PersonalAccessTokenClaimTypes.TokenId)
            && feature is not null && await authorization.IsPlatformAdministratorAsync(
                feature.PrincipalId,
                httpContextAccessor.HttpContext!.RequestAborted))
            context.Succeed(requirement);
    }
}

public sealed class WorkspacePermissionHandler(
    ICurrentRequestContext requestContext,
    Agentstration.Identity.Contracts.IAuthorizationService permissions,
    IPlatformAuthorizationService platformAuthorization,
    IHttpContextAccessor httpContextAccessor)
    : AuthorizationHandler<WorkspacePermissionRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        WorkspacePermissionRequirement requirement)
    {
        if (context.Resource is Workspace) return;
        var feature = httpContextAccessor.HttpContext?.Features.Get<ResolvedPrincipalFeature>();
        if (feature is null) return;
        // Logical Instance and Tenant PATs only exercise action-specific policies.
        if (requestContext.CredentialRestriction is { Scope.Kind: not Agentstration.Resources.ResourceScopeKind.Workspace }) return;
        if (requestContext.AccessMode == ControlPlaneAccessMode.Instance)
        {
            var administrativePermission = requirement.AllowsInstanceContext || requirement.Permission is
                AuthorizationPermissions.TenantsRead or
                AuthorizationPermissions.ResourcesRead or
                AuthorizationPermissions.ResourcesWrite or
                AuthorizationPermissions.ResourcesDelete or
                AuthorizationPermissions.AuthorizationRead or
                AuthorizationPermissions.AuthorizationWrite or
                AuthorizationPermissions.RunsRead or
                AuthorizationPermissions.RunsExecute or
                AuthorizationPermissions.RunsDelete;
            if (administrativePermission
                && await platformAuthorization.IsPlatformAdministratorAsync(
                    feature.PrincipalId, httpContextAccessor.HttpContext!.RequestAborted))
                context.Succeed(requirement);
            return;
        }
        if (requestContext.AccessMode is not (ControlPlaneAccessMode.Workspace or ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration)
            || requestContext.Current.PrincipalId != feature.PrincipalId) return;
        var authorizationContext = requestContext.AccessMode == ControlPlaneAccessMode.TenantAdministration
            ? requestContext.Current with { WorkspaceId = Guid.Empty }
            : requestContext.Current;
        if (await permissions.HasPermissionAsync(authorizationContext, requirement.Permission, httpContextAccessor.HttpContext!.RequestAborted))
            context.Succeed(requirement);
    }
}

public sealed class WorkspaceResourcePermissionHandler(
    ICurrentRequestContext requestContext,
    Agentstration.Identity.Contracts.IAuthorizationService permissions,
    IHttpContextAccessor httpContextAccessor)
    : AuthorizationHandler<WorkspacePermissionRequirement, Workspace>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        WorkspacePermissionRequirement requirement,
        Workspace resource)
    {
        var feature = httpContextAccessor.HttpContext?.Features.Get<ResolvedPrincipalFeature>();
        if (feature is null || !requestContext.IsInitialized) return;
        var current = requestContext.Current;
        if (current.PrincipalId != feature.PrincipalId || current.TenantId != resource.TenantId || current.WorkspaceId != resource.Id) return;
        if (await permissions.HasPermissionAsync(current, requirement.Permission, httpContextAccessor.HttpContext!.RequestAborted))
            context.Succeed(requirement);
    }
}
