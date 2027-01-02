using System.Text.Json;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

public sealed class PostgreSqlResourceLifecycleStore(IDbContextFactory<ResourceManagementDbContext> contextFactory) : IResourceLifecycleStore
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public async Task<ResourceLifecycleSnapshot?> GetAsync(ResourceLifecycleTarget target, CancellationToken ct)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var row = await Exact(context, target).AsNoTracking().SingleOrDefaultAsync(ct);
        return row is null ? null : Snapshot(row);
    }

    public async Task<ResourceLifecycleSnapshot> PutAsync(ResourceLifecycleState state, string? ifMatch, CancellationToken ct)
    {
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var etag = $"\"{Guid.NewGuid():N}\"";
        var replacement = state.Replacement is { } target ? JsonSerializer.Serialize(target, Json) : null;
        if (ifMatch is null)
        {
            var address = state.Target.Address;
            context.ResourceLifecycles.Add(new()
            {
                Uid = state.Target.Uid,
                ScopeRef = address.ScopeRef.Value,
                Namespace = address.Namespace.Value,
                Kind = address.Kind,
                Name = address.Name,
                Version = state.Target.Version ?? string.Empty,
                IsListed = state.IsListed,
                IsDeprecated = state.IsDeprecated,
                ReplacementJson = replacement,
                ETag = etag
            });
            try { await context.SaveChangesAsync(ct); }
            catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                throw new ResourceConcurrencyException("Lifecycle state already exists for the resource UID, kind and version.");
            }
        }
        else
        {
            var changed = await Exact(context, state.Target).Where(row => row.ETag == ifMatch).ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.IsListed, state.IsListed)
                .SetProperty(row => row.IsDeprecated, state.IsDeprecated)
                .SetProperty(row => row.ReplacementJson, replacement)
                .SetProperty(row => row.ETag, etag), ct);
            if (changed != 1)
                throw new ResourceConcurrencyException("The exact lifecycle target or its ETag has changed.");
        }
        return new(state, etag);
    }

    public async Task<IReadOnlySet<Guid>> FindUnlistedAsync(IReadOnlyCollection<Guid> candidates, CancellationToken ct)
    {
        var result = new HashSet<Guid>();
        if (candidates.Count == 0) return result;
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        foreach (var window in candidates.Distinct().Chunk(512))
        {
            var unlisted = await context.ResourceLifecycles.Where(row => !row.IsListed && !ResourceLifecycleKinds.SharedUidKinds.Contains(row.Kind) && window.Contains(row.Uid))
                .Select(row => row.Uid).ToArrayAsync(ct);
            result.UnionWith(unlisted);
        }
        return result;
    }

    public async Task<IReadOnlySet<ResourceLifecycleTarget>> FindUnlistedTargetsAsync(
        IReadOnlyCollection<ResourceLifecycleTarget> candidates, CancellationToken ct)
    {
        var result = new HashSet<ResourceLifecycleTarget>();
        if (candidates.Count == 0) return result;
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        foreach (var group in candidates.GroupBy(target => (target.Address.Kind, Version: target.Version ?? string.Empty)))
        {
            var requested = group.ToHashSet();
            foreach (var window in requested.Select(target => target.Uid).Distinct().Chunk(512))
            {
                var rows = await context.ResourceLifecycles.AsNoTracking().Where(row => !row.IsListed
                    && row.Kind == group.Key.Kind && row.Version == group.Key.Version && window.Contains(row.Uid)).ToArrayAsync(ct);
                result.UnionWith(rows.Select(Target).Where(requested.Contains));
            }
        }
        return result;
    }

    public async Task<IReadOnlyList<ResourceLifecycleSnapshot>> ListAsync(ResourceScopeRef scopeRef, int skip, int take, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        var rows = await context.ResourceLifecycles.AsNoTracking().Where(row => row.ScopeRef == scopeRef.Value)
            .OrderBy(row => row.Namespace).ThenBy(row => row.Kind).ThenBy(row => row.Name).ThenBy(row => row.Version).ThenBy(row => row.Uid)
            .Skip(skip).Take(Math.Min(take, 1000)).ToArrayAsync(ct);
        return rows.Select(Snapshot).ToArray();
    }

    private static ResourceLifecycleTarget Target(ResourceLifecycleRow row) => new(row.Uid,
        new(ResourceScopeRef.Parse(row.ScopeRef), ResourceNamespace.Parse(row.Namespace), row.Kind, row.Name),
        row.Version.Length == 0 ? null : row.Version);

    private static ResourceLifecycleSnapshot Snapshot(ResourceLifecycleRow row) => new(new(Target(row), row.IsListed, row.IsDeprecated,
        row.ReplacementJson is { } replacement ? JsonSerializer.Deserialize<ResourceLifecycleTarget>(replacement, Json) : null), row.ETag);

    private static IQueryable<ResourceLifecycleRow> Exact(ResourceManagementDbContext context, ResourceLifecycleTarget target) =>
        context.ResourceLifecycles.Where(row => row.Uid == target.Uid && row.ScopeRef == target.Address.ScopeRef.Value
            && row.Namespace == target.Address.Namespace.Value && row.Kind == target.Address.Kind && row.Name == target.Address.Name
            && row.Version == (target.Version ?? string.Empty));
}

internal sealed class ResourceLifecycleRow
{
    public Guid Uid { get; set; }
    public required string ScopeRef { get; set; }
    public required string Namespace { get; set; }
    public required string Kind { get; set; }
    public required string Name { get; set; }
    public required string Version { get; set; }
    public bool IsListed { get; set; }
    public bool IsDeprecated { get; set; }
    public string? ReplacementJson { get; set; }
    public required string ETag { get; set; }

    internal static void Configure(ModelBuilder modelBuilder)
    {
        var lifecycle = modelBuilder.Entity<ResourceLifecycleRow>();
        lifecycle.ToTable("ResourceLifecycles");
        lifecycle.HasKey(row => new { row.Uid, row.Kind, row.Version });
        lifecycle.HasIndex(row => row.ScopeRef);
        lifecycle.Property(row => row.Uid).ValueGeneratedNever();
        lifecycle.Property(row => row.ScopeRef).HasMaxLength(128);
        lifecycle.Property(row => row.Namespace).HasMaxLength(128);
        lifecycle.Property(row => row.Kind).HasMaxLength(256);
        lifecycle.Property(row => row.Name).HasMaxLength(256);
        lifecycle.Property(row => row.Version).HasMaxLength(128);
        lifecycle.Property(row => row.ETag).HasMaxLength(64).IsConcurrencyToken();
    }
}
