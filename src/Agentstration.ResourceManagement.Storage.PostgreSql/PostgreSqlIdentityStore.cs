using System.Data;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

internal sealed class TenantRow { public Guid Id { get; set; } public required string Name { get; set; } public required string DisplayName { get; set; } public TenantStatus Status { get; set; } public TenantKind Kind { get; set; } public DateTimeOffset CreatedAt { get; set; } }
internal sealed class WorkspaceRow { public Guid Id { get; set; } public Guid TenantId { get; set; } public required string Name { get; set; } public required string DisplayName { get; set; } public WorkspaceStatus Status { get; set; } public WorkspaceKind Kind { get; set; } public DateTimeOffset CreatedAt { get; set; } }
internal sealed class PrincipalRow { public Guid Id { get; set; } public string? LegacyExternalSubject { get; set; } public PrincipalKind Kind { get; set; } public required string DisplayName { get; set; } public string? Email { get; set; } public PrincipalStatus Status { get; set; } public DateTimeOffset CreatedAt { get; set; } }
internal sealed class PrincipalPreferencesRow { public Guid PrincipalId { get; set; } public required string PreferencesJson { get; set; } public DateTimeOffset UpdatedAt { get; set; } }
internal sealed class ExternalIdentityRow { public Guid Id { get; set; } public required string Issuer { get; set; } public required string Subject { get; set; } public Guid PrincipalId { get; set; } public DateTimeOffset LinkedAt { get; set; } }
internal sealed class LocalIdentityRow { public Guid AccountId { get; set; } public Guid PrincipalId { get; set; } public DateTimeOffset LinkedAt { get; set; } }
internal sealed class PlatformAdministratorRow { public Guid PrincipalId { get; set; } public DateTimeOffset GrantedAt { get; set; } }
internal sealed class TenantMembershipRow { public Guid Id { get; set; } public Guid TenantId { get; set; } public Guid PrincipalId { get; set; } public MembershipStatus Status { get; set; } public DateTimeOffset JoinedAt { get; set; } }
internal sealed class WorkspaceMembershipRow { public Guid Id { get; set; } public Guid WorkspaceId { get; set; } public Guid PrincipalId { get; set; } public MembershipStatus Status { get; set; } public DateTimeOffset JoinedAt { get; set; } }
internal sealed class RoleDefinitionRow { public Guid Id { get; set; } public required string Name { get; set; } public required string DisplayName { get; set; } public required string PermissionsJson { get; set; } public bool IsBuiltIn { get; set; } }
internal sealed class RoleAssignmentRow { public Guid Id { get; set; } public Guid TenantId { get; set; } public Guid PrincipalId { get; set; } public PrincipalType PrincipalType { get; set; } public Guid RoleDefinitionId { get; set; } public required string Scope { get; set; } }
internal sealed class SecurityAuditRow { public Guid Id { get; set; } public required string Action { get; set; } public SecurityAuditOutcome Outcome { get; set; } public Guid? ActorPrincipalId { get; set; } public Guid? TargetPrincipalId { get; set; } public Guid? TargetAccountId { get; set; } public Guid? TenantId { get; set; } public Guid? WorkspaceId { get; set; } public string? ReasonCode { get; set; } public string? CorrelationId { get; set; } public long OccurredAtUtcTicks { get; set; } }
internal sealed class PersonalAccessTokenRow { public Guid Id { get; set; } public Guid PrincipalId { get; set; } public Guid WorkspaceId { get; set; } public required string Name { get; set; } public required string TokenPrefix { get; set; } public required byte[] SecretHash { get; set; } public required string PermissionsJson { get; set; } public DateTimeOffset CreatedAt { get; set; } public DateTimeOffset ExpiresAt { get; set; } public DateTimeOffset? LastUsedAt { get; set; } public DateTimeOffset? RevokedAt { get; set; } }

