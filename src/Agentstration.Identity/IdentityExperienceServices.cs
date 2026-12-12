using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Identity;

public sealed record TenantAdministrationView(
    Tenant Tenant,
    IReadOnlyList<Workspace> Workspaces,
    IReadOnlyList<MemberAdministrationView> Members);

public sealed record MemberAdministrationView(Principal Principal, TenantMembership Membership, IReadOnlyList<ExternalIdentity> ExternalIdentities, IReadOnlyList<AssignedRoleView> Roles);
public sealed record AssignedRoleView(RoleDefinition Role, string Scope);

public sealed record ConsoleWorkspaceView(
    Guid Id,
    Guid TenantId,
    string TenantName,
    string TenantDisplayName,
    string Name,
    string DisplayName,
    WorkspaceStatus Status,
    IReadOnlyList<string> Permissions);
public sealed record ConsoleContextOptionView(
    ResourceScopeRef ScopeRef,
    IdentityConsoleContextKind Kind,
    Guid? TenantId,
    string? TenantName,
    string? TenantDisplayName,
    Guid? WorkspaceId,
    string? WorkspaceName,
    string DisplayName);
public sealed record ConsoleContextView(
    RequestContext Context,
    ResourceScopeRef SelectedScopeRef,
    IdentityConsoleContextKind SelectedKind,
    string UserDisplayName,
    string TenantName,
    string TenantDisplayName,
    string WorkspaceName,
    string WorkspaceDisplayName,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<ConsoleWorkspaceView> AvailableWorkspaces,
    IReadOnlyList<ConsoleContextOptionView> AvailableContexts);

public sealed record ConsoleContextSelection(
    ResourceScopeRef ScopeRef,
    IdentityConsoleContextKind Kind,
    RequestContext OperationalContext);

