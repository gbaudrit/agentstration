using Agentstration.Identity.Contracts;
using Agentstration.Resources;

namespace Agentstration.Identity;

public sealed class ScopedRoleService(IIdentityStore store, IScopedAuthorizationService authorization)
{
    public const string List = "role-definitions/list";
    public const string Create = "role-definitions/create";
    public const string Update = "role-definitions/update";
    public const string Grant = "role-assignments/grant";
    public const string Revoke = "role-assignments/revoke";

    public static IEnumerable<ScopedPermissionDefinition> Permissions =>
        new[] { List, Create, Update, Grant, Revoke }.Select(name => new ScopedPermissionDefinition(name,
            [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace],
            name == List ? AuthorizationPermissions.AuthorizationRead : AuthorizationPermissions.AuthorizationWrite));

    public async Task<IReadOnlyList<ScopedRole>> ListAsync(ResourceScopeRef scope, CancellationToken cancellationToken)
    {
        await authorization.EnsureAsync(List, scope, cancellationToken);
        var prefix = Prefix(scope);
        return (await store.ListRoleDefinitionsAsync(cancellationToken))
            .Where(role => !role.IsBuiltIn && role.Name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(role => Project(scope, role, prefix)).ToArray();
    }

    public async Task<ScopedRole> PutAsync(ResourceScopeRef scope, string name, PutScopedRole command, CancellationToken cancellationToken)
    {
        // Check the ability to manage roles before distinguishing an existing role from a new role.
        var effective = await authorization.ListEffectiveAsync(scope, cancellationToken);
        if (!effective.Contains(Create, StringComparer.Ordinal) && !effective.Contains(Update, StringComparer.Ordinal))
            throw new AuthorizationDeniedException(Create);
        ArgumentNullException.ThrowIfNull(command.DisplayName);
        ArgumentNullException.ThrowIfNull(command.Permissions);
        var key = Key(scope, name);
        var displayName = command.DisplayName.Trim();
        if (displayName.Length is < 2 or > 120 || command.Permissions.Count is < 1 or > 1000)
            throw new ArgumentException("A role requires a display name and between 1 and 1000 permissions.", nameof(command));
        var existing = await store.FindRoleDefinitionByNameAsync(key, cancellationToken);
        var permission = existing is null ? Create : Update;
        if (existing?.IsBuiltIn == true || !effective.Contains(permission, StringComparer.Ordinal))
            throw new AuthorizationDeniedException(permission);
        var requested = command.Permissions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        EnsureCanConfer(effective, requested);
        if (existing is not null)
            EnsureCanConfer(effective, existing.Permissions);
        var role = new RoleDefinition(existing?.Id ?? Guid.NewGuid(), key, displayName, requested, false);
        if (existing is null)
            await store.AddRoleDefinitionAsync(role, cancellationToken);
        else
            await store.UpdateRoleDefinitionAsync(role, cancellationToken);
        return Project(scope, role, Prefix(scope));
    }

    public async Task SetAssignmentAsync(ResourceScopeRef scope, string name, Guid principalId, bool granted, CancellationToken cancellationToken)
    {
        var effective = await authorization.ListEffectiveAsync(scope, cancellationToken);
        var permission = granted ? Grant : Revoke;
        if (!effective.Contains(permission, StringComparer.Ordinal))
            throw new AuthorizationDeniedException(permission);
        var role = await store.FindRoleDefinitionByNameAsync(Key(scope, name), cancellationToken);
        if (role is null || role.IsBuiltIn)
            throw new KeyNotFoundException("The role does not exist in the requested scope.");
        EnsureCanConfer(effective, role.Permissions);
        var tenantId = await FindTenantAsync(scope, cancellationToken);
        var assignments = await store.ListRoleAssignmentsAsync(tenantId, principalId, cancellationToken);
        var existing = assignments.SingleOrDefault(assignment => assignment.PrincipalType == PrincipalType.User
            && assignment.RoleDefinitionId == role.Id && assignment.Scope == scope.Value);
        if (granted && existing is null)
        {
            if (!await IsEligibleAsync(scope, tenantId, principalId, cancellationToken))
                throw new ArgumentException("The Principal is not an active member of the requested scope.", nameof(principalId));
            await store.AddRoleAssignmentAsync(new(Guid.NewGuid(), tenantId, principalId, PrincipalType.User, role.Id, scope.Value), cancellationToken);
        }
        else if (!granted && existing is not null)
            await store.RemoveRoleAssignmentAsync(existing.Id, cancellationToken);
    }

    private async Task<Guid> FindTenantAsync(ResourceScopeRef scope, CancellationToken cancellationToken) => scope.Kind switch
    {
        ResourceScopeKind.Instance => (await store.FindTenantByNameAsync(OperationalTopologyIdentities.SystemTenantName, cancellationToken))?.Id
            ?? throw new AuthorizationDeniedException(Grant),
        ResourceScopeKind.Tenant => scope.TargetId!.Value,
        _ => (await store.GetWorkspaceAsync(scope.TargetId!.Value, cancellationToken))?.TenantId
            ?? throw new AuthorizationDeniedException(Grant)
    };

    private async Task<bool> IsEligibleAsync(ResourceScopeRef scope, Guid tenantId, Guid principalId, CancellationToken cancellationToken)
    {
        if ((await store.GetPrincipalAsync(principalId, cancellationToken))?.Status != PrincipalStatus.Active)
            return false;
        return scope.Kind switch
        {
            ResourceScopeKind.Instance => true,
            ResourceScopeKind.Tenant => (await store.FindMembershipAsync(tenantId, principalId, cancellationToken))?.Status == MembershipStatus.Active,
            _ => (await store.FindWorkspaceMembershipAsync(scope.TargetId!.Value, principalId, cancellationToken))?.Status == MembershipStatus.Active
        };
    }

    private static void EnsureCanConfer(IReadOnlyList<string> effective, IReadOnlyCollection<string> permissions)
    {
        if (permissions.Any(permission => !effective.Contains(permission, StringComparer.Ordinal)))
            throw new AuthorizationDeniedException(Grant);
    }

    private static string Prefix(ResourceScopeRef scope) => $"{scope.Value}/roles/";

    private static string Key(ResourceScopeRef scope, string name)
    {
        if (name.Length is < 2 or > 64 || name.Any(character => !(char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-')))
            throw new ArgumentException("Role names must contain 2-64 lowercase letters, digits, or hyphens.", nameof(name));
        return Prefix(scope) + name;
    }

    private static ScopedRole Project(ResourceScopeRef scope, RoleDefinition role, string prefix) =>
        new(role.Id, scope, role.Name[prefix.Length..], role.DisplayName, role.Permissions);
}
