using Agentstration.Identity.Contracts;
using Agentstration.Resources;

namespace Agentstration.Identity;

public sealed class ScopedAuthorizationService(
    ICurrentRequestContext requestContext,
    IIdentityStore identities,
    PermissionAuthorizationService authorization,
    IPlatformAuthorizationService platformAuthorization,
    IEnumerable<ScopedPermissionDefinition> definitions) : IScopedAuthorizationService
{
    private readonly Dictionary<string, ScopedPermissionDefinition> permissions =
        definitions.ToDictionary(definition => definition.Name, StringComparer.Ordinal);

    public async Task<IReadOnlyList<string>> ListEffectiveAsync(ResourceScopeRef scope, CancellationToken cancellationToken)
    {
        if (scope == default || requestContext.ActorPrincipalId is not { } principalId)
            return [];

        var restriction = requestContext.CredentialRestriction;
        if (restriction is not null && scope != restriction.Scope
            || requestContext.SignedDelegationScope is { } signedScope && scope != signedScope)
            return [];
        return await ListPrincipalEffectiveAsync(principalId, scope, restriction, cancellationToken);
    }

    internal async Task<IReadOnlyList<string>> ListTenantScopesWithPermissionAsync(
        string permission, Tenant tenant, IReadOnlyList<Workspace> workspaces, CancellationToken cancellationToken)
    {
        if (tenant.Status != TenantStatus.Active || requestContext.ActorPrincipalId is not { } principalId
            || !permissions.TryGetValue(permission, out var definition))
            return [];

        var tenantScope = ResourceScopeRef.Tenant(tenant.Id);
        var candidates = workspaces
            .Where(workspace => workspace.TenantId == tenant.Id && workspace is { Kind: WorkspaceKind.Business, Status: WorkspaceStatus.Active })
            .Select(workspace => ResourceScopeRef.Workspace(workspace.Id))
            .Prepend(tenantScope)
            .Where(scope => definition.Scopes.Contains(scope.Kind))
            .ToArray();
        if ((requestContext.CredentialRestriction?.Scope ?? requestContext.SignedDelegationScope) is { } exactScope)
            return candidates.Contains(exactScope)
                && (await ListEffectiveAsync(exactScope, cancellationToken)).Contains(permission, StringComparer.Ordinal)
                ? [exactScope.Value] : [];

        if ((await identities.GetPrincipalAsync(principalId, cancellationToken))?.Status != PrincipalStatus.Active)
            return [];
        if (await platformAuthorization.IsPlatformAdministratorAsync(principalId, cancellationToken))
            return definition.BuiltInGrant is { } builtIn && AuthorizationPermissions.All.Contains(builtIn)
                ? candidates.Select(scope => scope.Value).ToArray() : [];

        var tenantMembership = await identities.FindMembershipAsync(tenant.Id, principalId, cancellationToken);
        var workspaceMemberships = (await identities.ListActiveWorkspaceMembershipIdsAsync(tenant.Id, principalId, cancellationToken))
            .ToHashSet();
        var eligible = candidates.Where(scope => scope.Kind == ResourceScopeKind.Tenant
            ? tenantMembership?.Status == MembershipStatus.Active
            : workspaceMemberships.Contains(scope.TargetId!.Value)).ToArray();
        if (eligible.Length == 0) return [];

        // Tenant grants contribute legacy permissions in eligible Workspaces. Named grants apply at their exact scope.
        var grants = await identities.ListAssignedRolesAsync(principalId, tenant.Id,
            eligible.Select(scope => scope.Value).Append(tenantScope.Value).Distinct(StringComparer.Ordinal).ToArray(),
            cancellationToken);
        var grantsByScope = grants.ToLookup(grant => grant.Assignment.Scope, StringComparer.Ordinal);
        var inherited = grantsByScope[tenantScope.Value].SelectMany(grant => grant.Role.Permissions).ToHashSet(StringComparer.Ordinal);
        return eligible.Where(scope =>
        {
            var direct = scope == tenantScope ? inherited : grantsByScope[scope.Value]
                .SelectMany(grant => grant.Role.Permissions).ToHashSet(StringComparer.Ordinal);
            return direct.Contains(permission) || definition.BuiltInGrant is { } legacy
                && (direct.Contains(legacy) || inherited.Contains(legacy))
                && (definition.AdditionalBuiltInGrant is not { } additional || direct.Contains(additional) || inherited.Contains(additional));
        }).Select(scope => scope.Value).ToArray();
    }

    public async Task<bool> HasPrincipalPermissionAsync(Guid principalId, string permission, ResourceScopeRef scope,
        CancellationToken cancellationToken) =>
        (await ListPrincipalEffectiveAsync(principalId, scope, null, cancellationToken)).Contains(permission, StringComparer.Ordinal);

    private async Task<IReadOnlyList<string>> ListPrincipalEffectiveAsync(Guid principalId, ResourceScopeRef scope,
        AuthorizationRestriction? restriction, CancellationToken cancellationToken)
    {

        if (scope == ResourceScopeRef.Instance)
        {
            var principal = await identities.GetPrincipalAsync(principalId, cancellationToken);
            if (principal?.Status != PrincipalStatus.Active) return [];
            if (await platformAuthorization.IsPlatformAdministratorAsync(principalId, cancellationToken))
                return permissions.Values.Where(definition => definition.Scopes.Contains(ResourceScopeKind.Instance)
                        && (restriction is null || restriction.Permissions.Contains(definition.Name)))
                    .Select(definition => definition.Name).Order(StringComparer.Ordinal).ToArray();
            var system = await identities.FindTenantByNameAsync(OperationalTopologyIdentities.SystemTenantName, cancellationToken);
            if (system is not { Kind: TenantKind.System, Status: TenantStatus.Active }) return [];
            var assigned = await GetDirectGrantsAsync(principalId, system.Id, scope, cancellationToken);
            return permissions.Values.Where(definition => definition.Scopes.Contains(ResourceScopeKind.Instance)
                    && assigned.Contains(definition.Name)
                    && (restriction is null || restriction.Permissions.Contains(definition.Name)))
                .Select(definition => definition.Name).Order(StringComparer.Ordinal).ToArray();
        }

        RequestContext target;
        if (scope.Kind == ResourceScopeKind.Workspace)
        {
            var workspace = await identities.GetWorkspaceAsync(scope.TargetId!.Value, cancellationToken);
            if (workspace is not { Kind: WorkspaceKind.Business, Status: WorkspaceStatus.Active })
                return [];
            target = new(principalId, workspace.TenantId, workspace.Id);
        }
        else
        {
            target = new(principalId, scope.TargetId!.Value, Guid.Empty);
        }

        var (effective, direct) = await authorization.EvaluateAsync(target, cancellationToken);
        if (effective.Count == 0) return [];
        return permissions.Values.Where(definition => definition.Scopes.Contains(scope.Kind)
                && (direct.Contains(definition.Name)
                    || definition.BuiltInGrant is { } builtIn && effective.Contains(builtIn)
                        && (definition.AdditionalBuiltInGrant is not { } additional || effective.Contains(additional)))
                && (restriction is null || restriction.Permissions.Contains(definition.Name)
                    || definition.AllowLegacyTokenGrant && definition.BuiltInGrant is { } delegated && restriction.Permissions.Contains(delegated)
                        && (definition.AdditionalBuiltInGrant is not { } additionalDelegated || restriction.Permissions.Contains(additionalDelegated))))
            .Select(definition => definition.Name).Order(StringComparer.Ordinal).ToArray();
    }

    private async Task<HashSet<string>> GetDirectGrantsAsync(Guid principalId, Guid tenantId, ResourceScopeRef scope, CancellationToken cancellationToken)
    {
        var grants = await identities.ListAssignedRolesAsync(principalId, tenantId, [scope.Value], cancellationToken);
        return grants.SelectMany(grant => grant.Role.Permissions).ToHashSet(StringComparer.Ordinal);
    }

    public async Task EnsureAsync(string permission, ResourceScopeRef scope, CancellationToken cancellationToken)
    {
        if (!permissions.ContainsKey(permission)
            || !(await ListEffectiveAsync(scope, cancellationToken)).Contains(permission, StringComparer.Ordinal))
            throw new AuthorizationDeniedException(permission);
    }
}
