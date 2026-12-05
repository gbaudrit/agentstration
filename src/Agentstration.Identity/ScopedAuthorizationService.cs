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
                    || definition.BuiltInGrant is { } builtIn && effective.Contains(builtIn))
                && (restriction is null || restriction.Permissions.Contains(definition.Name)
                    || definition.AllowLegacyTokenGrant && definition.BuiltInGrant is { } delegated && restriction.Permissions.Contains(delegated)))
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
