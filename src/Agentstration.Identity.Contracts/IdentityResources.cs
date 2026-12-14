using Agentstration.Resources;

namespace Agentstration.Identity.Contracts;

public enum TenantStatus { Active, Disabled }
public enum TenantKind { Standard = 0, System = 1 }
public enum WorkspaceStatus { Active = 0, Disabled = 1, Initializing = 2 }
public enum WorkspaceKind { Business = 0, InstanceOperations = 1, TenantOperations = 2 }
public enum PrincipalStatus { Active, Disabled }
public enum PrincipalKind { Human, Workload }
public enum MembershipStatus { Active, Suspended }
public enum PrincipalType { User, Group, ServicePrincipal }
public enum ThemePreference { System, Light, Dark }

public static class OfficialWorkspaceIdentities
{
    public const string AgentstrationAssistant = "agentstration-assistant";
    public const string AgentstrationAssistantDisplayName = "Agentstration Assistant";
}

public static class OperationalTopologyIdentities
{
    public const string SystemTenantName = "agentstration-system";
    public const string SystemTenantDisplayName = "Agentstration System";
    public const string InstanceOperationsWorkspaceName = "agentstration-instance-operations";
    public const string InstanceOperationsWorkspaceDisplayName = "Instance operations";
    public const string TenantOperationsWorkspaceName = "agentstration-tenant-operations";
    public const string TenantOperationsWorkspaceDisplayName = "Tenant operations";

    public static bool IsSystemTenant(Tenant tenant) => tenant.Kind == TenantKind.System;

    public static bool IsOperationalWorkspace(Workspace workspace) => workspace.Kind != WorkspaceKind.Business;

    public static bool IsReservedTenantName(string name) =>
        string.Equals(name, SystemTenantName, StringComparison.Ordinal);

    public static bool IsReservedWorkspaceName(string name) =>
        string.Equals(name, InstanceOperationsWorkspaceName, StringComparison.Ordinal)
        || string.Equals(name, TenantOperationsWorkspaceName, StringComparison.Ordinal);
}

public sealed record Tenant(
    Guid Id,
    string Name,
    string DisplayName,
    TenantStatus Status,
    DateTimeOffset CreatedAt,
    TenantKind Kind = TenantKind.Standard);

public sealed record Workspace(
    Guid Id,
    Guid TenantId,
    string Name,
    string DisplayName,
    WorkspaceStatus Status,
    DateTimeOffset CreatedAt,
    WorkspaceKind Kind = WorkspaceKind.Business);

public sealed record Principal(
    Guid Id,
    PrincipalKind Kind,
    string DisplayName,
    string? Email,
    PrincipalStatus Status,
    DateTimeOffset CreatedAt);

public sealed record PrincipalPreferences(
    Guid PrincipalId,
    ThemePreference Theme,
    DateTimeOffset UpdatedAt,
    string? Language = null,
    Guid? DefaultTenantId = null,
    Guid? DefaultWorkspaceId = null);

public sealed record ExternalIdentity(
    Guid Id,
    string Issuer,
    string Subject,
    Guid PrincipalId,
    DateTimeOffset LinkedAt);

public sealed record LocalIdentity(
    Guid AccountId,
    Guid PrincipalId,
    DateTimeOffset LinkedAt);

public sealed record PlatformAdministrator(
    Guid PrincipalId,
    DateTimeOffset GrantedAt);

public sealed record TenantMembership(
    Guid Id,
    Guid TenantId,
    Guid PrincipalId,
    MembershipStatus Status,
    DateTimeOffset JoinedAt);

public sealed record WorkspaceMembership(
    Guid Id,
    Guid WorkspaceId,
    Guid PrincipalId,
    MembershipStatus Status,
    DateTimeOffset JoinedAt);

public sealed record RoleDefinition(
    Guid Id,
    string Name,
    string DisplayName,
    IReadOnlyCollection<string> Permissions,
    bool IsBuiltIn);

public sealed record RoleAssignment(
    Guid Id,
    Guid TenantId,
    Guid PrincipalId,
    PrincipalType PrincipalType,
    Guid RoleDefinitionId,
    string Scope);

public static class AuthorizationPermissions
{
    public const string TenantsRead = "tenants/read";
    public const string TenantsManage = "tenants/manage";
    public const string WorkspacesRead = "workspaces/read";
    public const string WorkspacesWrite = "workspaces/write";
    public const string WorkspacesDelete = "workspaces/delete";
    public const string ResourcesRead = "resources/read";
    public const string ResourcesWrite = "resources/write";
    public const string ResourcesDelete = "resources/delete";
    public const string RunsRead = "runs/read";
    public const string RunsExecute = "runs/execute";
    public const string RunsDelete = "runs/delete";
    public const string ArtifactsInspect = "artifacts/inspect";
    public const string ArtifactsReadContent = "artifacts/read-content";
    public const string ArtifactsWrite = "artifacts/write";
    public const string ArtifactsManageRetention = "artifacts/manage-retention";
    public const string ArtifactsPurge = "artifacts/purge";
    public const string AuthorizationRead = "authorization/read";
    public const string AuthorizationWrite = "authorization/write";

