using Agentstration.Identity.Contracts;
using Agentstration.Resources;

namespace Agentstration.Identity;

public sealed class PersonalAccessTokenExecutionAuthorizer(IPersonalAccessTokenStore tokens, IIdentityStore identities,
    IScopedAuthorizationService scopedAuthorization, IRequestContextScopeFactory scopes, TimeProvider clock, IAuthorizationService authorization)
    : IPersonalAccessTokenExecutionAuthorizer
{
    public async Task<AuthorizationRestriction> RestoreAsync(Guid credentialId, RequestContext caller, ResourceScopeRef scope,
        string permission, CancellationToken cancellationToken)
    {
        var token = (await tokens.GetCredentialAsync(credentialId, cancellationToken))?.Token;
        if (token is null || token.PrincipalId != caller.PrincipalId || token.WorkspaceId != caller.WorkspaceId || token.Scope != scope
            || !await PersonalAccessTokenService.IsActiveAsync(tokens, scopedAuthorization, token, clock.GetUtcNow(), cancellationToken))
            throw new AuthorizationDeniedException(permission);

        var workspace = await identities.GetWorkspaceAsync(caller.TenantId, caller.WorkspaceId, cancellationToken);
        var tenant = await identities.GetTenantAsync(caller.TenantId, cancellationToken);
        var expectedKind = scope.Kind switch
        {
            ResourceScopeKind.Instance => WorkspaceKind.InstanceOperations,
            ResourceScopeKind.Tenant => WorkspaceKind.TenantOperations,
            _ => WorkspaceKind.Business
        };
        if (tenant?.Status != TenantStatus.Active || workspace?.Status != WorkspaceStatus.Active || workspace.Kind != expectedKind
            || scope.Kind == ResourceScopeKind.Tenant && scope.TargetId != caller.TenantId)
            throw new AuthorizationDeniedException(permission);

        var restriction = new AuthorizationRestriction(token.Id, token.WorkspaceId, token.Permissions.ToHashSet(StringComparer.Ordinal))
        { LogicalScope = scope };
        var restrictedCaller = caller with { Restriction = restriction };
        if (permission == AuthorizationPermissions.RunsExecute && scope.Kind == ResourceScopeKind.Workspace)
        {
            await authorization.EnsurePermissionAsync(restrictedCaller, permission, cancellationToken);
            return restriction;
        }

        using var request = scopes.PushExecution(restrictedCaller, scope);
        await scopedAuthorization.EnsureAsync(permission, scope, cancellationToken);
        return restriction;
    }
}