public sealed class IdentityAdministrationService(
    IIdentityStore store,
    ICurrentRequestContext requestContext,
    IAuthorizationService authorization,
    TimeProvider timeProvider,
    IWorkspaceProvisioner workspaceProvisioner,
    IOperationalTopologyProvisioner operationalTopology,
    ScopedAuthorizationService scopedAuthorization)
{
    public static ScopedPermissionDefinition CreateTenantPermission { get; } = new("tenants/create", [ResourceScopeKind.Instance]);

    public async Task<OrganizationStructureResponse> GetStructureAsync(CancellationToken cancellationToken)
    {
        var context = requestContext.Current;
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.AuthorizationRead, cancellationToken);
        var instance = requestContext.AccessMode == ControlPlaneAccessMode.Instance;
        if (instance) await EnsureInstanceAdministratorAsync(cancellationToken);
        var tenants = instance
            ? await store.ListTenantsAsync(cancellationToken)
            : [await store.GetTenantAsync(context.TenantId, cancellationToken)
                ?? throw new AuthorizationDeniedException(AuthorizationPermissions.TenantsRead)];
        var result = new List<OrganizationTenantResponse>();
        foreach (var tenant in tenants.Where(value => value.Kind == TenantKind.Standard).OrderBy(value => value.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var workspaces = (await store.ListWorkspacesAsync(tenant.Id, cancellationToken))
                .Where(value => value.Kind == WorkspaceKind.Business
                    && (requestContext.AccessMode != ControlPlaneAccessMode.Workspace || value.Id == context.WorkspaceId))
                .OrderBy(value => value.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
            var canCreate = tenant.Status == TenantStatus.Active
                && await authorization.HasPermissionAsync(context, AuthorizationPermissions.WorkspacesWrite, cancellationToken);
            result.Add(new(tenant, workspaces, canCreate));
        }
        return new(result, instance && (await scopedAuthorization.ListEffectiveAsync(ResourceScopeRef.Instance, cancellationToken))
            .Contains(CreateTenantPermission.Name, StringComparer.Ordinal));
    }

    public async Task<Tenant> CreateTenantAsync(string name, string displayName, CancellationToken cancellationToken)
    {
        if (requestContext.AccessMode != ControlPlaneAccessMode.Instance)
            throw new AuthorizationDeniedException(CreateTenantPermission.Name);
        await scopedAuthorization.EnsureAsync(CreateTenantPermission.Name, ResourceScopeRef.Instance, cancellationToken);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(displayName);
        name = name.Trim().ToLowerInvariant();
        displayName = displayName.Trim();
        if (name.Length is < 2 or > 64 || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '-')))
            throw new ArgumentException("Tenant names must contain 2-64 lowercase letters, digits, or hyphens.", nameof(name));
        if (displayName.Length is < 2 or > 120)
            throw new ArgumentException("Tenant display names must contain 2-120 characters.", nameof(displayName));
        if (OperationalTopologyIdentities.IsReservedTenantName(name))
            throw new ArgumentException("The Tenant name is reserved for Agentstration operations.", nameof(name));
        var tenant = await store.FindTenantByNameAsync(name, cancellationToken);
        if (tenant is not null)
            throw new ResourceConcurrencyException($"Tenant '{name}' already exists.");
        tenant = new Tenant(Guid.NewGuid(), name, displayName, TenantStatus.Active, timeProvider.GetUtcNow());
        await store.AddTenantAsync(tenant, cancellationToken);
        _ = await operationalTopology.EnsureTenantAsync(tenant, cancellationToken);
        return tenant;
    }

    private async Task EnsureInstanceAdministratorAsync(CancellationToken cancellationToken)
    {
        if (requestContext.AccessMode != ControlPlaneAccessMode.Instance
            || requestContext.Current.Restriction is not null
            || !await store.IsPlatformAdministratorAsync(requestContext.Current.PrincipalId, cancellationToken))
            throw new AuthorizationDeniedException(AuthorizationPermissions.TenantsManage);
    }

    public async Task<TenantAdministrationView> GetCurrentAsync(CancellationToken cancellationToken)
    {
        var context = requestContext.Current;
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.AuthorizationRead, cancellationToken);
        var tenant = await store.GetTenantAsync(context.TenantId, cancellationToken)
            ?? throw new InvalidOperationException("The current tenant no longer exists.");
        var workspaces = await ListBusinessWorkspacesAsync(context.TenantId, cancellationToken);
        var visibleRoleScopes = await scopedAuthorization.ListTenantScopesWithPermissionAsync(
            ScopedRoleService.List, tenant, workspaces, cancellationToken);
        var memberships = await store.ListMembershipsAsync(context.TenantId, cancellationToken);
        var members = new List<MemberAdministrationView>();
        foreach (var membership in memberships)
        {
            var principal = await store.GetPrincipalAsync(membership.PrincipalId, cancellationToken);
            if (principal is null) continue;
            var grants = visibleRoleScopes.Count == 0 ? []
                : await store.ListAssignedRolesAsync(principal.Id, context.TenantId, visibleRoleScopes, cancellationToken);
            var roles = grants.Select(grant => new AssignedRoleView(grant.Role, grant.Assignment.Scope)).ToArray();
            members.Add(new MemberAdministrationView(principal, membership, await store.ListExternalIdentitiesAsync(principal.Id, cancellationToken), roles));
        }
        return new TenantAdministrationView(tenant, workspaces, members);
    }

    public async Task<IReadOnlyList<Workspace>> ListWorkspacesAsync(CancellationToken cancellationToken)
    {
        var context = requestContext.Current;
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.AuthorizationRead, cancellationToken);
        return await ListBusinessWorkspacesAsync(context.TenantId, cancellationToken);
    }

    private async Task<Workspace[]> ListBusinessWorkspacesAsync(Guid tenantId, CancellationToken cancellationToken) =>
        (await store.ListWorkspacesAsync(tenantId, cancellationToken))
            .Where(value => !OperationalTopologyIdentities.IsOperationalWorkspace(value)).ToArray();

    public Task<Workspace> CreateWorkspaceAsync(string name, string displayName, CancellationToken cancellationToken) =>
        CreateWorkspaceAsync(requestContext.Current.TenantId, name, displayName, cancellationToken);

    public async Task<Workspace> CreateWorkspaceAsync(Guid tenantId, string name, string displayName, CancellationToken cancellationToken)
    {
        var context = requestContext.Current;
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.WorkspacesWrite, cancellationToken);
        if (requestContext.AccessMode == ControlPlaneAccessMode.Instance)
            await EnsureInstanceAdministratorAsync(cancellationToken);
        else if (tenantId != context.TenantId)
            throw new AuthorizationDeniedException(AuthorizationPermissions.WorkspacesWrite);
        var tenant = await store.GetTenantAsync(tenantId, cancellationToken);
        if (tenant is not { Kind: TenantKind.Standard, Status: TenantStatus.Active })
            throw new ArgumentException("An active ordinary Tenant is required.", nameof(tenantId));
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(displayName);
        name = name.Trim().ToLowerInvariant();
        displayName = displayName.Trim();
        if (name.Length is < 2 or > 64 || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '-')))
            throw new ArgumentException("Workspace names must contain 2-64 lowercase letters, digits, or hyphens.", nameof(name));
        if (displayName.Length is < 2 or > 120) throw new ArgumentException("Workspace display names must contain 2-120 characters.", nameof(displayName));
        if (OperationalTopologyIdentities.IsReservedWorkspaceName(name))
            throw new ArgumentException("The Workspace name is reserved for Agentstration operations.", nameof(name));
        if (await store.FindWorkspaceByNameAsync(tenantId, name, cancellationToken) is not null)
            throw new ResourceConcurrencyException($"Workspace '{name}' already exists in the current tenant.");
        var now = timeProvider.GetUtcNow();
        var workspace = new Workspace(Guid.NewGuid(), tenantId, name, displayName, WorkspaceStatus.Initializing, now);
        await store.AddWorkspaceAsync(workspace, cancellationToken);
        if (!await store.IsPlatformAdministratorAsync(context.PrincipalId, cancellationToken))
            await store.AddWorkspaceMembershipAsync(new WorkspaceMembership(Guid.NewGuid(), workspace.Id, context.PrincipalId, MembershipStatus.Active, now), cancellationToken);
        await workspaceProvisioner.ProvisionAsync(workspace, cancellationToken);
        return workspace with { Status = WorkspaceStatus.Active };
    }
}