    public static readonly IReadOnlyCollection<string> All =
    [
        TenantsRead, TenantsManage, WorkspacesRead, WorkspacesWrite, WorkspacesDelete,
        ResourcesRead, ResourcesWrite, ResourcesDelete, RunsRead, RunsExecute, RunsDelete,
        ArtifactsInspect, ArtifactsReadContent, ArtifactsWrite, ArtifactsManageRetention, ArtifactsPurge,
        AuthorizationRead, AuthorizationWrite
    ];
}

public static class AuthorizationScopes
{
    public static string Tenant(Guid tenantId) => $"/tenants/{tenantId:D}";
    public static string Workspace(Guid workspaceId) => $"/workspaces/{workspaceId:D}";
}

public sealed record RequestContext(
    Guid PrincipalId,
    Guid TenantId,
    Guid WorkspaceId,
    AuthorizationRestriction? Restriction = null)
{
    public Guid UserId => PrincipalId;
    public ResourceScopeRef? SignedDelegationScope { get; init; }
}
public enum ControlPlaneAccessMode
{
    Unavailable = 0,
    Workspace = 1,
    System = 2,
    Tenant = 3,
    Instance = 4,
    TenantAdministration = 5
}

public interface ILocalSessionValidator
{
    const string AccountClaim = "agentstration:local_account_id";
    const string VersionClaim = "agentstration:local_session_version";
    Task<bool> IsCurrentAsync(Guid principalId, string authenticationVersion, CancellationToken cancellationToken);
}

public interface ICurrentRequestContext
{
    bool IsInitialized { get; }
    Guid? ActorPrincipalId => IsInitialized ? Current.PrincipalId : null;
    AuthorizationRestriction? CredentialRestriction => IsInitialized ? Current.Restriction : null;
    ResourceScopeRef? SignedDelegationScope => IsInitialized ? Current.SignedDelegationScope : null;
    RequestContext Current { get; }
    ControlPlaneAccessMode AccessMode => IsInitialized ? ControlPlaneAccessMode.Workspace : ControlPlaneAccessMode.Unavailable;
}

public static class InstanceAdministrationScope
{
    public static void EnsureInstanceDelegation(this ICurrentRequestContext requestContext)
    {
        if (requestContext.SignedDelegationScope is { } scope && scope != ResourceScopeRef.Instance)
            throw new AuthorizationDeniedException("platform/admin");
    }
}

public sealed class UnavailableRequestContext : ICurrentRequestContext
{
    public bool IsInitialized => false;
    public ControlPlaneAccessMode AccessMode => ControlPlaneAccessMode.Unavailable;
    public RequestContext Current => throw new InvalidOperationException("No request context is available.");
}

public sealed class SystemOperationRequestContext : ICurrentRequestContext
{
    public bool IsInitialized => false;
    public ControlPlaneAccessMode AccessMode => ControlPlaneAccessMode.System;
    public RequestContext Current => throw new InvalidOperationException("System operations do not have a workspace request context.");
}

public interface IRequestContextScopeFactory
{
    IDisposable Push(RequestContext context);
    IDisposable PushInstance(RequestContext operationalContext);
    IDisposable PushTenantAdministration(RequestContext operationalContext);
    IDisposable PushTenant(Guid principalId, Guid tenantId, AuthorizationRestriction? restriction = null);
    IDisposable PushSystem();
}

public sealed class InstanceOperationRequestContext(Guid principalId) : ICurrentRequestContext
{
    public Guid PrincipalId { get; } = principalId != Guid.Empty
        ? principalId
        : throw new ArgumentException("An instance context requires a non-empty Principal ID.", nameof(principalId));
    public bool IsInitialized => false;
    public Guid? ActorPrincipalId => PrincipalId;
    public ControlPlaneAccessMode AccessMode => ControlPlaneAccessMode.Instance;
    public RequestContext Current => throw new InvalidOperationException("Instance operations do not have a workspace request context.");
}

public sealed class TenantOperationRequestContext(Guid principalId, Guid tenantId, AuthorizationRestriction? restriction = null) : ICurrentRequestContext
{
    public bool IsInitialized => false;
    public Guid? ActorPrincipalId => Current.PrincipalId;
    public ControlPlaneAccessMode AccessMode => ControlPlaneAccessMode.Tenant;
    public RequestContext Current { get; } = new(principalId, tenantId, Guid.Empty, restriction);
}