internal static class IdentityModel
{
    public static void ConfigureIdentityModel(this ModelBuilder modelBuilder)
    {
        var tenant = modelBuilder.Entity<TenantRow>(); tenant.ToTable("Tenants"); tenant.HasKey(x => x.Id); tenant.HasIndex(x => x.Name).IsUnique(); tenant.HasIndex(x => x.Kind).IsUnique().HasFilter("\"Kind\" = 1");
        var workspace = modelBuilder.Entity<WorkspaceRow>(); workspace.ToTable("Workspaces"); workspace.HasKey(x => x.Id); workspace.HasIndex(x => new { x.TenantId, x.Name }).IsUnique(); workspace.HasIndex(x => x.Kind).IsUnique().HasFilter("\"Kind\" = 1"); workspace.HasIndex(x => new { x.TenantId, x.Kind }).IsUnique().HasFilter("\"Kind\" = 2"); workspace.HasOne<TenantRow>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        var principal = modelBuilder.Entity<PrincipalRow>(); principal.ToTable("Users"); principal.HasKey(x => x.Id); principal.Property(x => x.LegacyExternalSubject).HasColumnName("ExternalSubject");
        var preferences = modelBuilder.Entity<PrincipalPreferencesRow>(); preferences.ToTable("PrincipalPreferences"); preferences.HasKey(x => x.PrincipalId); preferences.HasOne<PrincipalRow>().WithOne().HasForeignKey<PrincipalPreferencesRow>(x => x.PrincipalId).OnDelete(DeleteBehavior.Cascade);
        var externalIdentity = modelBuilder.Entity<ExternalIdentityRow>(); externalIdentity.ToTable("ExternalIdentities"); externalIdentity.HasKey(x => x.Id); externalIdentity.HasIndex(x => new { x.Issuer, x.Subject }).IsUnique(); externalIdentity.HasIndex(x => x.PrincipalId); externalIdentity.HasOne<PrincipalRow>().WithMany().HasForeignKey(x => x.PrincipalId).OnDelete(DeleteBehavior.Cascade);
        var localIdentity = modelBuilder.Entity<LocalIdentityRow>(); localIdentity.ToTable("LocalIdentities"); localIdentity.HasKey(x => x.AccountId); localIdentity.HasIndex(x => x.PrincipalId).IsUnique(); localIdentity.HasOne<PrincipalRow>().WithMany().HasForeignKey(x => x.PrincipalId).OnDelete(DeleteBehavior.Cascade);
        var platformAdministrator = modelBuilder.Entity<PlatformAdministratorRow>(); platformAdministrator.ToTable("PlatformAdministrators"); platformAdministrator.HasKey(x => x.PrincipalId); platformAdministrator.HasOne<PrincipalRow>().WithMany().HasForeignKey(x => x.PrincipalId).OnDelete(DeleteBehavior.Cascade);
        var membership = modelBuilder.Entity<TenantMembershipRow>(); membership.ToTable("TenantMemberships"); membership.HasKey(x => x.Id); membership.Property(x => x.PrincipalId).HasColumnName("UserId"); membership.HasIndex(x => new { x.TenantId, x.PrincipalId }).IsUnique(); membership.HasOne<TenantRow>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade); membership.HasOne<PrincipalRow>().WithMany().HasForeignKey(x => x.PrincipalId).OnDelete(DeleteBehavior.Cascade);
        var workspaceMembership = modelBuilder.Entity<WorkspaceMembershipRow>(); workspaceMembership.ToTable("WorkspaceMemberships"); workspaceMembership.HasKey(x => x.Id); workspaceMembership.HasIndex(x => new { x.WorkspaceId, x.PrincipalId }).IsUnique(); workspaceMembership.HasIndex(x => x.PrincipalId); workspaceMembership.HasOne<WorkspaceRow>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade); workspaceMembership.HasOne<PrincipalRow>().WithMany().HasForeignKey(x => x.PrincipalId).OnDelete(DeleteBehavior.Cascade);
        var role = modelBuilder.Entity<RoleDefinitionRow>(); role.ToTable("RoleDefinitions"); role.HasKey(x => x.Id); role.HasIndex(x => x.Name).IsUnique();
        var assignment = modelBuilder.Entity<RoleAssignmentRow>(); assignment.ToTable("RoleAssignments"); assignment.HasKey(x => x.Id); assignment.HasIndex(x => new { x.TenantId, x.PrincipalId }); assignment.HasIndex(x => new { x.TenantId, x.Scope }); assignment.HasIndex(x => new { x.TenantId, x.PrincipalId, x.RoleDefinitionId, x.Scope }).IsUnique();
        var audit = modelBuilder.Entity<SecurityAuditRow>(); audit.ToTable("SecurityAuditEvents"); audit.HasKey(x => x.Id); audit.Property(x => x.Action).HasMaxLength(128); audit.Property(x => x.ReasonCode).HasMaxLength(64); audit.Property(x => x.CorrelationId).HasMaxLength(64); audit.HasIndex(x => new { x.OccurredAtUtcTicks, x.Id }); audit.HasIndex(x => x.Action); audit.HasIndex(x => x.ActorPrincipalId); audit.HasIndex(x => x.TargetPrincipalId);
        var personalAccessToken = modelBuilder.Entity<PersonalAccessTokenRow>(); personalAccessToken.ToTable("PersonalAccessTokens"); personalAccessToken.HasKey(x => x.Id); personalAccessToken.Property(x => x.Name).HasMaxLength(80); personalAccessToken.Property(x => x.TokenPrefix).HasMaxLength(48); personalAccessToken.HasIndex(x => x.TokenPrefix).IsUnique(); personalAccessToken.HasIndex(x => x.PrincipalId); personalAccessToken.HasIndex(x => x.WorkspaceId); personalAccessToken.HasIndex(x => x.ExpiresAt); personalAccessToken.HasOne<PrincipalRow>().WithMany().HasForeignKey(x => x.PrincipalId).OnDelete(DeleteBehavior.Cascade); personalAccessToken.HasOne<WorkspaceRow>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}
