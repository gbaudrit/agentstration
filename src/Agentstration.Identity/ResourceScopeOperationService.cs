using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Identity;

public sealed class ResourceScopeOperationService(
    ICurrentRequestContext requestContext,
    IRequestContextScopeFactory scopeFactory,
    IAuthorizationService authorization,
    IPlatformAuthorizationService platformAuthorization,
    IIdentityStore identities,
    IResourceScopeResolver scopes,
    IScopedAuthorizationService? scopedAuthorization = null,
    IEnumerable<ScopedPermissionDefinition>? definitions = null) : IResourceScopeOperations
{
    private readonly HashSet<string> scopedPermissions = (definitions ?? []).Select(value => value.Name).ToHashSet(StringComparer.Ordinal);
    public ResourceScopeRef DefaultScopeRef(string kind)
    {
        var allowed = ResourceScopePolicy.AllowedScopes(kind);
        if (requestContext.AccessMode is ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration)
        {
            ResourceScopePolicy.EnsureAllowed(kind, ResourceScopeKind.Tenant);
            return ResourceScopeRef.Tenant(requestContext.Current.TenantId);
        }
        if (requestContext.AccessMode is ControlPlaneAccessMode.System or ControlPlaneAccessMode.Instance)
        {
            ResourceScopePolicy.EnsureAllowed(kind, ResourceScopeKind.Instance);
            return ResourceScopeRef.Instance;
        }
        var current = RequireInteractiveContext();
        if (allowed.SetEquals([ResourceScopeKind.Tenant])) return ResourceScopeRef.Tenant(current.TenantId);
        if (allowed.Contains(ResourceScopeKind.Workspace)) return ResourceScopeRef.Workspace(current.WorkspaceId);
        if (allowed.Contains(ResourceScopeKind.Tenant)) return ResourceScopeRef.Tenant(current.TenantId);
        return ResourceScopeRef.Instance;
    }

    public ResourceScopeRef TargetScopeRef(ResourceScopeKind kind)
    {
        if (kind == ResourceScopeKind.Instance) return ResourceScopeRef.Instance;
        if (requestContext.AccessMode is ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration)
        {
            if (kind == ResourceScopeKind.Tenant)
                return ResourceScopeRef.Tenant(requestContext.Current.TenantId);
            throw new ResourceScopePolicyException($"A tenant Control Plane context cannot target a {kind.ToString().ToLowerInvariant()} scope.");
        }
        if (requestContext.AccessMode is ControlPlaneAccessMode.System or ControlPlaneAccessMode.Instance)
            throw new ResourceScopePolicyException($"A system Control Plane context cannot infer a {kind.ToString().ToLowerInvariant()} scope.");
        var current = RequireInteractiveContext();
        return kind switch
        {
            ResourceScopeKind.Tenant => ResourceScopeRef.Tenant(current.TenantId),
            ResourceScopeKind.Workspace => ResourceScopeRef.Workspace(current.WorkspaceId),
            _ => throw new ResourceScopePolicyException($"Resource scope kind '{kind}' is not supported.")
        };
    }

    public async Task<IReadOnlyList<ResourceScopeTarget>> ListTargetsAsync(
        string kind,
        string permission,
        CancellationToken cancellationToken)
    {
        if (requestContext.AccessMode == ControlPlaneAccessMode.Instance)
        {
            ResourceScopePolicy.EnsureAllowed(kind, ResourceScopeKind.Instance);
            return [new(ResourceScopeRef.Instance, ResourceScopeKind.Instance, "Instance", true)];
        }
        if (requestContext.AccessMode is ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration)
        {
            ResourceScopePolicy.EnsureAllowed(kind, ResourceScopeKind.Tenant);
            var tenant = await identities.GetTenantAsync(requestContext.Current.TenantId, cancellationToken)
                ?? throw new InvalidOperationException("The selected Tenant no longer exists.");
            return [new(ResourceScopeRef.Tenant(tenant.Id), ResourceScopeKind.Tenant, tenant.DisplayName, true)];
        }
        var current = RequireInteractiveContext();
        var allowed = ResourceScopePolicy.AllowedScopes(kind);
        var canWriteTenantOrWorkspace = current.Restriction is null
            && await authorization.HasPermissionAsync(current, permission, cancellationToken);
        var isPlatformAdministrator = current.Restriction is null
            && await platformAuthorization.IsPlatformAdministratorAsync(current.PrincipalId, cancellationToken);
        var targets = new List<ResourceScopeTarget>();

        if (allowed.Contains(ResourceScopeKind.Instance))
            targets.Add(new(ResourceScopeRef.Instance, ResourceScopeKind.Instance, "Instance", isPlatformAdministrator));
        if (allowed.Contains(ResourceScopeKind.Tenant))
        {
            var tenant = await identities.GetTenantAsync(current.TenantId, cancellationToken);
            if (tenant is not null)
                targets.Add(new(ResourceScopeRef.Tenant(tenant.Id), ResourceScopeKind.Tenant, tenant.DisplayName, canWriteTenantOrWorkspace));
        }
        if (allowed.Contains(ResourceScopeKind.Workspace))
        {
            var workspace = await identities.GetWorkspaceAsync(current.TenantId, current.WorkspaceId, cancellationToken);
            if (workspace is not null)
                targets.Add(new(ResourceScopeRef.Workspace(workspace.Id), ResourceScopeKind.Workspace, workspace.DisplayName, canWriteTenantOrWorkspace));
        }
        return targets;
    }

    public async Task<T> WriteAsync<T>(
        Resource resource,
        ResourceScopeRef scopeRef,
        string permission,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        ResourceScopePolicy.EnsureAllowed(resource, scopeRef);
        _ = await scopes.ResolveAsync(scopeRef, cancellationToken)
            ?? throw new ResourceScopePolicyException($"Resource scope '{scopeRef}' does not exist.");
        return await WriteCoreAsync(scopeRef, permission, operation, cancellationToken);
    }

    public async Task<T> WriteAsync<T>(
        string kind,
        ResourceScopeRef scopeRef,
        string permission,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        ResourceScopePolicy.EnsureAllowed(kind, scopeRef.Kind);
        _ = await scopes.ResolveAsync(scopeRef, cancellationToken)
            ?? throw new ResourceScopePolicyException($"Resource scope '{scopeRef}' does not exist.");
        return await WriteCoreAsync(scopeRef, permission, operation, cancellationToken);
    }

    public async Task<T> WriteWithPermissionsAsync<T>(
        Resource resource,
        ResourceScopeRef scopeRef,
        IReadOnlyList<string> permissions,
        Func<IReadOnlyList<string>, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        ResourceScopePolicy.EnsureAllowed(resource, scopeRef);
        var granted = permissions;
        if (requestContext.AccessMode != ControlPlaneAccessMode.System)
        {
            if (scopedAuthorization is null || permissions.Count == 0 || !permissions.All(scopedPermissions.Contains))
                throw new InvalidOperationException("The resource operation requires registered scoped permissions.");
            EnsureExactWriteScope(scopeRef);
            var effective = await scopedAuthorization.ListEffectiveAsync(scopeRef, cancellationToken);
            granted = permissions.Where(permission => effective.Contains(permission, StringComparer.Ordinal)).ToArray();
            if (granted.Count == 0) throw new AuthorizationDeniedException(string.Join(" or ", permissions));
        }

        _ = await scopes.ResolveAsync(scopeRef, cancellationToken)
            ?? throw new ResourceScopePolicyException($"Resource scope '{scopeRef}' does not exist.");
        return await operation(granted, cancellationToken);
    }

    private async Task<T> WriteCoreAsync<T>(
        ResourceScopeRef scopeRef,
        string permission,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        if (requestContext.AccessMode == ControlPlaneAccessMode.System)
            return await operation(cancellationToken);
        if (requestContext.SignedDelegationScope is { } signedScope && signedScope != scopeRef)
            throw new ResourceScopeAccessDeniedException(scopeRef);
        if (scopedAuthorization is not null && scopedPermissions.Contains(permission))
        {
            EnsureExactWriteScope(scopeRef);
            await scopedAuthorization.EnsureAsync(permission, scopeRef, cancellationToken);
            return await operation(cancellationToken);
        }
        if (requestContext.AccessMode == ControlPlaneAccessMode.Instance
            && scopeRef == ResourceScopeRef.Instance)
            return await operation(cancellationToken);
        if (requestContext.AccessMode == ControlPlaneAccessMode.Tenant
            && scopeRef == ResourceScopeRef.Tenant(requestContext.Current.TenantId))
            return await operation(cancellationToken);
        if (requestContext.AccessMode == ControlPlaneAccessMode.TenantAdministration
            && scopeRef == ResourceScopeRef.Tenant(requestContext.Current.TenantId))
            return await operation(cancellationToken);

        if (requestContext.AccessMode != ControlPlaneAccessMode.Workspace)
            throw new ResourceScopeAccessDeniedException(scopeRef);
        var current = RequireInteractiveContext();
        if (current.Restriction is not null) throw new ResourceScopeAccessDeniedException(scopeRef);
        if (scopeRef == ResourceScopeRef.Workspace(current.WorkspaceId))
        {
            await authorization.EnsurePermissionAsync(current, permission, cancellationToken);
            return await operation(cancellationToken);
        }
        if (RequiresOwnerContext(permission)) throw new ResourceScopeAccessDeniedException(scopeRef);
        if (scopeRef == ResourceScopeRef.Tenant(current.TenantId))
        {
            await authorization.EnsurePermissionAsync(current, permission, cancellationToken);
            using var target = scopeFactory.PushTenant(current.PrincipalId, current.TenantId);
            return await operation(cancellationToken);
        }
        if (scopeRef == ResourceScopeRef.Instance
            && await platformAuthorization.IsPlatformAdministratorAsync(current.PrincipalId, cancellationToken))
        {
            using var target = scopeFactory.PushSystem();
            return await operation(cancellationToken);
        }
        throw new ResourceScopeAccessDeniedException(scopeRef);
    }

    private void EnsureExactWriteScope(ResourceScopeRef scopeRef)
    {
        var currentScope = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId),
            _ => default
        };
        if (currentScope != scopeRef || requestContext.SignedDelegationScope is { } signedScope && signedScope != scopeRef)
            throw new ResourceScopeAccessDeniedException(scopeRef);
    }

    private static bool RequiresOwnerContext(string permission) =>
        permission is AuthorizationPermissions.ResourcesWrite or AuthorizationPermissions.ResourcesDelete;

    private RequestContext RequireInteractiveContext()
    {
        if (requestContext.AccessMode != ControlPlaneAccessMode.Workspace)
            throw new InvalidOperationException("An interactive workspace context is required.");
        return requestContext.Current;
    }
}