public sealed class TenantAdministrationRequestContext(Guid principalId, Guid tenantId) : ICurrentRequestContext
{
    public bool IsInitialized => false;
    public Guid? ActorPrincipalId => Current.PrincipalId;
    public ControlPlaneAccessMode AccessMode => ControlPlaneAccessMode.TenantAdministration;
    public RequestContext Current { get; } = new(principalId, tenantId, Guid.Empty);
}

public interface IPrincipalResolver
{
    Task<Principal?> ResolveAsync(string issuer, string subject, CancellationToken cancellationToken);
    Task<Principal?> ResolveLocalAsync(Guid accountId, CancellationToken cancellationToken);
}

public sealed record InitialPrincipalProvisioning(
    Guid AccountId,
    Guid PrincipalId,
    string DisplayName,
    string? Email);

public sealed record InitialPrincipalProvisioningResult(
    Principal Principal);

public interface IInitialPrincipalProvisioner
{
    Task<InitialPrincipalProvisioningResult> ProvisionAsync(InitialPrincipalProvisioning request, CancellationToken cancellationToken);
}

public sealed record InitialTopologyProvisioning(
    Guid PrincipalId,
    string TenantName,
    string TenantDisplayName,
    string WorkspaceName,
    string WorkspaceDisplayName);

public sealed record InitialTopologyProvisioningResult(Tenant Tenant, Workspace Workspace);

public interface IInitialTopologyProvisioner
{
    Task<InitialTopologyProvisioningResult> ProvisionAsync(InitialTopologyProvisioning request, CancellationToken cancellationToken);
}

public interface ILocalAccountPrincipalResolver
{
    Task<Principal?> ResolveByUserNameAsync(string userName, CancellationToken cancellationToken);
}

public sealed record LocalPrincipalProvisioning(
    Guid AccountId,
    Guid PrincipalId,
    Guid WorkspaceId,
    string Role,
    string DisplayName,
    string? Email);

public interface ILocalPrincipalProvisioner
{
    Task ValidateTargetWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken);
    Task<Principal> ProvisionAsync(LocalPrincipalProvisioning request, CancellationToken cancellationToken);
}

public interface IPlatformAuthorizationService
{
    Task<bool> IsPlatformAdministratorAsync(Guid principalId, CancellationToken cancellationToken);
}

public interface IPlatformAdministratorPolicy
{
    Task<IAsyncDisposable> AcquireDisableLeaseAsync(Guid principalId, CancellationToken cancellationToken);
}

public interface ILocalEnvironmentBootstrapper
{
    Task<RequestContext> EnsureInitializedAsync(CancellationToken cancellationToken);
}

public interface IWorkspaceProvisioner
{
    Task ProvisionAsync(Workspace workspace, CancellationToken cancellationToken);
}

public interface IOperationalTopologyProvisioner
{
    Task EnsureAllAsync(CancellationToken cancellationToken);
    Task<Workspace> EnsureTenantAsync(Tenant tenant, CancellationToken cancellationToken);
    Task<Workspace> GetInstanceOperationsWorkspaceAsync(CancellationToken cancellationToken);
    Task<Workspace> GetTenantOperationsWorkspaceAsync(Guid tenantId, CancellationToken cancellationToken);
}

public interface IAuthorizationService
{
    Task<IReadOnlySet<string>> GetPermissionsAsync(RequestContext context, CancellationToken cancellationToken);
    Task<bool> HasPermissionAsync(RequestContext context, string permission, CancellationToken cancellationToken);
    Task EnsurePermissionAsync(RequestContext context, string permission, CancellationToken cancellationToken);
}

