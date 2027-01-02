using System.Text.Json;
using Agentstration.Agents;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Security.Contracts;
using Agentstration.Sources.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Triggers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.ResourceManagement.Storage.Sqlite;

public sealed class ResourceManagementDbContext(DbContextOptions<ResourceManagementDbContext> options) : DbContext(options)
{
    internal DbSet<ControlPlaneDocument> Documents => Set<ControlPlaneDocument>();
    internal DbSet<ResourceCatalogMaterializationReceiptRow> ResourceCatalogMaterializationReceipts => Set<ResourceCatalogMaterializationReceiptRow>();
    internal DbSet<ResourceScopeRow> ResourceScopes => Set<ResourceScopeRow>();
    internal DbSet<TenantRow> Tenants => Set<TenantRow>();
    internal DbSet<WorkspaceRow> Workspaces => Set<WorkspaceRow>();
    internal DbSet<PrincipalRow> Principals => Set<PrincipalRow>();
    internal DbSet<PrincipalPreferencesRow> PrincipalPreferences => Set<PrincipalPreferencesRow>();
    internal DbSet<ExternalIdentityRow> ExternalIdentities => Set<ExternalIdentityRow>();
    internal DbSet<LocalIdentityRow> LocalIdentities => Set<LocalIdentityRow>();
    internal DbSet<PlatformAdministratorRow> PlatformAdministrators => Set<PlatformAdministratorRow>();
    internal DbSet<TenantMembershipRow> TenantMemberships => Set<TenantMembershipRow>();
    internal DbSet<WorkspaceMembershipRow> WorkspaceMemberships => Set<WorkspaceMembershipRow>();
    internal DbSet<RoleDefinitionRow> RoleDefinitions => Set<RoleDefinitionRow>();
    internal DbSet<RoleAssignmentRow> RoleAssignments => Set<RoleAssignmentRow>();
    internal DbSet<SecurityAuditRow> SecurityAuditEvents => Set<SecurityAuditRow>();
    internal DbSet<PersonalAccessTokenRow> PersonalAccessTokens => Set<PersonalAccessTokenRow>();
    internal DbSet<TriggerOccurrenceRow> TriggerOccurrences => Set<TriggerOccurrenceRow>();
    internal DbSet<ResourceAccessPolicyRow> ResourceAccessPolicies => Set<ResourceAccessPolicyRow>();
    internal DbSet<ResourceLifecycleRow> ResourceLifecycles => Set<ResourceLifecycleRow>();
    internal DbSet<AgentModelProfileAdoptionReceiptRow> AgentModelProfileAdoptionReceipts => Set<AgentModelProfileAdoptionReceiptRow>();
    internal DbSet<AgentToolSetAdoptionReceiptRow> AgentToolSetAdoptionReceipts => Set<AgentToolSetAdoptionReceiptRow>();
    internal DbSet<ToolSetRelayAdoptionReceiptRow> ToolSetRelayAdoptionReceipts => Set<ToolSetRelayAdoptionReceiptRow>();
    internal DbSet<ToolRelayPublicationReceiptRow> ToolRelayPublicationReceipts => Set<ToolRelayPublicationReceiptRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var catalogReceipt = modelBuilder.Entity<ResourceCatalogMaterializationReceiptRow>();
        catalogReceipt.ToTable("ResourceCatalogMaterializationReceipts");
        catalogReceipt.HasKey(value => new { value.OwnerScopeRef, value.Fingerprint });
        catalogReceipt.Property(value => value.OwnerScopeRef).HasMaxLength(128);
        catalogReceipt.Property(value => value.Fingerprint).HasMaxLength(71);

        var document = modelBuilder.Entity<ControlPlaneDocument>();
        document.ToTable("ControlPlaneResources");
        document.HasKey(value => value.StorageKey);
        document.Property(value => value.StorageKey).HasColumnName("ResourceId").HasMaxLength(1024);
        document.Property(value => value.Kind).HasMaxLength(256);
        document.Property(value => value.Name).HasMaxLength(256);
        document.Property(value => value.Namespace).HasMaxLength(128);
        document.Property(value => value.ETag).HasMaxLength(64).IsConcurrencyToken();
        document.HasIndex(value => value.Uid).IsUnique();
        document.HasIndex(value => new { value.ScopeId, value.Namespace, value.Kind, value.Name }).IsUnique();
        document.HasOne(value => value.Scope).WithMany().HasForeignKey(value => value.ScopeId).OnDelete(DeleteBehavior.Restrict);
        var resourceScope = modelBuilder.Entity<ResourceScopeRow>();
        resourceScope.ToTable("ResourceScopes");
        resourceScope.HasKey(value => value.Id);
        resourceScope.Property(value => value.Ref).HasMaxLength(128);
        resourceScope.Property(value => value.Kind).HasMaxLength(32);
        resourceScope.Property(value => value.TargetKey).HasMaxLength(64);
        resourceScope.HasIndex(value => value.Ref).IsUnique();
        resourceScope.HasIndex(value => new { value.Kind, value.TargetKey }).IsUnique();
        resourceScope.HasIndex(value => value.ParentScopeId);
        resourceScope.HasOne<ResourceScopeRow>().WithMany().HasForeignKey(value => value.ParentScopeId).OnDelete(DeleteBehavior.Restrict);
        var occurrence = modelBuilder.Entity<TriggerOccurrenceRow>();
        occurrence.ToTable("TriggerOccurrences");
        occurrence.HasKey(value => value.Id);
        occurrence.Property(value => value.TriggerName).HasMaxLength(256);
        occurrence.Property(value => value.TriggerNamespace).HasMaxLength(128);
        occurrence.Property(value => value.Kind).HasMaxLength(32);
        occurrence.Property(value => value.Outcome).HasMaxLength(32);
        occurrence.Property(value => value.WorkItemId).HasMaxLength(128);
        occurrence.Property(value => value.ErrorCode).HasMaxLength(128);
        occurrence.HasIndex(value => new { value.WorkspaceId, value.TriggerUid, value.ScheduledAt });
        var accessPolicy = modelBuilder.Entity<ResourceAccessPolicyRow>();
        accessPolicy.ToTable("ResourceAccessPolicies");
        accessPolicy.HasKey(value => value.ResourceUid);
        accessPolicy.Property(value => value.OwnerScopeRef).HasMaxLength(128);
        accessPolicy.Property(value => value.Namespace).HasMaxLength(128);
        accessPolicy.Property(value => value.Kind).HasMaxLength(256);
        accessPolicy.Property(value => value.Version).HasMaxLength(128);
        accessPolicy.Property(value => value.ETag).HasMaxLength(64).IsConcurrencyToken();
        accessPolicy.HasIndex(value => value.OwnerScopeRef);
        ResourceLifecycleRow.Configure(modelBuilder);
        var adoption = modelBuilder.Entity<AgentModelProfileAdoptionReceiptRow>();
        adoption.ToTable("AgentModelProfileAdoptionReceipts");
        adoption.HasKey(value => new { value.OwnerScopeRef, value.ActionId });
        adoption.Property(value => value.OwnerScopeRef).HasMaxLength(128);
        var agentToolSetAdoption = modelBuilder.Entity<AgentToolSetAdoptionReceiptRow>();
        agentToolSetAdoption.ToTable("AgentToolSetAdoptionReceipts");
        agentToolSetAdoption.HasKey(value => new { value.OwnerScopeRef, value.ActionId });
        agentToolSetAdoption.Property(value => value.OwnerScopeRef).HasMaxLength(128);
        var toolSetAdoption = modelBuilder.Entity<ToolSetRelayAdoptionReceiptRow>();
        toolSetAdoption.ToTable("ToolSetRelayAdoptionReceipts");
        toolSetAdoption.HasKey(value => new { value.OwnerScopeRef, value.ActionId });
        toolSetAdoption.Property(value => value.OwnerScopeRef).HasMaxLength(128);
        var relayPublication = modelBuilder.Entity<ToolRelayPublicationReceiptRow>();
        relayPublication.ToTable("ToolRelayPublicationReceipts");
        relayPublication.HasKey(value => new { value.OwnerScopeRef, value.ActionId });
        relayPublication.Property(value => value.OwnerScopeRef).HasMaxLength(128);
        modelBuilder.ConfigureIdentityModel();
    }
}