public sealed class IdentityExperienceService(
    IIdentityStore store,
    ICurrentRequestContext requestContext,
    IAuthorizationService authorization,
    IPlatformAuthorizationService platformAuthorization,
    IOperationalTopologyProvisioner operationalTopology)
{
    public Task<ConsoleContextView> GetContextAsync(CancellationToken cancellationToken) =>
        GetContextAsync(null, cancellationToken);

    public async Task<ConsoleContextView> GetContextAsync(
        ResourceScopeRef? selectedScopeRef,
        CancellationToken cancellationToken)
    {
        var context = requestContext.Current;
        var principal = await store.GetPrincipalAsync(context.PrincipalId, cancellationToken) ?? throw new InvalidOperationException("The current principal no longer exists.");
        var available = new List<ConsoleWorkspaceView>();
        var tenantPermissions = new Dictionary<Guid, IReadOnlySet<string>>();
        var isPlatformAdministrator = await platformAuthorization.IsPlatformAdministratorAsync(context.PrincipalId, cancellationToken);
        var tenants = await store.ListTenantsAsync(cancellationToken);
        var workspaces = await store.ListWorkspacesAsync(cancellationToken);
        IReadOnlyList<TenantMembership> tenantMemberships = isPlatformAdministrator
            ? []
            : await store.ListTenantMembershipsAsync(context.PrincipalId, cancellationToken);
        IReadOnlyList<WorkspaceMembership> workspaceMemberships = isPlatformAdministrator
            ? []
            : await store.ListWorkspaceMembershipsAsync(context.PrincipalId, cancellationToken);
        var grants = isPlatformAdministrator ? []
            : await store.ListAssignedRolesAsync(context.PrincipalId, null, null, cancellationToken);
        var assignments = grants.Select(grant => grant.Assignment).ToArray();
        var roles = grants.Select(grant => grant.Role).DistinctBy(role => role.Id).ToDictionary(role => role.Id);
        var activeTenants = tenants.Where(value => value.Status == TenantStatus.Active
            && !OperationalTopologyIdentities.IsSystemTenant(value)).ToArray();
        foreach (var tenant in activeTenants)
        {
            tenantPermissions[tenant.Id] = ResolvePermissions(
                context with { TenantId = tenant.Id, WorkspaceId = Guid.Empty },
                isPlatformAdministrator, tenantMemberships, workspaceMemberships, assignments, roles, workspaces);
            foreach (var workspace in workspaces.Where(value => value.TenantId == tenant.Id
                         && value.Status == WorkspaceStatus.Active
                         && !OperationalTopologyIdentities.IsOperationalWorkspace(value)))
            {
                var candidate = context with { TenantId = tenant.Id, WorkspaceId = workspace.Id };
                var permissions = ResolvePermissions(
                    candidate, isPlatformAdministrator, tenantMemberships, workspaceMemberships, assignments, roles, workspaces);
                if (permissions.Contains(AuthorizationPermissions.WorkspacesRead))
                    available.Add(new ConsoleWorkspaceView(
                        workspace.Id,
                        tenant.Id,
                        tenant.Name,
                        tenant.DisplayName,
                        workspace.Name,
                        workspace.DisplayName,
                        workspace.Status,
                        permissions.Order(StringComparer.Ordinal).ToArray()));
            }
        }
        var contexts = BuildAvailableContexts(activeTenants, available, tenantPermissions,
            isPlatformAdministrator && context.Restriction is null);
        ConsoleContextOptionView? selected;
        if (selectedScopeRef is { } requested)
        {
            selected = contexts.SingleOrDefault(value => value.ScopeRef == requested)
                ?? throw new AuthorizationDeniedException(AuthorizationPermissions.WorkspacesRead);
        }
        else
        {
            selected = ResolveCurrentSelection(context, contexts, workspaces);
            selected ??= contexts.FirstOrDefault()
                ?? throw new AuthorizationDeniedException(AuthorizationPermissions.WorkspacesRead);
        }
        var operationalWorkspaceResource = selected.Kind switch
        {
            IdentityConsoleContextKind.Instance => await operationalTopology.GetInstanceOperationsWorkspaceAsync(cancellationToken),
            IdentityConsoleContextKind.Tenant => await operationalTopology.GetTenantOperationsWorkspaceAsync(selected.TenantId!.Value, cancellationToken),
            _ => await store.GetWorkspaceAsync(selected.WorkspaceId!.Value, cancellationToken)
                ?? throw new AuthorizationDeniedException(AuthorizationPermissions.WorkspacesRead)
        };
        var operationalTenant = tenants.SingleOrDefault(value => value.Id == operationalWorkspaceResource.TenantId)
            ?? throw new InvalidOperationException("The operational Workspace references a missing Tenant.");
        var operationalContext = context with
        {
            TenantId = operationalWorkspaceResource.TenantId,
            WorkspaceId = operationalWorkspaceResource.Id
        };
        var operationalWorkspace = new ConsoleWorkspaceView(
            operationalWorkspaceResource.Id,
            operationalTenant.Id,
            operationalTenant.Name,
            operationalTenant.DisplayName,
            operationalWorkspaceResource.Name,
            operationalWorkspaceResource.DisplayName,
            operationalWorkspaceResource.Status,
            ResolvePermissions(operationalContext, isPlatformAdministrator,
                tenantMemberships, workspaceMemberships, assignments, roles, workspaces)
                .Order(StringComparer.Ordinal).ToArray());
        var selectedContext = context with
        {
            TenantId = operationalWorkspace.TenantId,
            WorkspaceId = operationalWorkspace.Id
        };
        IReadOnlyList<string> selectedPermissions = selected.Kind switch
        {
            IdentityConsoleContextKind.Instance => InstanceAdministrativePermissions.Order(StringComparer.Ordinal).ToArray(),
            IdentityConsoleContextKind.Tenant => tenantPermissions[selected.TenantId!.Value]
                .Where(TenantAdministrativePermissions.Contains).Order(StringComparer.Ordinal).ToArray(),
            _ => operationalWorkspace.Permissions
        };
        return new ConsoleContextView(
            selectedContext,
            selected.ScopeRef,
            selected.Kind,
            principal.DisplayName,
            operationalWorkspace.TenantName,
            operationalWorkspace.TenantDisplayName,
            operationalWorkspace.Name,
            operationalWorkspace.DisplayName,
            selectedPermissions,
            available,
            contexts);
    }

    public async Task<ConsoleContextSelection> ValidateConsoleContextSelectionAsync(
        Guid principalId,
        ResourceScopeRef scopeRef,
        CancellationToken cancellationToken)
    {
        var current = requestContext.Current;
        if (current.PrincipalId != principalId
            || current.Restriction is { } restriction && scopeRef != ResourceScopeRef.Workspace(restriction.WorkspaceId))
            throw new AuthorizationDeniedException(AuthorizationPermissions.WorkspacesRead);
        return scopeRef.Kind switch
        {
            ResourceScopeKind.Instance => await ValidateInstanceSelectionAsync(
                principalId, current, scopeRef, cancellationToken),
            ResourceScopeKind.Tenant => await ValidateTenantSelectionAsync(
                principalId, current, scopeRef, cancellationToken),
            ResourceScopeKind.Workspace => new(scopeRef, IdentityConsoleContextKind.Workspace,
                await ValidateWorkspaceSelectionAsync(principalId, scopeRef.TargetId!.Value, cancellationToken)),
            _ => throw new AuthorizationDeniedException(AuthorizationPermissions.WorkspacesRead)
        };
    }

    public async Task<RequestContext> ValidateWorkspaceSelectionAsync(Guid workspaceId, CancellationToken cancellationToken)
        => await ValidateWorkspaceSelectionAsync(requestContext.Current.PrincipalId, workspaceId, cancellationToken);

    public async Task<RequestContext> ValidateWorkspaceSelectionAsync(
        Guid principalId,
        Guid workspaceId,
        CancellationToken cancellationToken)
    {
        var current = requestContext.IsInitialized ? requestContext.Current : null;
        if (current?.Restriction is { } restriction
            && (current.PrincipalId != principalId || workspaceId != restriction.WorkspaceId))
            throw new AuthorizationDeniedException(AuthorizationPermissions.WorkspacesRead);
        var workspace = await store.GetWorkspaceAsync(workspaceId, cancellationToken);
        if (workspace is not { Status: WorkspaceStatus.Active, Kind: WorkspaceKind.Business })
            throw new AuthorizationDeniedException(AuthorizationPermissions.WorkspacesRead);
        var context = new RequestContext(principalId, workspace.TenantId, workspaceId, current?.Restriction);
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.WorkspacesRead, cancellationToken);
        return context;
    }

    private static IReadOnlyList<ConsoleContextOptionView> BuildAvailableContexts(
        IReadOnlyList<Tenant> tenants,
        IReadOnlyList<ConsoleWorkspaceView> workspaces,
        IReadOnlyDictionary<Guid, IReadOnlySet<string>> tenantPermissions,
        bool isPlatformAdministrator)
    {
        var contexts = new List<ConsoleContextOptionView>();
        if (isPlatformAdministrator)
            contexts.Add(new(ResourceScopeRef.Instance, IdentityConsoleContextKind.Instance,
                null, null, null, null, null, "Instance"));
        foreach (var tenant in tenants.OrderBy(value => value.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            if (isPlatformAdministrator || tenantPermissions[tenant.Id].Contains(AuthorizationPermissions.TenantsRead))
                contexts.Add(new(ResourceScopeRef.Tenant(tenant.Id), IdentityConsoleContextKind.Tenant,
                    tenant.Id, tenant.Name, tenant.DisplayName,
                    null, null, tenant.DisplayName));
            contexts.AddRange(workspaces.Where(value => value.TenantId == tenant.Id)
                .OrderBy(value => value.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(workspace => new ConsoleContextOptionView(
                    ResourceScopeRef.Workspace(workspace.Id), IdentityConsoleContextKind.Workspace,
                    workspace.TenantId, workspace.TenantName, workspace.TenantDisplayName,
                    workspace.Id, workspace.Name, workspace.DisplayName)));
        }
        return contexts;
    }

    private static ConsoleContextOptionView? ResolveCurrentSelection(
        RequestContext context,
        IReadOnlyList<ConsoleContextOptionView> contexts,
        IReadOnlyList<Workspace> workspaces)
    {
        var workspace = workspaces.SingleOrDefault(value => value.Id == context.WorkspaceId);
        if (workspace?.Kind == WorkspaceKind.InstanceOperations)
            return contexts.SingleOrDefault(value => value.Kind == IdentityConsoleContextKind.Instance);
        if (workspace?.Kind == WorkspaceKind.TenantOperations)
            return contexts.SingleOrDefault(value => value.ScopeRef == ResourceScopeRef.Tenant(context.TenantId));
        return contexts.SingleOrDefault(value => value.ScopeRef == ResourceScopeRef.Workspace(context.WorkspaceId));
    }

    private async Task<ConsoleContextSelection> ValidateInstanceSelectionAsync(
        Guid principalId,
        RequestContext operationalContext,
        ResourceScopeRef scopeRef,
        CancellationToken cancellationToken)
    {
        if (!await platformAuthorization.IsPlatformAdministratorAsync(principalId, cancellationToken))
            throw new AuthorizationDeniedException(AuthorizationPermissions.TenantsRead);
        var workspace = await operationalTopology.GetInstanceOperationsWorkspaceAsync(cancellationToken);
        return new(scopeRef, IdentityConsoleContextKind.Instance,
            new RequestContext(principalId, workspace.TenantId, workspace.Id, operationalContext.Restriction));
    }

    private async Task<ConsoleContextSelection> ValidateTenantSelectionAsync(
        Guid principalId,
        RequestContext current,
        ResourceScopeRef scopeRef,
        CancellationToken cancellationToken)
    {
        var tenantId = scopeRef.TargetId!.Value;
        var tenant = await store.GetTenantAsync(tenantId, cancellationToken);
        if (tenant is not { Status: TenantStatus.Active, Kind: TenantKind.Standard })
            throw new AuthorizationDeniedException(AuthorizationPermissions.TenantsRead);
        var isPlatformAdministrator = await platformAuthorization.IsPlatformAdministratorAsync(principalId, cancellationToken);
        if (!isPlatformAdministrator)
        {
            var tenantContext = new RequestContext(principalId, tenantId, Guid.Empty, current.Restriction);
            await authorization.EnsurePermissionAsync(tenantContext, AuthorizationPermissions.TenantsRead, cancellationToken);
        }
        var operationalWorkspace = await operationalTopology.GetTenantOperationsWorkspaceAsync(tenantId, cancellationToken);
        if (!isPlatformAdministrator)
            await authorization.EnsurePermissionAsync(
                new RequestContext(principalId, tenantId, operationalWorkspace.Id, current.Restriction),
                AuthorizationPermissions.WorkspacesRead,
                cancellationToken);
        return new(scopeRef, IdentityConsoleContextKind.Tenant,
            new RequestContext(principalId, tenantId, operationalWorkspace.Id, current.Restriction));
    }

    private static IReadOnlySet<string> ResolvePermissions(
        RequestContext context,
        bool isPlatformAdministrator,
        IReadOnlyList<TenantMembership> tenantMemberships,
        IReadOnlyList<WorkspaceMembership> workspaceMemberships,
        IReadOnlyList<RoleAssignment> assignments,
        IReadOnlyDictionary<Guid, RoleDefinition> roles,
        IReadOnlyList<Workspace> workspaces)
    {
        var hasTenantMembership = tenantMemberships.Any(value => value.TenantId == context.TenantId
            && value.Status == MembershipStatus.Active);
        var tenantOperations = workspaces.Any(value => value.Id == context.WorkspaceId
            && value.TenantId == context.TenantId
            && value.Kind == WorkspaceKind.TenantOperations);
        var hasWorkspaceMembership = tenantOperations
            ? hasTenantMembership
            : workspaceMemberships.Any(value => value.WorkspaceId == context.WorkspaceId
                && value.Status == MembershipStatus.Active);
        return PermissionAuthorizationService.ResolvePermissions(
            context,
            isPlatformAdministrator,
            hasTenantMembership,
            hasWorkspaceMembership,
            assignments,
            roles);
    }

    private static readonly IReadOnlySet<string> InstanceAdministrativePermissions = new HashSet<string>(
        [
            AuthorizationPermissions.TenantsRead,
            AuthorizationPermissions.RunsExecute,
            AuthorizationPermissions.RunsRead,
            AuthorizationPermissions.ResourcesRead,
            AuthorizationPermissions.ResourcesWrite,
            AuthorizationPermissions.ResourcesDelete,
            AuthorizationPermissions.AuthorizationRead,
            AuthorizationPermissions.AuthorizationWrite
        ], StringComparer.Ordinal);

    private static readonly IReadOnlySet<string> TenantAdministrativePermissions = new HashSet<string>(
        [
            AuthorizationPermissions.TenantsRead,
            AuthorizationPermissions.TenantsManage,
            AuthorizationPermissions.WorkspacesRead,
            AuthorizationPermissions.WorkspacesWrite,
            AuthorizationPermissions.WorkspacesDelete,
            AuthorizationPermissions.RunsExecute,
            AuthorizationPermissions.RunsRead,
            AuthorizationPermissions.ResourcesRead,
            AuthorizationPermissions.ResourcesWrite,
            AuthorizationPermissions.ResourcesDelete,
            AuthorizationPermissions.AuthorizationRead,
            AuthorizationPermissions.AuthorizationWrite
        ], StringComparer.Ordinal);
}