public interface IIdentityStore
{
    Task<Tenant?> FindTenantByNameAsync(string name, CancellationToken cancellationToken);
    Task<Tenant?> GetTenantAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Tenant>> ListTenantsAsync(CancellationToken cancellationToken);
    Task AddTenantAsync(Tenant tenant, CancellationToken cancellationToken);
    Task<Workspace?> FindWorkspaceByNameAsync(Guid tenantId, string name, CancellationToken cancellationToken);
    Task<Workspace?> FindInstanceOperationsWorkspaceAsync(CancellationToken cancellationToken);
    Task<Workspace?> FindTenantOperationsWorkspaceAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<Workspace?> GetWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken);
    Task<Workspace?> GetWorkspaceAsync(Guid tenantId, Guid workspaceId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Workspace>> ListWorkspacesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Workspace>> ListWorkspacesAsync(Guid tenantId, CancellationToken cancellationToken);
    Task AddWorkspaceAsync(Workspace workspace, CancellationToken cancellationToken);
    Task UpdateWorkspaceAsync(Workspace workspace, CancellationToken cancellationToken);
    Task<Principal?> GetPrincipalAsync(Guid principalId, CancellationToken cancellationToken);
    Task AddPrincipalAsync(Principal principal, CancellationToken cancellationToken);
    Task UpdatePrincipalAsync(Principal principal, CancellationToken cancellationToken);
    Task<PrincipalPreferences?> GetPrincipalPreferencesAsync(Guid principalId, CancellationToken cancellationToken);
    Task UpsertPrincipalPreferencesAsync(PrincipalPreferences preferences, CancellationToken cancellationToken);
    Task<ExternalIdentity?> FindExternalIdentityAsync(string issuer, string subject, CancellationToken cancellationToken);
    Task<IReadOnlyList<ExternalIdentity>> ListExternalIdentitiesAsync(Guid principalId, CancellationToken cancellationToken);
    Task AddExternalIdentityAsync(ExternalIdentity externalIdentity, CancellationToken cancellationToken);
    Task RemoveExternalIdentityAsync(Guid principalId, Guid externalIdentityId, CancellationToken cancellationToken);
    Task<LocalIdentity?> FindLocalIdentityAsync(Guid accountId, CancellationToken cancellationToken);
    Task<LocalIdentity?> FindLocalIdentityByPrincipalAsync(Guid principalId, CancellationToken cancellationToken);
    Task<IReadOnlyList<LocalIdentity>> ListLocalIdentitiesAsync(CancellationToken cancellationToken);
    Task AddLocalIdentityAsync(LocalIdentity localIdentity, CancellationToken cancellationToken);
    Task<bool> IsPlatformAdministratorAsync(Guid principalId, CancellationToken cancellationToken);
    Task<PlatformAdministrator?> GetPlatformAdministratorAsync(Guid principalId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PlatformAdministrator>> ListPlatformAdministratorsAsync(CancellationToken cancellationToken);
    Task AddPlatformAdministratorAsync(PlatformAdministrator administrator, CancellationToken cancellationToken);
    Task RemovePlatformAdministratorAsync(Guid principalId, CancellationToken cancellationToken);
    Task<TenantMembership?> FindMembershipAsync(Guid tenantId, Guid principalId, CancellationToken cancellationToken);
    Task<IReadOnlyList<TenantMembership>> ListMembershipsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<IReadOnlyList<TenantMembership>> ListTenantMembershipsAsync(Guid principalId, CancellationToken cancellationToken);
    Task AddMembershipAsync(TenantMembership membership, CancellationToken cancellationToken);
    Task<WorkspaceMembership?> FindWorkspaceMembershipAsync(Guid workspaceId, Guid principalId, CancellationToken cancellationToken);
    Task<IReadOnlyList<WorkspaceMembership>> ListWorkspaceMembershipsAsync(Guid principalId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Guid>> ListActiveWorkspaceMembershipIdsAsync(Guid tenantId, Guid principalId, CancellationToken cancellationToken);
    Task<IReadOnlyList<WorkspaceMembership>> ListWorkspaceMembersAsync(Guid workspaceId, CancellationToken cancellationToken);
    Task AddWorkspaceMembershipAsync(WorkspaceMembership membership, CancellationToken cancellationToken);
    Task UpdateWorkspaceMembershipAsync(WorkspaceMembership membership, CancellationToken cancellationToken);
    Task RemoveWorkspaceMembershipAsync(Guid membershipId, CancellationToken cancellationToken);
    Task<RoleDefinition?> FindRoleDefinitionByNameAsync(string name, CancellationToken cancellationToken);
    Task<RoleDefinition?> GetRoleDefinitionAsync(Guid roleDefinitionId, CancellationToken cancellationToken);
    Task<IReadOnlyList<RoleDefinition>> ListRoleDefinitionsAsync(CancellationToken cancellationToken);
    Task AddRoleDefinitionAsync(RoleDefinition roleDefinition, CancellationToken cancellationToken);
    Task UpdateRoleDefinitionAsync(RoleDefinition roleDefinition, CancellationToken cancellationToken);
    Task<IReadOnlyList<RoleAssignment>> ListRoleAssignmentsAsync(Guid tenantId, Guid principalId, CancellationToken cancellationToken);
    Task<IReadOnlyList<RoleAssignment>> ListRoleAssignmentsAsync(Guid principalId, CancellationToken cancellationToken);
    Task<IReadOnlyList<(RoleAssignment Assignment, RoleDefinition Role)>> ListAssignedRolesAsync(
        Guid principalId, Guid? tenantId, IReadOnlyCollection<string>? scopes, CancellationToken cancellationToken);
    Task<IReadOnlyList<RoleDefinition>> ListScopedRoleDefinitionsAsync(string namePrefix, CancellationToken cancellationToken);
    Task AddRoleAssignmentAsync(RoleAssignment roleAssignment, CancellationToken cancellationToken);
    Task RemoveRoleAssignmentAsync(Guid roleAssignmentId, CancellationToken cancellationToken);
}

public sealed class AuthorizationDeniedException(string permission)
    : Exception($"The current principal does not have permission '{permission}'.");