public sealed class PostgreSqlIdentityStore(IDbContextFactory<ResourceManagementDbContext> contextFactory) : IIdentityStore, ISecurityAuditStore, IPersonalAccessTokenStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public async Task<Tenant?> FindTenantByNameAsync(string name, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.Tenants.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, token)); }
    public async Task<Tenant?> GetTenantAsync(Guid id, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.Tenants.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token)); }
    public async Task<IReadOnlyList<Tenant>> ListTenantsAsync(CancellationToken token) { await using var db = await CreateAsync(token); return (await db.Tenants.AsNoTracking().OrderBy(x => x.Name).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public async Task AddTenantAsync(Tenant x, CancellationToken token)
    {
        await using var db = await CreateAsync(token);
        var parent = await db.ResourceScopes.SingleAsync(value => value.Ref == ResourceScopeRef.Instance.Value, token);
        db.Tenants.Add(new() { Id = x.Id, Name = x.Name, DisplayName = x.DisplayName, Status = x.Status, Kind = x.Kind, CreatedAt = x.CreatedAt });
        db.ResourceScopes.Add(new() { Ref = ResourceScopeRef.Tenant(x.Id).Value, Kind = "tenant", TargetKey = x.Id.ToString("D"), ParentScopeId = parent.Id });
        await SaveAsync(db, token);
    }
    public async Task<Workspace?> FindWorkspaceByNameAsync(Guid tenantId, string name, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Name == name, token)); }
    public async Task<Workspace?> FindInstanceOperationsWorkspaceAsync(CancellationToken token)
    {
        await using var db = await CreateAsync(token);
        return Map(await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(
            workspace => workspace.Kind == WorkspaceKind.InstanceOperations, token));
    }

    public async Task<Workspace?> FindTenantOperationsWorkspaceAsync(Guid tenantId, CancellationToken token)
    {
        await using var db = await CreateAsync(token);
        return Map(await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(
            workspace => workspace.TenantId == tenantId && workspace.Kind == WorkspaceKind.TenantOperations, token));
    }

    public async Task<Workspace?> GetWorkspaceAsync(Guid id, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token)); }
    public async Task<Workspace?> GetWorkspaceAsync(Guid tenantId, Guid id, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, token)); }
    public async Task<IReadOnlyList<Workspace>> ListWorkspacesAsync(CancellationToken token) { await using var db = await CreateAsync(token); return (await db.Workspaces.AsNoTracking().OrderBy(x => x.TenantId).ThenBy(x => x.Name).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public async Task<IReadOnlyList<Workspace>> ListWorkspacesAsync(Guid tenantId, CancellationToken token) { await using var db = await CreateAsync(token); return (await db.Workspaces.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Name).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public async Task AddWorkspaceAsync(Workspace x, CancellationToken token)
    {
        await using var db = await CreateAsync(token);
        var parentRef = ResourceScopeRef.Tenant(x.TenantId).Value;
        var parent = await db.ResourceScopes.SingleOrDefaultAsync(value => value.Ref == parentRef, token)
            ?? throw new InvalidOperationException($"Tenant scope '{parentRef}' does not exist.");
        db.Workspaces.Add(new() { Id = x.Id, TenantId = x.TenantId, Name = x.Name, DisplayName = x.DisplayName, Status = x.Status, Kind = x.Kind, CreatedAt = x.CreatedAt });
        db.ResourceScopes.Add(new() { Ref = ResourceScopeRef.Workspace(x.Id).Value, Kind = "workspace", TargetKey = x.Id.ToString("D"), ParentScopeId = parent.Id });
        await SaveAsync(db, token);
    }
    public async Task UpdateWorkspaceAsync(Workspace x, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.Workspaces.SingleOrDefaultAsync(value => value.Id == x.Id && value.TenantId == x.TenantId, token) ?? throw new KeyNotFoundException($"Workspace '{x.Id:D}' was not found."); row.Name = x.Name; row.DisplayName = x.DisplayName; row.Status = x.Status; await SaveAsync(db, token); }
    public async Task<Principal?> GetPrincipalAsync(Guid id, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.Principals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token)); }
    public Task AddPrincipalAsync(Principal x, CancellationToken token) => AddAsync(db => db.Principals.Add(new() { Id = x.Id, Kind = x.Kind, DisplayName = x.DisplayName, Email = x.Email, Status = x.Status, CreatedAt = x.CreatedAt }), token);
    public async Task UpdatePrincipalAsync(Principal x, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.Principals.SingleOrDefaultAsync(value => value.Id == x.Id, token) ?? throw new KeyNotFoundException($"Principal '{x.Id}' was not found."); row.Kind = x.Kind; row.DisplayName = x.DisplayName; row.Email = x.Email; row.Status = x.Status; try { await db.SaveChangesAsync(token); } catch (DbUpdateException ex) { throw new ResourceConcurrencyException(ex.InnerException?.Message ?? ex.Message); } }
    public async Task<PrincipalPreferences?> GetPrincipalPreferencesAsync(Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.PrincipalPreferences.AsNoTracking().SingleOrDefaultAsync(x => x.PrincipalId == principalId, token); if (row is null) return null; var value = JsonSerializer.Deserialize<PersistedPrincipalPreferences>(row.PreferencesJson, JsonOptions) ?? throw new InvalidOperationException($"Preferences for Principal '{principalId:D}' are invalid."); return new PrincipalPreferences(row.PrincipalId, value.Theme, row.UpdatedAt, value.Language, value.DefaultTenantId, value.DefaultWorkspaceId); }
    public async Task UpsertPrincipalPreferencesAsync(PrincipalPreferences preferences, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.PrincipalPreferences.SingleOrDefaultAsync(x => x.PrincipalId == preferences.PrincipalId, token); var json = JsonSerializer.Serialize(new PersistedPrincipalPreferences(preferences.Theme, preferences.Language, preferences.DefaultTenantId, preferences.DefaultWorkspaceId), JsonOptions); if (row is null) db.PrincipalPreferences.Add(new() { PrincipalId = preferences.PrincipalId, PreferencesJson = json, UpdatedAt = preferences.UpdatedAt }); else { row.PreferencesJson = json; row.UpdatedAt = preferences.UpdatedAt; } try { await db.SaveChangesAsync(token); } catch (DbUpdateException ex) { throw new ResourceConcurrencyException(ex.InnerException?.Message ?? ex.Message); } }
    public async Task<ExternalIdentity?> FindExternalIdentityAsync(string issuer, string subject, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.ExternalIdentities.AsNoTracking().SingleOrDefaultAsync(x => x.Issuer == issuer && x.Subject == subject, token)); }
    public async Task<IReadOnlyList<ExternalIdentity>> ListExternalIdentitiesAsync(Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); return (await db.ExternalIdentities.AsNoTracking().Where(x => x.PrincipalId == principalId).OrderBy(x => x.Issuer).ThenBy(x => x.Subject).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public Task AddExternalIdentityAsync(ExternalIdentity x, CancellationToken token) => AddAsync(db => db.ExternalIdentities.Add(new() { Id = x.Id, Issuer = x.Issuer, Subject = x.Subject, PrincipalId = x.PrincipalId, LinkedAt = x.LinkedAt }), token);
    public async Task RemoveExternalIdentityAsync(Guid principalId, Guid externalIdentityId, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.ExternalIdentities.SingleOrDefaultAsync(x => x.PrincipalId == principalId && x.Id == externalIdentityId, token); if (row is null) return; db.ExternalIdentities.Remove(row); await db.SaveChangesAsync(token); }
    public async Task<LocalIdentity?> FindLocalIdentityAsync(Guid accountId, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.LocalIdentities.AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == accountId, token)); }
    public async Task<LocalIdentity?> FindLocalIdentityByPrincipalAsync(Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.LocalIdentities.AsNoTracking().SingleOrDefaultAsync(x => x.PrincipalId == principalId, token)); }
    public async Task<IReadOnlyList<LocalIdentity>> ListLocalIdentitiesAsync(CancellationToken token) { await using var db = await CreateAsync(token); return (await db.LocalIdentities.AsNoTracking().OrderBy(x => x.AccountId).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public Task AddLocalIdentityAsync(LocalIdentity x, CancellationToken token) => AddAsync(db => db.LocalIdentities.Add(new() { AccountId = x.AccountId, PrincipalId = x.PrincipalId, LinkedAt = x.LinkedAt }), token);
    public async Task<bool> IsPlatformAdministratorAsync(Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); return await db.PlatformAdministrators.AsNoTracking().AnyAsync(x => x.PrincipalId == principalId, token); }
    public async Task<PlatformAdministrator?> GetPlatformAdministratorAsync(Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.PlatformAdministrators.AsNoTracking().SingleOrDefaultAsync(x => x.PrincipalId == principalId, token)); }
    public async Task<IReadOnlyList<PlatformAdministrator>> ListPlatformAdministratorsAsync(CancellationToken token) { await using var db = await CreateAsync(token); return (await db.PlatformAdministrators.AsNoTracking().ToArrayAsync(token)).OrderBy(x => x.GrantedAt).Select(x => Map(x)!).ToArray(); }
    public Task AddPlatformAdministratorAsync(PlatformAdministrator x, CancellationToken token) => AddAsync(db => db.PlatformAdministrators.Add(new() { PrincipalId = x.PrincipalId, GrantedAt = x.GrantedAt }), token);
    public async Task RemovePlatformAdministratorAsync(Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.PlatformAdministrators.SingleOrDefaultAsync(x => x.PrincipalId == principalId, token); if (row is null) return; db.PlatformAdministrators.Remove(row); await db.SaveChangesAsync(token); }
    public async Task<TenantMembership?> FindMembershipAsync(Guid tenantId, Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.TenantMemberships.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.PrincipalId == principalId, token)); }
    public async Task<IReadOnlyList<TenantMembership>> ListMembershipsAsync(Guid tenantId, CancellationToken token) { await using var db = await CreateAsync(token); return (await db.TenantMemberships.AsNoTracking().Where(x => x.TenantId == tenantId).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public async Task<IReadOnlyList<TenantMembership>> ListTenantMembershipsAsync(Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); return (await db.TenantMemberships.AsNoTracking().Where(x => x.PrincipalId == principalId).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public Task AddMembershipAsync(TenantMembership x, CancellationToken token) => AddAsync(db => db.TenantMemberships.Add(new() { Id = x.Id, TenantId = x.TenantId, PrincipalId = x.PrincipalId, Status = x.Status, JoinedAt = x.JoinedAt }), token);
    public async Task<WorkspaceMembership?> FindWorkspaceMembershipAsync(Guid workspaceId, Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.WorkspaceMemberships.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.PrincipalId == principalId, token)); }
    public async Task<IReadOnlyList<WorkspaceMembership>> ListWorkspaceMembershipsAsync(Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); return (await db.WorkspaceMemberships.AsNoTracking().Where(x => x.PrincipalId == principalId).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public async Task<IReadOnlyList<Guid>> ListActiveWorkspaceMembershipIdsAsync(Guid tenantId, Guid principalId, CancellationToken token)
    {
        await using var db = await CreateAsync(token);
        return await (from membership in db.WorkspaceMemberships
                      join workspace in db.Workspaces on membership.WorkspaceId equals workspace.Id
                      where workspace.TenantId == tenantId && membership.PrincipalId == principalId
                          && membership.Status == MembershipStatus.Active
                      select membership.WorkspaceId).ToArrayAsync(token);
    }
    public async Task<IReadOnlyList<WorkspaceMembership>> ListWorkspaceMembersAsync(Guid workspaceId, CancellationToken token) { await using var db = await CreateAsync(token); return (await db.WorkspaceMemberships.AsNoTracking().Where(x => x.WorkspaceId == workspaceId).ToArrayAsync(token)).OrderBy(x => x.JoinedAt).Select(x => Map(x)!).ToArray(); }
    public Task AddWorkspaceMembershipAsync(WorkspaceMembership x, CancellationToken token) => AddAsync(db => db.WorkspaceMemberships.Add(new() { Id = x.Id, WorkspaceId = x.WorkspaceId, PrincipalId = x.PrincipalId, Status = x.Status, JoinedAt = x.JoinedAt }), token);
    public async Task UpdateWorkspaceMembershipAsync(WorkspaceMembership x, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.WorkspaceMemberships.SingleAsync(value => value.Id == x.Id, token); row.Status = x.Status; await db.SaveChangesAsync(token); }
    public async Task RemoveWorkspaceMembershipAsync(Guid id, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.WorkspaceMemberships.SingleOrDefaultAsync(value => value.Id == id, token); if (row is null) return; db.WorkspaceMemberships.Remove(row); await db.SaveChangesAsync(token); }
    public async Task<RoleDefinition?> FindRoleDefinitionByNameAsync(string name, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.RoleDefinitions.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, token)); }
    public async Task<RoleDefinition?> GetRoleDefinitionAsync(Guid id, CancellationToken token) { await using var db = await CreateAsync(token); return Map(await db.RoleDefinitions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token)); }
    public async Task<IReadOnlyList<RoleDefinition>> ListRoleDefinitionsAsync(CancellationToken token) { await using var db = await CreateAsync(token); return (await db.RoleDefinitions.AsNoTracking().OrderBy(x => x.Name).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public Task AddRoleDefinitionAsync(RoleDefinition x, CancellationToken token) => AddAsync(db => db.RoleDefinitions.Add(new() { Id = x.Id, Name = x.Name, DisplayName = x.DisplayName, PermissionsJson = JsonSerializer.Serialize(x.Permissions, JsonOptions), IsBuiltIn = x.IsBuiltIn }), token);
    public async Task UpdateRoleDefinitionAsync(RoleDefinition x, CancellationToken token)
    {
        await using var db = await contextFactory.CreateDbContextAsync(token);
        var entity = await db.RoleDefinitions.SingleAsync(value => value.Id == x.Id, token);
        entity.Name = x.Name;
        entity.DisplayName = x.DisplayName;
        entity.PermissionsJson = JsonSerializer.Serialize(x.Permissions, JsonOptions);
        entity.IsBuiltIn = x.IsBuiltIn;
        await db.SaveChangesAsync(token);
    }
    public async Task<IReadOnlyList<RoleAssignment>> ListRoleAssignmentsAsync(Guid tenantId, Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); return (await db.RoleAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && x.PrincipalId == principalId).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public async Task<IReadOnlyList<RoleAssignment>> ListRoleAssignmentsAsync(Guid principalId, CancellationToken token) { await using var db = await CreateAsync(token); return (await db.RoleAssignments.AsNoTracking().Where(x => x.PrincipalId == principalId).ToArrayAsync(token)).Select(x => Map(x)!).ToArray(); }
    public async Task<IReadOnlyList<(RoleAssignment Assignment, RoleDefinition Role)>> ListAssignedRolesAsync(
        Guid principalId, Guid? tenantId, IReadOnlyCollection<string>? scopes, CancellationToken token)
    {
        await using var db = await CreateAsync(token);
        var assignments = db.RoleAssignments.AsNoTracking().Where(row => row.PrincipalId == principalId && row.PrincipalType == PrincipalType.User);
        if (tenantId is { } tenant) assignments = assignments.Where(row => row.TenantId == tenant);
        if (scopes is not null) assignments = assignments.Where(row => scopes.Contains(row.Scope));
        var grants = await (from assignment in assignments
                            join role in db.RoleDefinitions.AsNoTracking() on assignment.RoleDefinitionId equals role.Id
                            select new { assignment, role }).ToArrayAsync(token);
        return grants.Select(grant => (Map(grant.assignment)!, Map(grant.role)!)).ToArray();
    }

    public async Task<IReadOnlyList<RoleDefinition>> ListScopedRoleDefinitionsAsync(string namePrefix, CancellationToken token)
    {
        await using var db = await CreateAsync(token);
        var roles = await db.RoleDefinitions.AsNoTracking()
            .Where(role => !role.IsBuiltIn && role.Name.StartsWith(namePrefix))
            .OrderBy(role => role.Name).ToArrayAsync(token);
        return roles.Select(role => Map(role)!).ToArray();
    }

    public Task AddRoleAssignmentAsync(RoleAssignment x, CancellationToken token) => AddAsync(db => db.RoleAssignments.Add(new() { Id = x.Id, TenantId = x.TenantId, PrincipalId = x.PrincipalId, PrincipalType = x.PrincipalType, RoleDefinitionId = x.RoleDefinitionId, Scope = x.Scope }), token);
    public async Task RemoveRoleAssignmentAsync(Guid id, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.RoleAssignments.SingleOrDefaultAsync(value => value.Id == id, token); if (row is null) return; db.RoleAssignments.Remove(row); await db.SaveChangesAsync(token); }
    public Task AppendAsync(SecurityAuditEvent x, CancellationToken token) => AddAsync(db => db.SecurityAuditEvents.Add(new() { Id = x.Id, Action = x.Action, Outcome = x.Outcome, ActorPrincipalId = x.ActorPrincipalId, TargetPrincipalId = x.TargetPrincipalId, TargetAccountId = x.TargetAccountId, TenantId = x.TenantId, WorkspaceId = x.WorkspaceId, ReasonCode = x.ReasonCode, CorrelationId = x.CorrelationId, OccurredAtUtcTicks = x.OccurredAt.UtcTicks }), token);
    public async Task<IReadOnlyList<SecurityAuditEvent>> ListLatestAsync(int limit, CancellationToken token) { await using var db = await CreateAsync(token); return (await db.SecurityAuditEvents.AsNoTracking().OrderByDescending(x => x.OccurredAtUtcTicks).ThenByDescending(x => x.Id).Take(Math.Clamp(limit, 1, 200)).ToArrayAsync(token)).Select(Map).ToArray(); }
    public async Task<PersonalAccessTokenCredential?> GetCredentialAsync(Guid tokenId, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.PersonalAccessTokens.AsNoTracking().SingleOrDefaultAsync(x => x.Id == tokenId, token); return row is null ? null : new PersonalAccessTokenCredential(Map(row), row.SecretHash.ToArray()); }
    public async Task<IReadOnlyList<PersonalAccessToken>> ListAsync(Guid principalId, CancellationToken token, Guid? workspaceId = null)
    {
        await using var db = await CreateAsync(token);
        return (await db.PersonalAccessTokens.AsNoTracking()
            .Where(x => x.PrincipalId == principalId && (workspaceId == null || x.WorkspaceId == workspaceId)).ToArrayAsync(token)).OrderByDescending(x => x.CreatedAt).Select(Map).ToArray();
    }
    public Task AddAsync(PersonalAccessTokenCredential credential, CancellationToken token) =>
        AddAsync(db => db.PersonalAccessTokens.Add(ToRow(credential)), token);

    public Task<bool> ReplaceAsync(Guid tokenId, PersonalAccessTokenCredential replacement, CancellationToken token) =>
        MutatePersonalAccessTokensAsync(replacement.Token.PrincipalId, async db =>
        {
            var next = replacement.Token;
            var retired = await db.PersonalAccessTokens.Where(row => row.Id == tokenId
                    && row.PrincipalId == next.PrincipalId && row.WorkspaceId == next.WorkspaceId
                    && row.RevokedAt == null && row.ExpiresAt == next.ExpiresAt)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.RevokedAt, next.CreatedAt), token);
            if (retired != 1)
            {
                // A failed commit acknowledgment can retry a replacement that already committed.
                var persistedHash = await db.PersonalAccessTokens
                    .Where(row => row.Id == next.Id && row.PrincipalId == next.PrincipalId && row.WorkspaceId == next.WorkspaceId)
                    .Select(row => row.SecretHash).SingleOrDefaultAsync(token);
                return persistedHash is not null && persistedHash.AsSpan().SequenceEqual(replacement.SecretHash);
            }
            db.PersonalAccessTokens.Add(ToRow(replacement));
            await db.SaveChangesAsync(token);
            return true;
        }, token);

    private static PersonalAccessTokenRow ToRow(PersonalAccessTokenCredential credential)
    {
        var value = credential.Token;
        return new PersonalAccessTokenRow
        {
            Id = value.Id,
            PrincipalId = value.PrincipalId,
            WorkspaceId = value.WorkspaceId,
            Name = value.Name,
            TokenPrefix = value.TokenPrefix,
            SecretHash = credential.SecretHash.ToArray(),
            PermissionsJson = JsonSerializer.Serialize(new PersonalAccessTokenGrants(value.LogicalScope, value.Permissions, value.ParentTokenId, value.BootstrapManaged), JsonOptions),
            CreatedAt = value.CreatedAt,
            ExpiresAt = value.ExpiresAt,
            LastUsedAt = value.LastUsedAt,
            RevokedAt = value.RevokedAt
        };
    }
    public async Task<bool> RevokeAsync(Guid tokenId, Guid principalId, DateTimeOffset revokedAt, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.PersonalAccessTokens.SingleOrDefaultAsync(x => x.Id == tokenId && x.PrincipalId == principalId, token); if (row is null) return false; if (row.RevokedAt is null) { row.RevokedAt = revokedAt; await db.SaveChangesAsync(token); } return true; }
    public async Task<int> RevokeAllAsync(Guid principalId, DateTimeOffset revokedAt, CancellationToken token, Guid? workspaceId = null)
    {
        await using var db = await CreateAsync(token);
        string? transactionId = null;
        return await db.Database.CreateExecutionStrategy().ExecuteInTransactionAsync<int>(
            async cancellationToken =>
            {
                await LockPersonalAccessTokensAsync(db, principalId, cancellationToken);
                var count = await db.PersonalAccessTokens
                    .Where(row => row.PrincipalId == principalId && row.RevokedAt == null
                        && (workspaceId == null || row.WorkspaceId == workspaceId))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.RevokedAt, revokedAt), cancellationToken);
                transactionId = count == 0 ? null : await db.Database
                    .SqlQuery<string>($"SELECT pg_current_xact_id()::text AS \"Value\"").SingleAsync(cancellationToken);
                return count;
            },
            async cancellationToken =>
            {
                if (transactionId is null) return true;
                await using var verification = await CreateAsync(cancellationToken);
                await using var transaction = await verification.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
                // Wait for the original transaction to release its lock before inspecting its outcome.
                await LockPersonalAccessTokensAsync(verification, principalId, cancellationToken);
                var status = await verification.Database.SqlQuery<string?>(
                    $"SELECT pg_xact_status({transactionId}::xid8) AS \"Value\"").SingleAsync(cancellationToken);
                return status switch
                {
                    "committed" => true,
                    "aborted" => false,
                    _ => throw new InvalidOperationException("The PAT revocation transaction outcome could not be verified.")
                };
            }, IsolationLevel.ReadCommitted, token);
    }

    private async Task<T> MutatePersonalAccessTokensAsync<T>(
        Guid principalId, Func<ResourceManagementDbContext, Task<T>> mutation, CancellationToken token)
    {
        await using var strategyContext = await CreateAsync(token);
        return await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(async retryToken =>
        {
            await using var db = await CreateAsync(retryToken);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, retryToken);
            await LockPersonalAccessTokensAsync(db, principalId, retryToken);
            var result = await mutation(db);
            await transaction.CommitAsync(retryToken);
            return result;
        }, token);
    }

    // Acquire the transaction lock before either mutation takes its statement snapshot.
    private static Task LockPersonalAccessTokensAsync(ResourceManagementDbContext db, Guid principalId, CancellationToken token)
    {
        var lockKey = $"agentstration:pat:{principalId:D}";
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", token);
    }

    public async Task RecordUseAsync(Guid tokenId, DateTimeOffset usedAt, TimeSpan minimumInterval, CancellationToken token) { await using var db = await CreateAsync(token); var row = await db.PersonalAccessTokens.SingleOrDefaultAsync(x => x.Id == tokenId, token); if (row is null || row.LastUsedAt is { } previous && usedAt - previous < minimumInterval) return; row.LastUsedAt = usedAt; await db.SaveChangesAsync(token); }
    private async Task<ResourceManagementDbContext> CreateAsync(CancellationToken token) => await contextFactory.CreateDbContextAsync(token);
    private async Task AddAsync(Action<ResourceManagementDbContext> add, CancellationToken token) { await using var db = await CreateAsync(token); add(db); try { await db.SaveChangesAsync(token); } catch (DbUpdateException ex) { throw new ResourceConcurrencyException(ex.InnerException?.Message ?? ex.Message); } }
    private static async Task SaveAsync(ResourceManagementDbContext db, CancellationToken token)
    {
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException exception) { throw new ResourceConcurrencyException(exception.InnerException?.Message ?? exception.Message); }
    }
    private static Tenant? Map(TenantRow? x) => x is null ? null : new(x.Id, x.Name, x.DisplayName, x.Status, x.CreatedAt, x.Kind);
    private static Workspace? Map(WorkspaceRow? x) => x is null ? null : new(x.Id, x.TenantId, x.Name, x.DisplayName, x.Status, x.CreatedAt, x.Kind);
    private static Principal? Map(PrincipalRow? x) => x is null ? null : new(x.Id, x.Kind, x.DisplayName, x.Email, x.Status, x.CreatedAt);
    private static ExternalIdentity? Map(ExternalIdentityRow? x) => x is null ? null : new(x.Id, x.Issuer, x.Subject, x.PrincipalId, x.LinkedAt);
    private static LocalIdentity? Map(LocalIdentityRow? x) => x is null ? null : new(x.AccountId, x.PrincipalId, x.LinkedAt);
    private static PlatformAdministrator? Map(PlatformAdministratorRow? x) => x is null ? null : new(x.PrincipalId, x.GrantedAt);
    private static TenantMembership? Map(TenantMembershipRow? x) => x is null ? null : new(x.Id, x.TenantId, x.PrincipalId, x.Status, x.JoinedAt);
    private static WorkspaceMembership? Map(WorkspaceMembershipRow? x) => x is null ? null : new(x.Id, x.WorkspaceId, x.PrincipalId, x.Status, x.JoinedAt);
    private static RoleDefinition? Map(RoleDefinitionRow? x) => x is null ? null : new(x.Id, x.Name, x.DisplayName, JsonSerializer.Deserialize<string[]>(x.PermissionsJson, JsonOptions) ?? [], x.IsBuiltIn);
    private static RoleAssignment? Map(RoleAssignmentRow? x) => x is null ? null : new(x.Id, x.TenantId, x.PrincipalId, x.PrincipalType, x.RoleDefinitionId, x.Scope);
    private static SecurityAuditEvent Map(SecurityAuditRow x) => new(x.Id, x.Action, x.Outcome, x.ActorPrincipalId, x.TargetPrincipalId, x.TargetAccountId, x.TenantId, x.WorkspaceId, x.ReasonCode, x.CorrelationId, new DateTimeOffset(x.OccurredAtUtcTicks, TimeSpan.Zero));
    private static PersonalAccessToken Map(PersonalAccessTokenRow value)
    {
        using var document = JsonDocument.Parse(value.PermissionsJson);
        var grants = document.RootElement.ValueKind == JsonValueKind.Array
            ? new PersonalAccessTokenGrants(null, document.RootElement.Deserialize<string[]>(JsonOptions) ?? [])
            : document.RootElement.Deserialize<PersonalAccessTokenGrants>(JsonOptions)
                ?? throw new InvalidOperationException("The persisted credential grants are invalid.");
        return new PersonalAccessToken(value.Id, value.PrincipalId, value.WorkspaceId, value.Name, value.TokenPrefix,
            grants.Permissions, value.CreatedAt, value.ExpiresAt, value.LastUsedAt, value.RevokedAt)
        {
            LogicalScope = grants.LogicalScope,
            ParentTokenId = grants.ParentTokenId,
            BootstrapManaged = grants.BootstrapManaged
        };
    }
    private sealed record PersistedPrincipalPreferences(
        ThemePreference Theme,
        string? Language = null,
        Guid? DefaultTenantId = null,
        Guid? DefaultWorkspaceId = null);
}
