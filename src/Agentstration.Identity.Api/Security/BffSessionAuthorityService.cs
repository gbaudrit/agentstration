using Agentstration.Identity.Contracts;
using Agentstration.Security.AspNetCoreIdentity;

namespace Agentstration.Identity.Api.Security;

public sealed record BffLocalSessionAuthorityResult(
    LocalLoginOutcome Outcome,
    BffSessionIdentityResponse? Identity = null);

public sealed class BffSessionAuthorityService(
    LocalAuthenticationService localAuthentication,
    IIdentityStore identities,
    IPlatformAuthorizationService platformAuthorization,
    Agentstration.Identity.Contracts.IAuthorizationService authorization,
    IdentityExperienceService experience,
    IRequestContextScopeFactory requestScopes,
    IAuthenticationAdmissionPolicy? admission = null)
{
    public async Task<BffLocalSessionAuthorityResult> AuthenticateLocalAsync(
        BffLocalSessionRequest request,
        CancellationToken cancellationToken)
    {
        var validation = await localAuthentication.ValidateCredentialsAsync(
            request.UserName,
            request.Password,
            cancellationToken);
        if (validation.Outcome != LocalLoginOutcome.Succeeded
            || validation.PrincipalId is not { } principalId
            || string.IsNullOrWhiteSpace(validation.AuthenticationVersion))
            return new(validation.Outcome);
        var principal = await identities.GetPrincipalAsync(principalId, cancellationToken);
        if (principal is not { Status: PrincipalStatus.Active, Kind: PrincipalKind.Human })
            return new(LocalLoginOutcome.Failed);

        var identity = await ResolveAsync(
            principal,
            BffSessionAuthenticationMethods.Local,
            "local",
            validation.AuthenticationVersion,
            null,
            null,
            cancellationToken);
        return identity is null
            ? new(LocalLoginOutcome.Failed)
            : new(LocalLoginOutcome.Succeeded, identity);
    }

    public async Task<BffSessionValidationResponse> ValidateAsync(
        BffSessionValidationRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.AuthenticationMethod, BffSessionAuthenticationMethods.Local, StringComparison.Ordinal)
            || (admission is not null && !await admission.CanSignInAsync(request.PrincipalId, cancellationToken))
            || !string.Equals(request.Provider, "local", StringComparison.Ordinal)
            || !await localAuthentication.ValidateSessionAsync(
                request.PrincipalId,
                request.AuthenticationVersion,
                cancellationToken))
            return new(false, null, "authentication-unavailable");
        var principal = await identities.GetPrincipalAsync(request.PrincipalId, cancellationToken);
        if (principal is not { Status: PrincipalStatus.Active, Kind: PrincipalKind.Human })
            return new(false, null, "authentication-unavailable");
        var identity = await ResolveAsync(
            principal,
            BffSessionAuthenticationMethods.Local,
            "local",
            request.AuthenticationVersion,
            request.TenantId,
            request.WorkspaceId,
            cancellationToken);
        if (identity is null) return new(false, null, BffSessionValidationResponse.ScopeDenied);
        if (request.RequestedScope is not { } requestedScope) return new(true, identity);

        using var sessionScope = requestScopes.Push(new RequestContext(identity.PrincipalId, identity.TenantId, identity.WorkspaceId));
        try
        {
            var selection = await experience.ValidateConsoleContextSelectionAsync(identity.PrincipalId, requestedScope, cancellationToken);
            var target = selection.OperationalContext;
            return new(true, identity with { TenantId = target.TenantId, WorkspaceId = target.WorkspaceId })
            {
                ValidatedScope = selection.ScopeRef
            };
        }
        catch (AuthorizationDeniedException)
        {
            return new(true, identity, BffSessionValidationResponse.ScopeDenied);
        }
    }

    private async Task<BffSessionIdentityResponse?> ResolveAsync(
        Principal principal,
        string authenticationMethod,
        string provider,
        string authenticationVersion,
        Guid? requestedTenantId,
        Guid? requestedWorkspaceId,
        CancellationToken cancellationToken)
    {
        var principalId = principal.Id;
        var isPlatformAdministrator = await platformAuthorization.IsPlatformAdministratorAsync(principalId, cancellationToken);
        if (requestedWorkspaceId is { } workspaceId)
        {
            var workspace = requestedTenantId is { } tenantId
                ? await identities.GetWorkspaceAsync(tenantId, workspaceId, cancellationToken)
                : await identities.GetWorkspaceAsync(workspaceId, cancellationToken);
            if (workspace is not { Status: WorkspaceStatus.Active }
                || (await identities.GetTenantAsync(workspace.TenantId, cancellationToken))?.Status != TenantStatus.Active
                || !await CanReadWorkspaceAsync(workspace, principalId, isPlatformAdministrator, cancellationToken))
                return null;
            return ForWorkspace(workspace);
        }

        var candidates = new List<Workspace>();
        if (isPlatformAdministrator)
        {
            foreach (var tenant in (await identities.ListTenantsAsync(cancellationToken))
                         .Where(value => value.Status == TenantStatus.Active))
                candidates.AddRange((await identities.ListWorkspacesAsync(tenant.Id, cancellationToken))
                    .Where(value => value.Status == WorkspaceStatus.Active));
        }
        else
        {
            foreach (var membership in (await identities.ListWorkspaceMembershipsAsync(principalId, cancellationToken))
                         .Where(value => value.Status == MembershipStatus.Active))
            {
                var workspace = await identities.GetWorkspaceAsync(membership.WorkspaceId, cancellationToken);
                if (workspace is not { Status: WorkspaceStatus.Active }) continue;
                var tenant = await identities.GetTenantAsync(workspace.TenantId, cancellationToken);
                if (tenant?.Status == TenantStatus.Active) candidates.Add(workspace);
            }
            foreach (var membership in (await identities.ListTenantMembershipsAsync(principalId, cancellationToken))
                         .Where(value => value.Status == MembershipStatus.Active))
            {
                var workspace = await identities.FindTenantOperationsWorkspaceAsync(membership.TenantId, cancellationToken);
                if (workspace is { Status: WorkspaceStatus.Active }) candidates.Add(workspace);
            }
        }

        var readable = new List<Workspace>();
        foreach (var workspace in candidates.DistinctBy(value => value.Id))
            if (await CanReadWorkspaceAsync(workspace, principalId, isPlatformAdministrator, cancellationToken))
                readable.Add(workspace);
        if (readable.Count == 0) return null;

        var preferences = await identities.GetPrincipalPreferencesAsync(principalId, cancellationToken);
        var selected = readable.SingleOrDefault(value => value.Id == preferences?.DefaultWorkspaceId
            && (preferences?.DefaultTenantId is null || value.TenantId == preferences.DefaultTenantId));
        selected ??= readable.Where(value => !OperationalTopologyIdentities.IsOperationalWorkspace(value))
            .OrderBy(value => value.TenantId)
            .ThenBy(value => value.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        selected ??= readable.OrderBy(value => value.TenantId)
            .ThenBy(value => value.Name, StringComparer.Ordinal)
            .First();

        return ForWorkspace(selected);

        BffSessionIdentityResponse ForWorkspace(Workspace workspace) => new(
            principal.Id, principal.DisplayName, authenticationMethod, provider,
            workspace.TenantId, workspace.Id, authenticationVersion);
    }

    private async Task<bool> CanReadWorkspaceAsync(
        Workspace workspace, Guid principalId, bool isPlatformAdministrator, CancellationToken cancellationToken)
    {
        if (isPlatformAdministrator) return true;
        if (workspace.Kind == WorkspaceKind.InstanceOperations) return false;
        if (workspace.Kind == WorkspaceKind.TenantOperations
            && !await authorization.HasPermissionAsync(new(principalId, workspace.TenantId, Guid.Empty),
                AuthorizationPermissions.TenantsRead, cancellationToken))
            return false;
        return await authorization.HasPermissionAsync(new(principalId, workspace.TenantId, workspace.Id),
            AuthorizationPermissions.WorkspacesRead, cancellationToken);
    }
}