internal sealed class ControlPlaneDocument
{
    public required string StorageKey { get; set; }
    public Guid Uid { get; set; }
    public required string Kind { get; set; }
    public required string Name { get; set; }
    public string Namespace { get; set; } = ResourceNamespace.DefaultValue;
    public long ScopeId { get; set; }
    public ResourceScopeRow Scope { get; set; } = null!;
    public required string Payload { get; set; }
    public required string ETag { get; set; }
    public required DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class ResourceScopeRow
{
    public long Id { get; set; }
    public required string Ref { get; set; }
    public required string Kind { get; set; }
    public required string TargetKey { get; set; }
    public long? ParentScopeId { get; set; }
}

public sealed partial class SqliteResourceStore(
    IDbContextFactory<ResourceManagementDbContext> contextFactory,
    TimeProvider timeProvider,
    ICurrentRequestContext requestContext,
    IResourceGovernanceContext governanceContext,
    ISecurityAuditWriter? audit = null) : IResourceStore, IResourceCatalogMaterializationStore, IAgentResourceQueries, IResourceScopeResolver, IModelProfileLookupQueries, IAgentProfileUsageQueries, IAgentModelProfileAdoptionStore, IAgentToolSetAdoptionStore, IToolSetRelayAdoptionStore, IToolRelayPublicationStore, ISourceChannelSnapshotHistory
{
    private static readonly JsonSerializerOptions JsonOptions = ExecutionOriginPersistence.Options();

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.Database.EnsureCreatedAsync(cancellationToken);
        await context.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS ResourceCatalogMaterializationReceipts (
                OwnerScopeRef TEXT NOT NULL,
                Fingerprint TEXT NOT NULL,
                Payload TEXT NOT NULL,
                PRIMARY KEY (OwnerScopeRef, Fingerprint))
            """, cancellationToken);
        await context.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS ResourceLifecycles (
                Uid TEXT NOT NULL,
                ScopeRef TEXT NOT NULL,
                Namespace TEXT NOT NULL,
                Kind TEXT NOT NULL,
                Name TEXT NOT NULL,
                Version TEXT NOT NULL,
                IsListed INTEGER NOT NULL,
                IsDeprecated INTEGER NOT NULL,
                ReplacementJson TEXT NULL,
                ETag TEXT NOT NULL,
                PRIMARY KEY (Uid, Kind, Version))
            """, cancellationToken);
        await context.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS IX_ResourceLifecycles_ScopeRef ON ResourceLifecycles (ScopeRef)", cancellationToken);
        await context.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS AgentModelProfileAdoptionReceipts (
                OwnerScopeRef TEXT NOT NULL,
                ActionId TEXT NOT NULL,
                Payload TEXT NOT NULL,
                PRIMARY KEY (OwnerScopeRef, ActionId))
            """, cancellationToken);
        await context.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS AgentToolSetAdoptionReceipts (
                OwnerScopeRef TEXT NOT NULL,
                ActionId TEXT NOT NULL,
                Payload TEXT NOT NULL,
                PRIMARY KEY (OwnerScopeRef, ActionId))
            """, cancellationToken);
        await context.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS ToolSetRelayAdoptionReceipts (
                OwnerScopeRef TEXT NOT NULL,
                ActionId TEXT NOT NULL,
                Payload TEXT NOT NULL,
                PRIMARY KEY (OwnerScopeRef, ActionId))
            """, cancellationToken);
        await context.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS ToolRelayPublicationReceipts (
                OwnerScopeRef TEXT NOT NULL,
                ActionId TEXT NOT NULL,
                Payload TEXT NOT NULL,
                PRIMARY KEY (OwnerScopeRef, ActionId))
            """, cancellationToken);
        try
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT OR IGNORE INTO ResourceScopes (Ref, Kind, TargetKey, ParentScopeId)
                VALUES ({ResourceScopeRef.Instance.Value}, {"instance"}, {ResourceScopeRef.Instance.TargetKey}, NULL)
                """, cancellationToken);
            _ = await context.ResourceAccessPolicies.AsNoTracking().AnyAsync(cancellationToken);
        }
        catch (System.Data.Common.DbException exception)
        {
            throw new InvalidOperationException("The Management database schema is incompatible with current resource scopes and access policies. Delete the pre-release database and reseed the instance.", exception);
        }
        await context.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS IX_ControlPlaneResources_AgentRevisionLookup ON ControlPlaneResources (ScopeId, Kind, json_extract(Payload, '$.agentUid'), json_extract(Payload, '$.agentVersion'))",
            cancellationToken);
        await context.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS IX_ControlPlaneResources_DeploymentRevision ON ControlPlaneResources (ScopeId, Kind, json_extract(Payload, '$.revisionName'))",
            cancellationToken);
        await context.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS IX_ControlPlaneResources_DeploymentAgent ON ControlPlaneResources (ScopeId, Kind, json_extract(Payload, '$.agentName'))",
            cancellationToken);
    }

    public async Task<StoredResource<T>?> GetAsync<T>(ResourceKey key, CancellationToken cancellationToken) where T : Resource
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Documents.AsNoTracking().Include(value => value.Scope)
            .Where(value => value.Namespace == key.Namespace.Value && value.Kind == key.Kind && value.Name == key.Name);
        if (requestContext.AccessMode != ControlPlaneAccessMode.System)
        {
            var target = await RequireScopeAsync(context, CurrentScopeRef(), cancellationToken);
            var visibleScopeIds = await EffectiveVisibleScopeIdsAsync(context, target, cancellationToken);
            query = query.Where(value => visibleScopeIds.Contains(value.ScopeId));
        }
        var matches = await FilterDiscoverableAsync(context,
            await query.ToArrayAsync(cancellationToken), cancellationToken);
        return matches.Length switch
        {
            0 => null,
            1 => Deserialize<T>(matches[0]),
            _ => throw new AmbiguousResourceException(key)
        };
    }

    public async Task<StoredResource<T>?> GetByUidAsync<T>(Guid uid, CancellationToken cancellationToken) where T : Resource
    {
        if (uid == Guid.Empty) throw new ArgumentException("A resource UID cannot be empty.", nameof(uid));
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.AsNoTracking().Include(value => value.Scope).SingleOrDefaultAsync(value => value.Uid == uid, cancellationToken);
        if (document is null || !await CanReadAsync(context, document.Scope, cancellationToken)
            || !await CanDiscoverAsync(context, document, cancellationToken)) return null;
        return Deserialize<T>(document);
    }

    public async Task<ResourceIdentitySnapshot?> GetIdentityByUidAsync(Guid uid, CancellationToken cancellationToken) =>
        (await ReadIdentityAsync(uid, includeLifecycle: false, version: null, cancellationToken))?.Identity;

    public Task<ResourceLifecycleIdentity?> GetLifecycleIdentityByUidAsync(Guid uid, string? version, CancellationToken cancellationToken) =>
        ReadIdentityAsync(uid, includeLifecycle: true, version, cancellationToken);

    private async Task<ResourceLifecycleIdentity?> ReadIdentityAsync(Guid uid, bool includeLifecycle, string? version, CancellationToken cancellationToken)
    {
        if (uid == Guid.Empty) throw new ArgumentException("A resource UID cannot be empty.", nameof(uid));
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.AsNoTracking().Include(value => value.Scope)
            .SingleOrDefaultAsync(value => value.Uid == uid, cancellationToken);
        if (document is null || !await CanReadAsync(context, document.Scope, cancellationToken)
            || !await CanDiscoverAsync(context, document, cancellationToken)) return null;
        using var payload = JsonDocument.Parse(document.Payload);
        var root = payload.RootElement;
        var generation = root.TryGetProperty("generation", out var generationValue)
            && generationValue.TryGetInt64(out var parsedGeneration) ? parsedGeneration : 0;
        var nativeVersion = root.TryGetProperty("version", out var versionValue)
            && versionValue.ValueKind == JsonValueKind.String ? versionValue.GetString() : null;
        var identity = new ResourceIdentitySnapshot(document.Uid, ResourceScopeRef.Parse(document.Scope.Ref),
            ResourceNamespace.Parse(document.Namespace), document.Kind, document.Name, generation, nativeVersion, document.ETag)
        {
            AccessPolicySource = (await LoadAccessPolicySourcesAsync(context, [document], cancellationToken))
                .GetValueOrDefault(document.Uid).Identity
        };
        return includeLifecycle
            ? ResourceLifecycleIdentity.FromDocument(identity, ReadGovernance(document.Payload), root, version)
            : new(identity, ResourceGovernance.User);
    }

    public async Task<StoredResource<T>?> GetExactAsync<T>(ScopedResourceAddress address, CancellationToken cancellationToken) where T : Resource
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var scope = await context.ResourceScopes.SingleOrDefaultAsync(value => value.Ref == address.ScopeRef.Value, cancellationToken);
        if (scope is null) return null;
        await EnsureCanReadAsync(context, scope, cancellationToken);
        var document = await context.Documents.AsNoTracking().Include(value => value.Scope).SingleOrDefaultAsync(value => value.ScopeId == scope.Id
            && value.Namespace == address.Namespace.Value && value.Kind == address.Kind && value.Name == address.Name, cancellationToken);
        return document is null || !await CanDiscoverAsync(context, document, cancellationToken)
            ? null
            : Deserialize<T>(document);
    }

    public Task<IReadOnlyList<StoredResource<T>>> ListExactAsync<T>(ResourceScopeRef scopeRef, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource =>
        ListScopedAsync<T>(scopeRef, kind, skip, take, visible: false, cancellationToken);

    public Task<IReadOnlyList<StoredResource<T>>> ListExactAsync<T>(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string kind,
        int skip, int take, CancellationToken cancellationToken) where T : Resource =>
        ListScopedAsync<T>(scopeRef, kind, skip, take, visible: false, cancellationToken, @namespace);

    public Task<IReadOnlyList<StoredResource<T>>> ListVisibleAsync<T>(ResourceScopeRef targetScopeRef, string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource =>
        ListScopedAsync<T>(targetScopeRef, kind, skip, take, visible: true, cancellationToken);

    public async Task<IReadOnlyList<SourceChannelSnapshotResource>> ReadPageAsync(
        ResourceScopeRef scopeRef, ResourceNamespace @namespace, Guid sourceUid, string? afterName,
        int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 100);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var scope = await RequireScopeAsync(context, scopeRef, cancellationToken);
        await EnsureCanReadInventoryAsync(context, scope, cancellationToken);
        FormattableString sql = $"""
            SELECT * FROM ControlPlaneResources
            WHERE ScopeId = {scope.Id}
              AND Namespace = {@namespace.Value}
              AND Kind = {SourceResourceKinds.SourceChannelSnapshot}
              AND json_extract(Payload, '$.definition.sourceUid') = {sourceUid.ToString("D")}
              AND Name > {afterName ?? string.Empty}
            """;
        var snapshots = await context.Documents.FromSqlInterpolated(sql).AsNoTracking()
            .Include(value => value.Scope).OrderBy(value => value.Name).Take(take).ToArrayAsync(cancellationToken);
        return snapshots.Select(DeserializeValue<SourceChannelSnapshotResource>).ToArray();
    }

    public async Task<IReadOnlyList<ResourceInventoryEntry>> ListExactInventoryAsync(
        ResourceScopeRef scopeRef,
        int skip,
        int take,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 1000);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var scope = await RequireScopeAsync(context, scopeRef, cancellationToken);
        await EnsureCanReadInventoryAsync(context, scope, cancellationToken);
        var documents = await context.Documents.AsNoTracking()
            .Where(value => value.ScopeId == scope.Id)
            .OrderBy(value => value.Kind)
            .ThenBy(value => value.Namespace)
            .ThenBy(value => value.Name)
            .Skip(skip)
            .Take(take)
            .ToArrayAsync(cancellationToken);
        return documents.Select(value => new ResourceInventoryEntry(
            value.Uid,
            scopeRef,
            ResourceNamespace.Parse(value.Namespace),
            value.Kind,
            value.Name,
            value.UpdatedAt)
        { IsManaged = ReadGovernance(value.Payload).IsManaged }).ToArray();
    }

    public async Task<AgentProfileUsageWindow> FindProfileCandidatesAsync(ResourceScopeRef scopeRef, string profileName, string? search, int offset, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 100);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var scope = await RequireScopeAsync(context, scopeRef, cancellationToken);
        await EnsureCanReadInventoryAsync(context, scope, cancellationToken);
        await context.Database.OpenConnectionAsync(cancellationToken);
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)context.Database.GetDbConnection();
        connection.CreateFunction<string?, string?, bool>("agentstration_contains", static (text, needle) =>
            string.IsNullOrEmpty(needle) || text?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true, isDeterministic: true);
        var searchValue = search ?? string.Empty;
        FormattableString sql = $"""
            SELECT * FROM ControlPlaneResources
            WHERE Kind = {AgentResourceKinds.Agent}
              AND json_extract(Payload, '$.definition.modelProfile.name') = {profileName}
              AND (agentstration_contains(Name, {searchValue}) OR agentstration_contains(Namespace, {searchValue})
                OR agentstration_contains(json_extract(Payload, '$.definition.displayName'), {searchValue}))
            """;
        var candidates = await context.Documents.FromSqlInterpolated(sql).AsNoTracking().Where(value => value.ScopeId == scope.Id)
            .Include(value => value.Scope).OrderBy(value => value.Namespace).ThenBy(value => value.Name).Skip(offset).Take(take).ToArrayAsync(cancellationToken);
        var visible = await FilterDiscoverableAsync(context, candidates, cancellationToken);
        return new(visible.Select(DeserializeValue<AgentResource>).ToArray(), candidates.Length == take ? checked(offset + candidates.Length) : null);
    }

    public async Task<ModelProfileLookupResult> LookupProfilesAsync(string? search, string? provider, string? ownerKind, int offset, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 100);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.Database.OpenConnectionAsync(cancellationToken);
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)context.Database.GetDbConnection();
        connection.CreateFunction<string?, string?, bool>("agentstration_contains", static (text, needle) =>
            string.IsNullOrEmpty(needle) || text?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true, isDeterministic: true);
        var searchValue = search ?? string.Empty;
        var providerValue = provider ?? string.Empty;
        FormattableString sql = $"""
            SELECT * FROM ControlPlaneResources
            WHERE Kind = {ModelResourceKinds.ModelProfile}
              AND (agentstration_contains(Name, {searchValue}) OR agentstration_contains(Namespace, {searchValue})
                OR agentstration_contains(json_extract(Payload, '$.definition.displayName'), {searchValue})
                OR agentstration_contains(json_extract(Payload, '$.definition.provider.name'), {searchValue})
                OR agentstration_contains(json_extract(Payload, '$.definition.model.name'), {searchValue}))
              AND agentstration_contains(json_extract(Payload, '$.definition.provider.name'), {providerValue})
            """;
        var query = Scoped(context.Documents.FromSqlInterpolated(sql).AsNoTracking());
        if (!string.IsNullOrEmpty(ownerKind))
        {
            var normalizedKind = ownerKind.ToLowerInvariant();
            query = query.Where(value => value.Scope.Kind == normalizedKind);
        }
        query = query.Where(value => !context.ResourceLifecycles.Any(state => state.Uid == value.Uid && state.Kind == value.Kind && !state.IsListed));
        var candidates = await query.Include(value => value.Scope).OrderBy(value => value.ScopeId)
            .ThenBy(value => value.Namespace).ThenBy(value => value.Name).Skip(offset).Take(take).ToArrayAsync(cancellationToken);
        var visible = await FilterDiscoverableAsync(context, candidates, cancellationToken);
        return new(visible.Select(DeserializeValue<ModelProfileResource>).ToArray(), candidates.Length == take ? checked(offset + candidates.Length) : null);
    }

    public async Task<ResourceDiscoveryWindow<T>> ListDiscoveryWindowAsync<T>(string kind, ResourceScopeRef? exactScope, int offset, int take, CancellationToken cancellationToken) where T : Resource
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 100);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = exactScope is null ? Scoped(context.Documents.AsNoTracking()) : context.Documents.AsNoTracking();
        if (exactScope is { } scopeRef)
        {
            var scope = await RequireScopeAsync(context, scopeRef, cancellationToken);
            await EnsureCanReadAsync(context, scope, cancellationToken);
            query = query.Where(value => value.ScopeId == scope.Id);
        }
        var candidates = await query.Where(value => value.Kind == kind).Include(value => value.Scope)
            .OrderBy(value => value.ScopeId).ThenBy(value => value.Namespace).ThenBy(value => value.Name)
            .Skip(offset).Take(take).ToArrayAsync(cancellationToken);
        var visible = await FilterDiscoverableAsync(context, candidates, cancellationToken);
        return new(visible.Select(Deserialize<T>).ToArray(), candidates.Length == take ? checked(offset + candidates.Length) : null);
    }

    public async Task<IReadOnlyList<StoredResource<T>>> ListAsync<T>(string kind, int skip, int take, CancellationToken cancellationToken) where T : Resource
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 1000);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = Scoped(context.Documents.AsNoTracking()).Where(value => value.Kind == kind);
        var candidates = await query.Include(value => value.Scope).OrderBy(value => value.Namespace).ThenBy(value => value.Name).ToArrayAsync(cancellationToken);
        var documents = (await FilterDiscoverableAsync(context, candidates, cancellationToken)).Skip(skip).Take(take);
        return documents.Select(Deserialize<T>).ToArray();
    }

    public async Task<StoredResource<T>> PutAsync<T>(T resource, string? ifMatch, bool ifNoneMatch, CancellationToken cancellationToken) where T : Resource
        => await PutExactAsync(ResolveWriteScopeRef(resource), resource, ifMatch, ifNoneMatch, cancellationToken);

    public async Task<StoredResource<T>> PutExactAsync<T>(ResourceScopeRef scopeRef, T resource, string? ifMatch, bool ifNoneMatch,
        CancellationToken cancellationToken) where T : Resource =>
        (await PutExactCoreAsync(scopeRef, resource, ifMatch, ifNoneMatch, null, cancellationToken)).Resource;

    private async Task<(StoredResource<T> Resource, ResourceCatalogMaterializationReceipt? Receipt)> PutExactCoreAsync<T>(
        ResourceScopeRef scopeRef, T resource, string? ifMatch, bool ifNoneMatch, ResourceCatalogMaterializationProof? proof,
        CancellationToken cancellationToken, StoreToolActivationProof? activation = null,
        DataSourceOutputSchemaMigrationProof? outputSchemaMigration = null, ResourceIdentitySnapshot? borrowedDefinition = null,
        StorageRevisionReference? storageDependency = null) where T : Resource
    {
        if (resource is IImmutableResource or AgentRevision or SourceResource or SourceVersionResource or SourceChannelSnapshotResource)
            throw new InvalidOperationException($"Resource kind '{resource.Kind}' is immutable and must be created through CreateImmutableAsync.");
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var scope = await RequireScopeAsync(context, scopeRef, cancellationToken);
        EnsureCanWrite(scopeRef);
        await using var dependencyTransaction = borrowedDefinition is null && storageDependency is null ? null
            : await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        if (borrowedDefinition is not null)
            await RequireBorrowableDefinitionAsync(context, scope.Id, borrowedDefinition, cancellationToken);
        if (storageDependency is not null)
            await RequireProfileStorageAsync(context, storageDependency, cancellationToken);
        var namespaceValue = resource.Namespace.Value;
        var existing = await context.Documents.SingleOrDefaultAsync(
            value => value.ScopeId == scope.Id && value.Namespace == namespaceValue && value.Kind == resource.Kind && value.Name == resource.Metadata.Name, cancellationToken);
        if (existing is null && resource.Uid != Guid.Empty && !ifNoneMatch)
        {
            var byUid = await context.Documents.AsNoTracking().SingleOrDefaultAsync(value => value.Uid == resource.Uid, cancellationToken);
            if (byUid is not null && byUid.ScopeId != scope.Id)
                throw new ResourceConcurrencyException("The ownership scope of an existing resource is immutable.");
        }
        if (existing is null && ifMatch is not null) throw new ResourceConcurrencyException("If-Match cannot update a resource that does not exist.");
        if (existing is not null && ifNoneMatch) throw new ResourceConcurrencyException("If-None-Match prevented replacement of an existing resource.");
        if (existing is not null && ifMatch is not null && !string.Equals(existing.ETag, ifMatch, StringComparison.Ordinal))
            throw new ResourceConcurrencyException("The supplied ETag does not match the current resource version.");

        resource = await ApplyGovernanceAsync(scopeRef, resource, existing is null ? null : DeserializeValue<T>(existing), cancellationToken);

        var etag = NewETag();
        var now = timeProvider.GetUtcNow();
        var uid = existing?.Uid ?? Guid.NewGuid();
        if (existing is not null && resource.Uid != Guid.Empty && resource.Uid != uid)
            throw new ResourceConcurrencyException("The UID of an existing resource is immutable.");
        var versioned = ApplySystemState(resource, uid, scopeRef, etag);
        if (existing is null)
        {
            context.Documents.Add(new ControlPlaneDocument
            {
                StorageKey = uid.ToString("N"),
                Uid = uid,
                Kind = resource.Kind,
                Name = resource.Metadata.Name,
                Namespace = namespaceValue,
                ScopeId = scope.Id,
                Scope = scope,
                Payload = JsonSerializer.Serialize(versioned, JsonOptions),
                ETag = etag,
                UpdatedAt = now
            });
        }
        else
        {
            existing.Kind = resource.Kind;
            existing.Name = resource.Metadata.Name;
            existing.Namespace = namespaceValue;
            existing.ScopeId = scope.Id;
            existing.Scope = scope;
            existing.Payload = outputSchemaMigration is not null
                ? DataSourceOutputSchemaMigrationReceiptDocument.Serialize((DataSourceResource)(Resource)versioned, outputSchemaMigration, JsonOptions)
                : activation is not null ? StoreToolActivationReceiptDocument.Serialize((ToolResource)(Resource)versioned, activation, JsonOptions)
                : JsonSerializer.Serialize(versioned, JsonOptions);
            existing.ETag = etag;
            existing.UpdatedAt = now;
        }
        ResourceCatalogMaterializationReceipt? receipt = null;
        if (proof is not null)
        {
            receipt = new(proof, new(uid, scopeRef, versioned.Namespace, versioned.Kind, versioned.Name, versioned.Generation, null, etag));
            context.ResourceCatalogMaterializationReceipts.Add(new()
            {
                OwnerScopeRef = scopeRef.Value,
                Fingerprint = proof.Fingerprint(),
                Payload = JsonSerializer.Serialize(receipt, JsonOptions)
            });
        }
        await SaveAsync(context, cancellationToken);
        if (dependencyTransaction is not null) await dependencyTransaction.CommitAsync(cancellationToken);
        if (existing is null && versioned.Governance.AppliedBy is not null)
            governanceContext.ObserveBootstrapCreation(scopeRef, versioned.Namespace, versioned.Kind, versioned.Name, uid);
        await AuditReconciliationAsync(versioned.Governance, cancellationToken);
        return (new StoredResource<T>(versioned, etag, now), receipt);
    }

    public Task<StoredResource<T>> CreateImmutableAsync<T>(T resource, CancellationToken cancellationToken) where T : Resource =>
        CreateImmutableCoreAsync(resource, null, cancellationToken);

    private async Task<StoredResource<T>> CreateImmutableCoreAsync<T>(T resource, StoredResource<SchemaResource>? draft,
        CancellationToken cancellationToken, StoredResource<StoreProfileDefinitionResource>? storeProfileDraft = null) where T : Resource
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var etag = NewETag();
        var now = timeProvider.GetUtcNow();
        var uid = Guid.NewGuid();
        var scopeRef = ResolveWriteScopeRef(resource);
        EnsureCanWrite(scopeRef);
        resource = await ApplyGovernanceAsync(scopeRef, resource, null, cancellationToken);
        await using var transaction = IsSuffixedAgentRevision(resource) || draft is not null || storeProfileDraft is not null
            ? await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken) : null;
        var scope = await RequireScopeAsync(context, scopeRef, cancellationToken);
        if (draft is not null)
            await RequirePublicationDraftAsync(context, scope.Id, draft, cancellationToken);
        else if (storeProfileDraft is not null)
            await RequireStoreProfileDraftAsync(context, scope.Id, storeProfileDraft, cancellationToken);
        else if (transaction is not null && resource is AgentRevision revision)
            await EnsureAgentToolSetAdoptionSlotAsync(context, scope, revision, cancellationToken);
        var versioned = ApplySystemState(resource, uid, scopeRef, etag);
        context.Documents.Add(new ControlPlaneDocument
        {
            StorageKey = uid.ToString("N"),
            Uid = uid,
            Kind = resource.Kind,
            Name = resource.Metadata.Name,
            Namespace = resource.Namespace.Value,
            ScopeId = scope.Id,
            Scope = scope,
            Payload = JsonSerializer.Serialize(versioned, JsonOptions),
            ETag = etag,
            UpdatedAt = now
        });
        try { await SaveAsync(context, cancellationToken); }
        catch (ResourceConcurrencyException exception) { throw new ResourceConcurrencyException($"Immutable resource '{resource.Kind}/{resource.Metadata.Name}' already exists: {exception.Message}"); }
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        if (versioned.Governance.AppliedBy is not null)
            governanceContext.ObserveBootstrapCreation(scopeRef, versioned.Namespace, versioned.Kind, versioned.Name, uid);
        await AuditReconciliationAsync(versioned.Governance, cancellationToken);
        return new StoredResource<T>(versioned, etag, now);
    }

    public async Task DeleteAsync(ResourceKey key, string? ifMatch, CancellationToken cancellationToken)
    {
        if (requestContext.AccessMode != ControlPlaneAccessMode.System)
        {
            await DeleteExactAsync(key.AtScope(CurrentScopeRef()), ifMatch, cancellationToken);
            return;
        }
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var matches = await context.Documents.Include(value => value.Scope).Where(value => value.Namespace == key.Namespace.Value && value.Kind == key.Kind && value.Name == key.Name).Take(2).ToArrayAsync(cancellationToken);
        var existing = matches.Length switch
        {
            0 => throw new ResourceNotFoundException(key),
            1 => matches[0],
            _ => throw new AmbiguousResourceException(key)
        };
        if (ifMatch is not null && !string.Equals(existing.ETag, ifMatch, StringComparison.Ordinal))
            throw new ResourceConcurrencyException("The supplied ETag does not match the current resource version.");
        var governance = ReadGovernance(existing.Payload);
        await EnsureManagedMutationAsync(key.AtScope(ResourceScopeRef.Parse(existing.Scope.Ref)), governance, cancellationToken);
        var accessPolicy = await context.ResourceAccessPolicies
            .SingleOrDefaultAsync(value => value.ResourceUid == existing.Uid, cancellationToken);
        if (accessPolicy is not null) context.ResourceAccessPolicies.Remove(accessPolicy);
        context.Documents.Remove(existing);
        await SaveAsync(context, cancellationToken);
        await AuditReconciliationAsync(governance, cancellationToken);
    }

    public async Task DeleteExactAsync(ScopedResourceAddress address, string? ifMatch, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        EnsureCanWrite(address.ScopeRef);
        var scope = await RequireScopeAsync(context, address.ScopeRef, cancellationToken);
        var existing = await context.Documents.SingleOrDefaultAsync(value => value.ScopeId == scope.Id && value.Namespace == address.Namespace.Value && value.Kind == address.Kind && value.Name == address.Name, cancellationToken)
            ?? throw new ResourceNotFoundException(new ResourceKey(address.Kind, address.Name, address.Namespace));
        if (ifMatch is not null && !string.Equals(existing.ETag, ifMatch, StringComparison.Ordinal))
            throw new ResourceConcurrencyException("The supplied ETag does not match the current resource version.");
        var governance = ReadGovernance(existing.Payload);
        await EnsureManagedMutationAsync(address, governance, cancellationToken);
        var accessPolicy = await context.ResourceAccessPolicies
            .SingleOrDefaultAsync(value => value.ResourceUid == existing.Uid, cancellationToken);
        if (accessPolicy is not null) context.ResourceAccessPolicies.Remove(accessPolicy);
        context.Documents.Remove(existing);
        await SaveAsync(context, cancellationToken);
        await AuditReconciliationAsync(governance, cancellationToken);
    }

    private static StoredResource<T> Deserialize<T>(ControlPlaneDocument document) where T : Resource
    {
        var value = DeserializeValue<T>(document);
        value = ApplySystemState(value, document.Uid, ResourceScopeRef.Parse(document.Scope.Ref), document.ETag);
        return new StoredResource<T>(value, document.ETag, document.UpdatedAt);
    }

    private async Task<T> ApplyGovernanceAsync<T>(ResourceScopeRef scope, T resource, T? existing, CancellationToken cancellationToken) where T : Resource
    {
        try
        {
            var address = new ScopedResourceAddress(scope, resource.Namespace, resource.Kind, resource.Name);
            var authority = governanceContext.CurrentFor(address);
            var governance = existing is null
                ? ResourceGovernanceEnforcement.PrepareCreate(resource.Governance, authority, governanceContext.GetBootstrapApplication(address))
                : ResourceGovernanceEnforcement.PrepareUpdate(existing.Governance, resource.Governance, authority);
            return (T)resource.WithGovernance(governance);
        }
        catch (ResourceGovernanceViolationException exception)
        {
            await AuditDeniedAsync(exception.Code, cancellationToken);
            throw new ResourceConcurrencyException($"{exception.Code}: {exception.Message}");
        }
    }

    private async Task EnsureManagedMutationAsync(ScopedResourceAddress address, ResourceGovernance governance, CancellationToken cancellationToken)
    {
        try { ResourceGovernanceEnforcement.EnsureManager(governance, governanceContext.CurrentFor(address)); }
        catch (ResourceGovernanceViolationException exception)
        {
            await AuditDeniedAsync(exception.Code, cancellationToken);
            throw new ResourceConcurrencyException($"{exception.Code}: {exception.Message}");
        }
    }

    private Task AuditReconciliationAsync(ResourceGovernance governance, CancellationToken cancellationToken) =>
        audit is null || !governance.IsManaged
            ? Task.CompletedTask
            : audit.WriteAsync(new(SecurityAuditActions.ManagedResourceReconciled), cancellationToken);

    private Task AuditDeniedAsync(string reasonCode, CancellationToken cancellationToken) =>
        audit?.WriteAsync(new(SecurityAuditActions.ManagedResourceMutationDenied, SecurityAuditOutcome.Failed, ReasonCode: reasonCode), cancellationToken)
        ?? Task.CompletedTask;

    private static T DeserializeValue<T>(ControlPlaneDocument document) where T : Resource =>
        JsonSerializer.Deserialize<T>(document.Payload, JsonOptions)
        ?? throw new InvalidOperationException($"Stored resource '{document.Kind}/{document.Name}' is invalid.");

    private static ResourceGovernance ReadGovernance(string payload) =>
        JsonSerializer.Deserialize<ResourceGovernanceEnvelope>(payload, JsonOptions)?.Governance ?? ResourceGovernance.User;

    public Task<IReadOnlyList<StoredResource<T>>> ListAllAsync<T>(string kind, CancellationToken cancellationToken) where T : Resource =>
        LoadKindAsync<T>(kind, cancellationToken);

    public Task<IReadOnlyDictionary<Guid, string>> FindLatestToolSetVersionsAsync(
        IReadOnlyCollection<Guid> toolSetUids, CancellationToken cancellationToken) =>
        FindLatestPublicationVersionsAsync(toolSetUids, "ToolSet", "ToolSetVersion", "toolSetUid", false, cancellationToken);

    public Task<IReadOnlyDictionary<Guid, string>> FindLatestDataSourceProfileVersionsAsync(
        IReadOnlyCollection<Guid> profileUids, CancellationToken cancellationToken) =>
        FindLatestPublicationVersionsAsync(profileUids, "DataSourceProfile", "DataSourceProfileRevision", "profileUid", false, cancellationToken);

    public Task<IReadOnlyDictionary<Guid, string>> FindPreferredDataSourceProfileVersionsAsync(
        IReadOnlyCollection<Guid> profileUids, CancellationToken cancellationToken) =>
        FindLatestPublicationVersionsAsync(profileUids, "DataSourceProfile", "DataSourceProfileRevision", "profileUid", true, cancellationToken);

    private async Task<IReadOnlyDictionary<Guid, string>> FindLatestPublicationVersionsAsync(
        IReadOnlyCollection<Guid> resourceUids, string parentKind, string kind, string ownerProperty, bool preferActive, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(resourceUids.Count, 200);
        if (resourceUids.Count == 0) return new Dictionary<Guid, string>();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var parents = await Scoped(context.Documents.AsNoTracking()).Include(value => value.Scope)
            .Where(value => value.Kind == parentKind && resourceUids.Contains(value.Uid)
                && !context.ResourceLifecycles.Any(state => state.Uid == value.Uid && state.Kind == value.Kind && !state.IsListed))
            .ToArrayAsync(cancellationToken);
        var visibleParents = await FilterDiscoverableAsync(context, parents, cancellationToken);
        if (visibleParents.Length == 0) return new Dictionary<Guid, string>();
        var identities = JsonSerializer.Serialize(visibleParents.Select(value => value.Uid));
        var activeVersions = preferActive ? JsonSerializer.Serialize(visibleParents.ToDictionary(parent => parent.Uid,
            parent => JsonSerializer.Deserialize<JsonElement>(parent.Payload).TryGetProperty("activeVersion", out var version) ? version.GetString() : null)) : "{}";
        // This is publication metadata of the authorized parent, not a grant to the version resource itself.
        var documents = await Scoped(context.Documents.FromSqlInterpolated($"""
            SELECT * FROM ControlPlaneResources WHERE Uid IN (
                SELECT Uid FROM (
                    SELECT Uid, ROW_NUMBER() OVER (
                        PARTITION BY json_extract(Payload, {"$." + ownerProperty})
                        ORDER BY CASE WHEN json_extract({activeVersions}, '$."' || json_extract(Payload, {"$." + ownerProperty}) || '"')
                            = json_extract(Payload, '$.version') THEN 1 ELSE 0 END DESC,
                            json_extract(Payload, '$.publishedAt') DESC, Uid DESC) AS Position
                    FROM ControlPlaneResources AS publication WHERE Kind = {kind}
                        AND NOT EXISTS (SELECT 1 FROM ResourceLifecycles AS lifecycle
                            WHERE lifecycle.Uid = publication.Uid AND lifecycle.Kind = publication.Kind AND lifecycle.IsListed = 0)
                        AND json_extract(Payload, {"$." + ownerProperty}) IN (SELECT value FROM json_each({identities})))
                WHERE Position = 1)
            """).AsNoTracking()).Include(value => value.Scope).ToArrayAsync(cancellationToken);
        return documents.Select(value => JsonSerializer.Deserialize<JsonElement>(value.Payload))
            .ToDictionary(value => value.GetProperty(ownerProperty).GetGuid(), value => value.GetProperty("version").GetString()!);
    }

    public async Task<StoredResource<AgentRevision>?> FindRevisionAsync(Guid agentUid, long generation, CancellationToken cancellationToken) =>
        (await LoadFilteredAsync<AgentRevision>($"""
            SELECT * FROM ControlPlaneResources
            WHERE Kind = {AgentResourceKinds.AgentRevision}
              AND json_extract(Payload, '$.agentUid') = {agentUid.ToString()}
              AND json_extract(Payload, '$.agentVersion') = {generation}
            """, cancellationToken)).SingleOrDefault();

    public async Task<StoredResource<AgentRevision>?> FindLatestRevisionAsync(Guid agentUid, CancellationToken cancellationToken)
    {
        var results = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.System => await LoadFilteredAsync<AgentRevision>($"""
                SELECT * FROM ControlPlaneResources
                WHERE Kind = {AgentResourceKinds.AgentRevision}
                  AND json_extract(Payload, '$.agentUid') = {agentUid.ToString()}
                ORDER BY json_extract(Payload, '$.agentVersion') DESC,
                         json_extract(Payload, '$.createdAt') DESC
                LIMIT 1
                """, cancellationToken),
            ControlPlaneAccessMode.Workspace => await LoadFilteredAsync<AgentRevision>($"""
                SELECT * FROM ControlPlaneResources
                WHERE ScopeId = (SELECT Id FROM ResourceScopes WHERE Ref = {ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId).Value})
                  AND Kind = {AgentResourceKinds.AgentRevision}
                  AND json_extract(Payload, '$.agentUid') = {agentUid.ToString()}
                ORDER BY json_extract(Payload, '$.agentVersion') DESC,
                         json_extract(Payload, '$.createdAt') DESC
                LIMIT 1
                """, cancellationToken),
            _ => throw new InvalidOperationException("Control Plane access requires an explicit workspace or system context.")
        };
        return results.SingleOrDefault();
    }

    public Task<StoredResource<AgentDeployment>?> FindDeploymentByRevisionAsync(string revisionName, CancellationToken cancellationToken) =>
        FindDeploymentByRevisionAsync(ResourceNamespace.Default, revisionName, cancellationToken);

    public async Task<StoredResource<AgentDeployment>?> FindDeploymentByRevisionAsync(ResourceNamespace @namespace, string revisionName, CancellationToken cancellationToken)
    {
        var namespaceValue = @namespace.Value;
        var results = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.System => await LoadFilteredAsync<AgentDeployment>($"""
                SELECT * FROM ControlPlaneResources
                WHERE Kind = {AgentResourceKinds.AgentDeployment}
                  AND Namespace = {namespaceValue}
                  AND json_extract(Payload, '$.revisionName') = {revisionName}
                ORDER BY json_extract(Payload, '$.updatedAt') DESC
                LIMIT 1
                """, cancellationToken),
            ControlPlaneAccessMode.Workspace => await LoadFilteredAsync<AgentDeployment>($"""
                SELECT * FROM ControlPlaneResources
                WHERE ScopeId = (SELECT Id FROM ResourceScopes WHERE Ref = {ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId).Value})
                  AND Kind = {AgentResourceKinds.AgentDeployment}
                  AND Namespace = {namespaceValue}
                  AND json_extract(Payload, '$.revisionName') = {revisionName}
                ORDER BY json_extract(Payload, '$.updatedAt') DESC
                LIMIT 1
                """, cancellationToken),
            _ => throw new InvalidOperationException("Control Plane access requires an explicit workspace or system context.")
        };
        return results.SingleOrDefault();
    }

    public Task<IReadOnlyList<StoredResource<AgentDeployment>>> ListDeploymentsForAgentAsync(string agentName, CancellationToken cancellationToken) =>
        ListDeploymentsForAgentAsync(ResourceNamespace.Default, agentName, cancellationToken);

    public async Task<IReadOnlyList<StoredResource<AgentDeployment>>> ListDeploymentsForAgentAsync(ResourceNamespace @namespace, string agentName, CancellationToken cancellationToken) =>
        (await LoadFilteredAsync<AgentDeployment>($"""
            SELECT * FROM ControlPlaneResources
            WHERE Kind = {AgentResourceKinds.AgentDeployment}
              AND Namespace = {@namespace.Value}
              AND json_extract(Payload, '$.agentName') = {agentName}
            """, cancellationToken))
        .OrderByDescending(value => value.Value.UpdatedAt)
        .ToArray();

    public Task<IReadOnlyList<StoredResource<AgentDeployment>>> ListDeploymentsAsync(CancellationToken cancellationToken) =>
        LoadKindAsync<AgentDeployment>(AgentResourceKinds.AgentDeployment, cancellationToken);

    private async Task<IReadOnlyList<StoredResource<T>>> LoadKindAsync<T>(string kind, CancellationToken cancellationToken) where T : Resource
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await Scoped(context.Documents.AsNoTracking()).Include(value => value.Scope)
            .Where(value => value.Kind == kind)
            .OrderBy(value => value.Namespace).ThenBy(value => value.Name)
            .ToArrayAsync(cancellationToken);
        return (await FilterDiscoverableAsync(context, documents, cancellationToken)).Select(Deserialize<T>).ToArray();
    }

    private async Task<IReadOnlyList<StoredResource<T>>> LoadFilteredAsync<T>(FormattableString sql, CancellationToken cancellationToken) where T : Resource
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await Scoped(context.Documents.FromSqlInterpolated(sql).AsNoTracking()).Include(value => value.Scope)
            .ToArrayAsync(cancellationToken);
        return (await FilterDiscoverableAsync(context, documents, cancellationToken)).Select(Deserialize<T>).ToArray();
    }

    private IQueryable<ControlPlaneDocument> Scoped(IQueryable<ControlPlaneDocument> query)
    {
        return requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.System => query,
            ControlPlaneAccessMode.Instance => query.Where(value =>
                value.Scope.Ref == ResourceScopeRef.Instance.Value),
            ControlPlaneAccessMode.TenantAdministration => query.Where(value =>
                value.Scope.Ref == ResourceScopeRef.Tenant(requestContext.Current.TenantId).Value
                || value.Scope.Ref == ResourceScopeRef.Instance.Value),
            ControlPlaneAccessMode.Tenant => query.Where(value =>
                value.Scope.Ref == ResourceScopeRef.Tenant(requestContext.Current.TenantId).Value
                || value.Scope.Ref == ResourceScopeRef.Instance.Value),
            ControlPlaneAccessMode.Workspace => query.Where(value =>
                value.Scope.Ref == ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId).Value
                || value.Scope.Ref == ResourceScopeRef.Tenant(requestContext.Current.TenantId).Value
                || value.Scope.Ref == ResourceScopeRef.Instance.Value),
            _ => throw new InvalidOperationException("Control Plane access requires an explicit workspace or system context.")
        };
    }

    public async Task<ResolvedResourceScope?> ResolveAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.ResourceScopes.AsNoTracking().SingleOrDefaultAsync(value => value.Ref == scopeRef.Value, cancellationToken);
        if (row is null) return null;
        var ancestors = new List<ResourceScope>();
        var parentId = row.ParentScopeId;
        while (parentId is not null)
        {
            var parent = await context.ResourceScopes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == parentId.Value, cancellationToken)
                ?? throw new InvalidOperationException($"Resource scope '{scopeRef}' has a missing parent scope.");
            ancestors.Add(Map(parent));
            parentId = parent.ParentScopeId;
        }
        return new(Map(row), ancestors);
    }

    private ResourceScopeRef ResolveWriteScopeRef(Resource resource)
    {
        if (requestContext.AccessMode == ControlPlaneAccessMode.Workspace)
            return ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId);
        if (requestContext.AccessMode == ControlPlaneAccessMode.Tenant)
            return ResourceScopeRef.Tenant(requestContext.Current.TenantId);
        if (requestContext.AccessMode == ControlPlaneAccessMode.TenantAdministration)
            return ResourceScopeRef.Tenant(requestContext.Current.TenantId);
        if (requestContext.AccessMode == ControlPlaneAccessMode.Instance)
            return ResourceScopeRef.Instance;
        if (requestContext.AccessMode == ControlPlaneAccessMode.System)
            return resource.ScopeRef ?? ResourceScopeRef.Instance;
        throw new InvalidOperationException("Control Plane access requires an explicit workspace or system context.");
    }

    private async Task<IReadOnlyList<StoredResource<T>>> ListScopedAsync<T>(ResourceScopeRef targetScopeRef, string kind, int skip, int take, bool visible, CancellationToken cancellationToken,
        ResourceNamespace? @namespace = null) where T : Resource
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 1000);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var target = await RequireScopeAsync(context, targetScopeRef, cancellationToken);
        if (visible) await EnsureCanReadAsync(context, target, cancellationToken);
        else await EnsureCanReadInventoryAsync(context, target, cancellationToken);
        var scopeIds = visible ? await VisibleScopeIdsAsync(context, target, cancellationToken) : [target.Id];
        var query = context.Documents.AsNoTracking().Where(value => value.Kind == kind);
        query = query.Where(value => scopeIds.Contains(value.ScopeId));
        if (@namespace is { } exactNamespace)
            query = query.Where(value => value.Namespace == exactNamespace.Value);
        if (!visible)
        {
            var exact = await query.Include(value => value.Scope).OrderBy(value => value.Namespace).ThenBy(value => value.Name)
                .Skip(skip).Take(take).ToArrayAsync(cancellationToken);
            return exact.Select(Deserialize<T>).ToArray();
        }
        var candidates = await query.Include(value => value.Scope).OrderBy(value => value.ScopeId).ThenBy(value => value.Namespace).ThenBy(value => value.Name).ToArrayAsync(cancellationToken);
        var documents = (await FilterDiscoverableAsync(context, candidates, cancellationToken)).Skip(skip).Take(take);
        return documents.Select(Deserialize<T>).ToArray();
    }

    private ResourceScopeRef CurrentScopeRef() => requestContext.AccessMode switch
    {
        ControlPlaneAccessMode.System => ResourceScopeRef.Instance,
        ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
        ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(requestContext.Current.TenantId),
        ControlPlaneAccessMode.Tenant => ResourceScopeRef.Tenant(requestContext.Current.TenantId),
        ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId),
        _ => throw new InvalidOperationException("Control Plane access requires an explicit tenant, workspace, or system context.")
    };

    private async Task<bool> CanReadAsync(ResourceManagementDbContext context, ResourceScopeRow scope, CancellationToken cancellationToken)
    {
        if (requestContext.AccessMode == ControlPlaneAccessMode.System) return true;
        if (requestContext.AccessMode is not (ControlPlaneAccessMode.Instance or ControlPlaneAccessMode.TenantAdministration or ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.Workspace)) return false;
        var current = await RequireScopeAsync(context, CurrentScopeRef(), cancellationToken);
        return (await EffectiveVisibleScopeIdsAsync(context, current, cancellationToken)).Contains(scope.Id);
    }

    private async Task<bool> CanDiscoverAsync(ResourceManagementDbContext context, ControlPlaneDocument document,
        CancellationToken cancellationToken)
    {
        var targetRef = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration =>
                ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId),
            _ => default
        };
        if (targetRef == default || document.Scope.Ref == targetRef.Value)
            return true;
        return (await FilterDiscoverableAsync(context, [document], cancellationToken)).Length == 1;
    }

    private async Task<ControlPlaneDocument[]> FilterDiscoverableAsync(ResourceManagementDbContext context,
        IEnumerable<ControlPlaneDocument> documents, CancellationToken cancellationToken)
    {
        var candidates = documents.ToArray();
        if (candidates.Length == 0)
            return candidates;
        var targetRef = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration =>
                ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId),
            _ => default
        };
        if (targetRef == default) return candidates;
        var tenantRef = ResourceScopeRef.Tenant(requestContext.Current.TenantId);
        var sources = await LoadAccessPolicySourcesAsync(context,
            candidates.Where(value => value.Scope.Ref != targetRef.Value), cancellationToken);
        var ancestorUids = candidates.Where(value => value.Scope.Ref != targetRef.Value)
            .Select(value => sources.TryGetValue(value.Uid, out var source) ? source.Document.Uid : value.Uid)
            .Distinct().ToArray();
        var policies = await context.ResourceAccessPolicies.AsNoTracking()
            .Where(value => ancestorUids.Contains(value.ResourceUid))
            .ToDictionaryAsync(value => value.ResourceUid, cancellationToken);
        return candidates.Where(value =>
        {
            var source = sources.TryGetValue(value.Uid, out var inherited) ? inherited.Document : value;
            return value.Scope.Ref == targetRef.Value
                || policies.TryGetValue(source.Uid, out var policy)
                && MatchesAccessIdentity(policy, source)
                && GrantsDiscover(policy.GrantsJson, targetRef, tenantRef);
        }).ToArray();
    }

    private static async Task<Dictionary<Guid, (ControlPlaneDocument Document, ResourceAccessIdentity Identity)>>
        LoadAccessPolicySourcesAsync(ResourceManagementDbContext context,
            IEnumerable<ControlPlaneDocument> documents, CancellationToken cancellationToken)
    {
        var candidates = documents.ToArray();
        var operations = candidates.Where(value => value.Kind == ConnectedServiceResourceKinds.ConnectedServiceOperation)
            .Select(value => Deserialize<ConnectedServiceOperationResource>(value).Value).ToArray();
        var projections = candidates.Where(value => value.Kind is "Tool" or "ToolDefinition" or "ToolDefinitionVersion")
            .Select(value => (Document: value, Source: ResourceAccessPolicyLink.Read(value.Payload)))
            .Where(value => value.Source.HasValue).ToArray();
        var result = new Dictionary<Guid, (ControlPlaneDocument, ResourceAccessIdentity)>();
        if (operations.Length == 0 && projections.Length == 0) return result;
        var sourceUids = operations.Select(value => value.Definition.Service.ServiceUid)
            .Concat(projections.Select(value => value.Source!.Value.Uid)).Distinct().ToArray();
        var sources = await context.Documents.AsNoTracking().Include(value => value.Scope)
            .Where(value => sourceUids.Contains(value.Uid)).ToDictionaryAsync(value => value.Uid, cancellationToken);
        foreach (var operation in operations)
        {
            if (sources.TryGetValue(operation.Definition.Service.ServiceUid, out var document)
                && document.Kind == ConnectedServiceResourceKinds.ConnectedService
                && ConnectedServiceOperationAccessPolicy.GetSource(operation,
                    Deserialize<ConnectedServiceResource>(document).Value) is { } identity)
                result.Add(operation.Uid, (document, identity));
        }
        foreach (var (projection, link) in projections)
        {
            var (uid, kind) = link!.Value;
            if (sources.TryGetValue(uid, out var source) && source.Uid != projection.Uid
                && source.Kind == kind && source.Kind is not ("Tool" or "ToolDefinition" or "ToolDefinitionVersion")
                && source.Scope.Ref == projection.Scope.Ref && source.Namespace == projection.Namespace)
                result.Add(projection.Uid, (source, new(uid, ResourceScopeRef.Parse(source.Scope.Ref),
                    ResourceNamespace.Parse(source.Namespace), source.Kind)));
        }
        return result;
    }

    private static bool MatchesAccessIdentity(ResourceAccessPolicyRow policy, ControlPlaneDocument document)
    {
        if (policy.OwnerScopeRef != document.Scope.Ref || policy.Namespace != document.Namespace
            || policy.Kind != document.Kind) return false;
        if (policy.Generation is null && policy.Version is null) return true;
        using var payload = JsonDocument.Parse(document.Payload);
        var root = payload.RootElement;
        var generation = root.TryGetProperty("generation", out var generationValue)
            && generationValue.TryGetInt64(out var parsed) ? parsed : 0;
        var version = root.TryGetProperty("version", out var versionValue)
            && versionValue.ValueKind == JsonValueKind.String ? versionValue.GetString() : null;
        return (policy.Generation is null || policy.Generation == generation)
            && (policy.Version is null || policy.Version == version);
    }

    private static bool GrantsDiscover(string grantsJson, ResourceScopeRef targetRef, ResourceScopeRef tenantRef) =>
        (JsonSerializer.Deserialize<ResourceAccessGrant[]>(grantsJson, JsonOptions) ?? []).Any(grant =>
            grant.Actions.Contains(ResourceAccessAction.Discover)
            && (grant.TargetScopeRef == targetRef
                || grant.TargetScopeRef == tenantRef && grant.IncludeDescendants));

    private async Task EnsureCanReadInventoryAsync(ResourceManagementDbContext context, ResourceScopeRow scope, CancellationToken cancellationToken)
    {
        // Raw inventories bypass discovery filtering and retain the exact administrative owner boundary.
        if (requestContext.AccessMode == ControlPlaneAccessMode.TenantAdministration && scope.Ref != CurrentScopeRef().Value)
            throw new ResourceScopeAccessDeniedException(ResourceScopeRef.Parse(scope.Ref));
        await EnsureCanReadAsync(context, scope, cancellationToken);
    }

    private async Task EnsureCanReadAsync(ResourceManagementDbContext context, ResourceScopeRow scope, CancellationToken cancellationToken)
    {
        if (!await CanReadAsync(context, scope, cancellationToken))
            throw new ResourceScopeAccessDeniedException(ResourceScopeRef.Parse(scope.Ref));
    }

    private void EnsureCanWrite(ResourceScopeRef scopeRef)
    {
        var allowed = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.System => true,
            ControlPlaneAccessMode.Instance => scopeRef == ResourceScopeRef.Instance,
            ControlPlaneAccessMode.TenantAdministration => scopeRef == ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.Tenant => scopeRef == ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.Workspace => scopeRef == ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId),
            _ => false
        };
        if (!allowed) throw new InvalidOperationException($"The current Control Plane context cannot write scope '{scopeRef}'.");
    }

    private static async Task<ResourceScopeRow> RequireScopeAsync(ResourceManagementDbContext context, ResourceScopeRef scopeRef, CancellationToken cancellationToken) =>
        await context.ResourceScopes.SingleOrDefaultAsync(value => value.Ref == scopeRef.Value, cancellationToken)
        ?? throw new InvalidOperationException($"Resource scope '{scopeRef}' does not exist.");

    private static async Task<long[]> VisibleScopeIdsAsync(ResourceManagementDbContext context, ResourceScopeRow target, CancellationToken cancellationToken)
    {
        var result = new List<long> { target.Id };
        var parentId = target.ParentScopeId;
        while (parentId is not null)
        {
            var parent = await context.ResourceScopes.AsNoTracking().SingleOrDefaultAsync(value => value.Id == parentId.Value, cancellationToken)
                ?? throw new InvalidOperationException($"Resource scope '{target.Ref}' has a missing parent scope.");
            result.Add(parent.Id);
            parentId = parent.ParentScopeId;
        }
        return [.. result];
    }

    private Task<long[]> EffectiveVisibleScopeIdsAsync(
        ResourceManagementDbContext context,
        ResourceScopeRow target,
        CancellationToken cancellationToken) =>
        requestContext.AccessMode is ControlPlaneAccessMode.Instance
            ? Task.FromResult(new[] { target.Id })
            : VisibleScopeIdsAsync(context, target, cancellationToken);

    private static ResourceScope Map(ResourceScopeRow row) => new(
        row.Id,
        ResourceScopeRef.Parse(row.Ref),
        Enum.Parse<ResourceScopeKind>(row.Kind, true),
        row.TargetKey,
        row.ParentScopeId);

    private static async Task SaveAsync(ResourceManagementDbContext context, CancellationToken cancellationToken)
    {
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) { throw new ResourceConcurrencyException(exception.InnerException?.Message ?? exception.Message); }
    }

    private static T ApplySystemState<T>(T resource, Guid uid, ResourceScopeRef scopeRef, string etag) where T : Resource =>
        (T)resource.WithSystemState(uid, scopeRef, etag);

    private static string NewETag() => $"\"{Guid.NewGuid():N}\"";

    private sealed record ResourceGovernanceEnvelope
    {
        public ResourceGovernance Governance { get; init; } = ResourceGovernance.User;
    }

}

public static class SqliteResourceManagementServiceCollectionExtensions
{
    public static IServiceCollection AddSqliteResourceManagement(this IServiceCollection services, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.TryAddSingleton<ICurrentRequestContext, UnavailableRequestContext>();
        services.TryAddSingleton<IResourceGovernanceContext, ResourceGovernanceContext>();
        services.TryAddSingleton<ITriggerExecutionContext, TriggerExecutionContextAdapter>();
        services.AddDbContextFactory<ResourceManagementDbContext>(options => options.UseSqlite(connectionString));
        services.AddSingleton<IResourceStore, SqliteResourceStore>();
        services.AddSingleton<IResourceCatalogMaterializationStore>(provider => (SqliteResourceStore)provider.GetRequiredService<IResourceStore>());
        services.AddSingleton<ISourceChannelSnapshotHistory>(provider => (SqliteResourceStore)provider.GetRequiredService<IResourceStore>());
        services.AddSingleton<IAgentModelProfileAdoptionStore>(provider => (SqliteResourceStore)provider.GetRequiredService<IResourceStore>());
        services.AddSingleton<IAgentToolSetAdoptionStore>(provider => (SqliteResourceStore)provider.GetRequiredService<IResourceStore>());
        services.AddSingleton<IToolSetRelayAdoptionStore>(provider => (SqliteResourceStore)provider.GetRequiredService<IResourceStore>());
        services.AddSingleton<IToolRelayPublicationStore>(provider => (SqliteResourceStore)provider.GetRequiredService<IResourceStore>());
        services.AddSingleton<IAgentResourceQueries>(provider => (SqliteResourceStore)provider.GetRequiredService<IResourceStore>());
        services.AddSingleton<IModelProfileLookupQueries>(provider => (SqliteResourceStore)provider.GetRequiredService<IResourceStore>());
        services.AddSingleton<IAgentProfileUsageQueries>(provider => (SqliteResourceStore)provider.GetRequiredService<IResourceStore>());
        services.AddSingleton<IResourceScopeResolver>(provider => (SqliteResourceStore)provider.GetRequiredService<IResourceStore>());
        services.AddSingleton<IResourceAccessPolicyStore, SqliteResourceAccessPolicyStore>();
        services.AddSingleton<IResourceLifecycleStore, SqliteResourceLifecycleStore>();
        services.AddSingleton<ITriggerOccurrenceStore, SqliteTriggerOccurrenceStore>();
        services.AddSingleton<SqliteIdentityStore>();
        services.AddSingleton<IIdentityStore>(provider => provider.GetRequiredService<SqliteIdentityStore>());
        services.AddSingleton<ISecurityAuditStore>(provider => provider.GetRequiredService<SqliteIdentityStore>());
        services.AddSingleton<IPersonalAccessTokenStore>(provider => provider.GetRequiredService<SqliteIdentityStore>());
        return services;
    }
}

internal sealed class TriggerExecutionContextAdapter(ICurrentRequestContext context) : ITriggerExecutionContext
{
    public bool IsInitialized => context.IsInitialized;
    public TriggerExecutionIdentity Current => new(context.Current.TenantId, context.Current.WorkspaceId, context.Current.PrincipalId);
}

public static class SqliteControlPlaneServiceCollectionExtensions
{
    public static IServiceCollection AddSqliteControlPlane(this IServiceCollection services, string connectionString) =>
        services.AddSqliteResourceManagement(connectionString);
}
