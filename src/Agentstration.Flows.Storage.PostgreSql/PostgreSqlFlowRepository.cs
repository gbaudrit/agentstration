using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Flows.Storage.PostgreSql;

public sealed class FlowDbContext(DbContextOptions<FlowDbContext> options) : DbContext(options)
{
    internal DbSet<FlowDocument> Documents => Set<FlowDocument>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("flow");
        var document = modelBuilder.Entity<FlowDocument>();
        document.ToTable("FlowResources");
        document.HasKey(value => value.Key);
        document.Property(value => value.WorkspaceId);
        document.Property(value => value.ScopeRef).HasMaxLength(64);
        document.Property(value => value.Key).HasMaxLength(512);
        document.Property(value => value.FlowId).HasMaxLength(128);
        document.Property(value => value.Namespace).HasMaxLength(128);
        document.Property(value => value.Version).HasMaxLength(128);
        document.Property(value => value.Status);
        document.Property(value => value.ETag).HasMaxLength(64).IsConcurrencyToken();
        document.Property(value => value.UpdatedAt).HasConversion(value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
        document.HasIndex(value => new { value.ScopeRef, value.Namespace, value.Kind, value.FlowId, value.Version });
        document.HasIndex(value => new { value.WorkspaceId, value.Kind, value.TenantId, value.PrincipalId, value.UpdatedAt, value.Key });
        document.HasIndex(value => new { value.WorkspaceId, value.Kind, value.TenantId, value.PrincipalId, value.Status, value.UpdatedAt, value.Key });
        document.HasIndex(value => new { value.WorkspaceId, value.Kind, value.TenantId, value.PrincipalId, value.Namespace, value.FlowId, value.UpdatedAt, value.Key });
        document.HasIndex(value => new { value.WorkspaceId, value.Kind, value.TenantId, value.PrincipalId, value.Namespace, value.FlowId, value.Status, value.UpdatedAt, value.Key });
    }
}

internal sealed class FlowDocument
{
    public Guid WorkspaceId { get; set; }
    public required string ScopeRef { get; set; }
    public required string Key { get; set; }
    public required string Kind { get; set; }
    public required string FlowId { get; set; }
    public string Namespace { get; set; } = ResourceNamespace.DefaultValue;
    public string? Version { get; set; }
    public Guid TenantId { get; set; }
    public Guid PrincipalId { get; set; }
    public FlowRunStatus? Status { get; set; }
    public required string Payload { get; set; }
    public required string ETag { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed partial class PostgreSqlFlowRepository(IDbContextFactory<FlowDbContext> contextFactory, TimeProvider timeProvider, IFlowPayloadPersistence? payloads = null) : IFlowRepository
{
    private const string DefinitionKind = "definition";
    private const string MetadataKind = "metadata";
    private const string VersionKind = "version";
    private const string RunKind = "run";
    private const string DraftKind = "draft";
    private const string RunEventKind = "runEvent";
    private const string InputRequestKind = "inputRequest";
    private const string ToolResponseKind = "toolResponse";
    private static readonly JsonSerializerOptions JsonOptions = ExecutionOriginPersistence.Options();

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (!await context.Database.CanConnectAsync(cancellationToken)) throw new InvalidOperationException("The PostgreSQL Flow store is not accessible.");
        await MigrateLegacyDefinitionScopesAsync(context, cancellationToken);
        await MinimizeLegacyAgentAdoptionReceiptsAsync(context, cancellationToken);
    }

    public async Task<StoredFlow> CreateAsync(FlowResource definition, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        FlowValidator.ValidateIdentity(definition);
        var document = Document(definition.ScopeRef, DefinitionKey(definition.ScopeRef, definition.Id), DefinitionKind, definition.Id, null, definition, now);
        var metadata = Document(definition.ScopeRef, MetadataKey(definition), MetadataKind, definition.Id, null, definition.ResourceMetadata, now);
        context.Documents.AddRange(document, metadata);
        await SaveCreateAsync(context, cancellationToken);
        return new StoredFlow(definition with { MetadataETag = metadata.ETag }, document.ETag, now);
    }

    public async Task<StoredFlow?> GetByUidAsync(Guid uid, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await context.Documents.AsNoTracking()
            .Where(value => value.Kind == DefinitionKind)
            .ToArrayAsync(cancellationToken);
        var matches = documents.Select(ToFlow).Where(value => value.Value.Uid == uid).Take(2).ToArray();
        return matches.Length switch
        {
            0 => null,
            1 => await WithMetadataAsync(context, matches[0], cancellationToken),
            _ => throw new InvalidOperationException($"Flow UID '{uid:D}' is not unique.")
        };
    }

    public async Task<StoredFlow?> GetExactAsync(ResourceScopeRef scopeRef, FlowId id, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.AsNoTracking().SingleOrDefaultAsync(value => value.Key == DefinitionKey(scopeRef, id), cancellationToken);
        return document is null ? null : await WithMetadataAsync(context, ToFlow(document), cancellationToken);
    }

    public async Task<FlowPage> ListExactAsync(ResourceScopeRef scopeRef, int skip, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 200);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var prefix = ScopePrefix(scopeRef);
        var documents = await context.Documents.AsNoTracking().Where(value => value.Key.StartsWith(prefix) && value.Kind == DefinitionKind)
            .OrderBy(value => value.Namespace).ThenBy(value => value.FlowId).Skip(skip).Take(take + 1).ToArrayAsync(cancellationToken);
        return await ToFlowPageAsync(context, documents, take, cancellationToken);
    }

    public async Task<FlowPage> ListExactAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, int skip, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 200);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var prefix = ScopePrefix(scopeRef);
        var documents = await context.Documents.AsNoTracking()
            .Where(value => value.Key.StartsWith(prefix) && value.Kind == DefinitionKind && value.Namespace == @namespace.Value)
            .OrderBy(value => value.FlowId).Skip(skip).Take(take + 1).ToArrayAsync(cancellationToken);
        return await ToFlowPageAsync(context, documents, take, cancellationToken);
    }

    public async Task<StoredFlow> UpdateAsync(FlowResource definition, string expectedETag, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.SingleOrDefaultAsync(value => value.Key == DefinitionKey(definition.ScopeRef, definition.Id), cancellationToken)
            ?? throw new FlowNotFoundException(definition.Id);
        if (!string.Equals(document.ETag, expectedETag, StringComparison.Ordinal)) throw new FlowConcurrencyException("The supplied ETag does not match the current Flow version.");
        var now = timeProvider.GetUtcNow();
        document.Payload = JsonSerializer.Serialize(definition, JsonOptions);
        document.ETag = NewETag();
        document.UpdatedAt = now;
        await SaveUpdateAsync(context, cancellationToken);
        return await WithMetadataAsync(context, new StoredFlow(definition, document.ETag, now), cancellationToken);
    }

    public async Task DeleteExactAsync(ResourceScopeRef scopeRef, FlowId id, string? expectedETag, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var definition = await context.Documents.SingleOrDefaultAsync(value => value.Key == DefinitionKey(scopeRef, id), cancellationToken)
            ?? throw new FlowNotFoundException(id);
        if (expectedETag is not null && !string.Equals(definition.ETag, expectedETag, StringComparison.Ordinal))
            throw new FlowConcurrencyException("The supplied ETag does not match the current Flow version.");
        var metadataKey = MetadataKey(ToFlow(definition).Value);
        var owned = await context.Documents.Where(row => row.Key == metadataKey ||
            (row.ScopeRef == scopeRef.Value && row.Namespace == id.Namespace.Value && row.FlowId == id.Value
                && (row.Kind == VersionKind || row.Kind == DraftKind))).ToArrayAsync(cancellationToken);
        context.Documents.RemoveRange(owned);
        context.Documents.Remove(definition);
        await SaveUpdateAsync(context, cancellationToken);
    }

    public async Task<StoredFlowVersion> CreateVersionAsync(FlowVersion version, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var document = Document(version.ScopeRef, VersionKey(version.ScopeRef, version.FlowId, version.Version), VersionKind, version.FlowId, version.Version, version, now);
        context.Documents.Add(document);
        await SaveCreateAsync(context, cancellationToken);
        return new StoredFlowVersion(version, document.ETag, now);
    }

    public async Task<StoredFlowVersion?> GetVersionExactAsync(ResourceScopeRef scopeRef, FlowId id, string version, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.AsNoTracking().SingleOrDefaultAsync(value => value.Key == VersionKey(scopeRef, id, version), cancellationToken);
        return document is null ? null : ToVersion(document);
    }

    public async Task<IReadOnlyList<StoredFlowVersion>> ListVersionsExactAsync(ResourceScopeRef scopeRef, FlowId id, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await VersionDocuments(context, scopeRef, id).AsNoTracking()
            .OrderBy(value => value.Version).ToArrayAsync(cancellationToken);
        return documents.Select(ToVersion).ToArray();
    }

    public async Task<FlowVersionPage> ListVersionsPageExactAsync(ResourceScopeRef scopeRef, FlowId id,
        int skip, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 200);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await VersionDocuments(context, scopeRef, id).AsNoTracking()
            .OrderBy(value => value.Version).Skip(skip).Take(take + 1).ToArrayAsync(cancellationToken);
        return new(documents.Take(take).Select(ToVersion).ToArray(), documents.Length > take);
    }

    private static IQueryable<FlowDocument> VersionDocuments(FlowDbContext context, ResourceScopeRef scopeRef, FlowId id) =>
        context.Documents.Where(value => value.ScopeRef == scopeRef.Value && value.Namespace == id.Namespace.Value
            && value.Kind == VersionKind && value.FlowId == id.Value);

    public async Task<StoredFlowRun> CreateRunAsync(FlowRun run, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var document = Document(run.Scope.ScopeRef, RunKey(run.Scope.ScopeRef, run.Id), RunKind, run.FlowId, run.FlowVersion, run, now);
        document.TenantId = run.Scope.TenantId;
        document.PrincipalId = run.Scope.PrincipalId;
        document.Status = run.Status;
        context.Documents.Add(document);
        // An event may have arrived before its Run. Preserve its sequence and observations.
        var headerKey = MetricKey(run.ExecutionScopeRef, run.Id, ExecutionMetricCursor.Header);
        if (!await context.Documents.AnyAsync(value => value.Key == headerKey, cancellationToken))
            context.Documents.Add(MetricDocument(run.ExecutionScopeRef, run.Id, now,
                new(ExecutionMetricCursor.Header, new ExecutionMetricCursor().Serialize())));
        await SaveCreateAsync(context, cancellationToken);
        return new StoredFlowRun(run, document.ETag, now);
    }

    public async Task<StoredFlowRun?> GetRunExactAsync(ResourceScopeRef executionScopeRef, string runId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.AsNoTracking().SingleOrDefaultAsync(value => value.Key == RunKey(executionScopeRef, runId), cancellationToken);
        return document is null ? null : ToRun(document);
    }

    public async Task<StoredFlowRun?> GetRunAsync(FlowRunScope scope, string runId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.AsNoTracking().SingleOrDefaultAsync(value =>
            value.Key == RunKey(scope.ScopeRef, runId)
            && value.TenantId == scope.TenantId
            && value.PrincipalId == scope.PrincipalId,
            cancellationToken);
        return document is null ? null : ToRun(document);
    }

    public async Task<FlowRunPage> ListRunsAsync(FlowRunScope scope, FlowId? flowId, FlowRunStatus? status, int skip, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 200);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Documents.AsNoTracking().Where(value =>
            value.ScopeRef == scope.ScopeRef.Value
            && value.Kind == RunKind
            && value.TenantId == scope.TenantId
            && value.PrincipalId == scope.PrincipalId);
        if (flowId is not null)
        {
            var namespaceValue = flowId.Value.Namespace.Value;
            query = query.Where(value => value.Namespace == namespaceValue && value.FlowId == flowId.Value.Value);
        }
        if (status is not null) query = query.Where(value => value.Status == status);
        var documents = await query.OrderByDescending(value => value.UpdatedAt).ThenByDescending(value => value.Key)
            .Skip(skip).Take(take + 1).ToArrayAsync(cancellationToken);
        return new FlowRunPage(documents.Take(take).Select(ToRun).ToArray(), documents.Length > take);
    }

    public async Task<FlowRunPage> ListRunsAsync(WorkspaceId workspaceId, FlowId? flowId, FlowRunStatus? status, int skip, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        take = Math.Min(take, 200);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Documents.AsNoTracking().Where(value => value.WorkspaceId == workspaceId.Value && value.Kind == RunKind);
        if (flowId is not null)
        {
            var namespaceValue = flowId.Value.Namespace.Value;
            query = query.Where(value => value.Namespace == namespaceValue && value.FlowId == flowId.Value.Value);
        }
        var documents = await query.OrderByDescending(value => value.UpdatedAt).Skip(skip).Take(take + 1).ToArrayAsync(cancellationToken);
        var runs = documents.Select(ToRun);
        if (status is not null) runs = runs.Where(value => value.Value.Status == status);
        var items = runs.Take(take).ToArray();
        return new FlowRunPage(items, documents.Length > take);
    }

    public async Task<IReadOnlyList<FlowRunKey>> ListRecoverableRunsAsync(FlowRunKey? after, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documentsQuery = after is { } cursor
            ? context.Documents.FromSqlInterpolated($"""SELECT * FROM flow."FlowResources" WHERE "Key" > {RunKey(cursor.ScopeRef, cursor.RunId)}""")
            : context.Documents;
        var query = documentsQuery.AsNoTracking().Where(value => value.Kind == RunKind
            && (value.Status == FlowRunStatus.Pending || value.Status == FlowRunStatus.Running
                || value.Status == FlowRunStatus.WaitingForInput || value.Status == FlowRunStatus.WaitingForChild));
        var documents = await query.OrderBy(value => value.Key).Take(Math.Min(take, 1000))
            .Select(value => new { value.ScopeRef, value.Key }).ToArrayAsync(cancellationToken);
        return documents.Select(value =>
        {
            var scopeRef = ResourceScopeRef.Parse(value.ScopeRef);
            return new FlowRunKey(scopeRef, value.Key[RunKey(scopeRef, string.Empty).Length..]);
        }).ToArray();
    }

    public async Task<FlowRunPage> ListRunsByAgentBindingAsync(FlowRunAgentBindingQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.AgentUid == Guid.Empty || query.Take is < 1 or > 100)
            throw new ArgumentException("A bounded attested Agent identity is required.", nameof(query));
        var scope = query.Invocation;
        var uid = query.AgentUid.ToString("D");
        var revision = query.RevisionUid?.ToString("D") ?? "";
        var generation = query.Generation?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        var hash = query.DefinitionHash ?? "";
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await context.Documents.FromSqlInterpolated($"""
            SELECT * FROM "flow"."FlowResources"
            WHERE "ScopeRef" = {scope.ScopeRef.Value} AND "Kind" = 'run'
              AND "TenantId" = {scope.TenantId} AND "PrincipalId" = {scope.PrincipalId}
              AND COALESCE(jsonb_extract_path_text("Payload"::jsonb, 'scope', 'logicalScopeRef'), "ScopeRef") = {scope.AccessScopeRef.Value}
              AND EXISTS (SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof("Payload"::jsonb -> 'runtimeBindings') = 'array' THEN "Payload"::jsonb -> 'runtimeBindings' ELSE '[]'::jsonb END) AS binding(value)
                WHERE jsonb_extract_path_text(binding.value::jsonb, 'agentUid') = {uid}
                  AND jsonb_extract_path_text(binding.value::jsonb, 'agentScopeRef') = {query.AgentOwner.Value}
                  AND COALESCE(jsonb_extract_path_text(binding.value::jsonb, 'agentNamespace'), 'default') = {query.AgentNamespace.Value}
                  AND LENGTH(jsonb_extract_path_text(binding.value::jsonb, 'participantId')) BETWEEN 1 AND 160
                  AND jsonb_extract_path_text(binding.value::jsonb, 'revisionUid') IS NOT NULL AND jsonb_extract_path_text(binding.value::jsonb, 'revisionUid') <> '00000000-0000-0000-0000-000000000000'
                  AND ({revision} = '' OR jsonb_extract_path_text(binding.value::jsonb, 'revisionUid') = {revision})
                  AND ({generation} = '' OR jsonb_extract_path_text(binding.value::jsonb, 'agentGeneration') = {generation})
                  AND ({hash} = '' OR jsonb_extract_path_text(binding.value::jsonb, 'definitionHash') = {hash}))
              AND ("UpdatedAt" >= {query.WindowStart} OR "Status" NOT IN ({(int)FlowRunStatus.Succeeded},{(int)FlowRunStatus.Failed},{(int)FlowRunStatus.Cancelled},{(int)FlowRunStatus.TimedOut}))
            ORDER BY "UpdatedAt" DESC, "Key" DESC LIMIT {query.Take + 1}
            """).AsNoTracking().ToArrayAsync(cancellationToken);
        return new(documents.Take(query.Take).Select(ToRun).ToArray(), documents.Length > query.Take);
    }

    public async Task<FlowRunPage> ListRunsByIdentityAsync(FlowRunIdentityQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.ResourceUid == Guid.Empty || query.Take is < 1 or > 200)
            throw new ArgumentException("A bounded exact Flow identity is required.", nameof(query));
        var scope = query.Invocation;
        var uid = query.ResourceUid.ToString("D");
        var version = query.Version ?? "";
        var hash = query.DefinitionHash ?? "";
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await context.Documents.FromSqlInterpolated($"""
            SELECT * FROM "flow"."FlowResources"
            WHERE "ScopeRef" = {scope.ScopeRef.Value} AND "Kind" = 'run'
              AND "TenantId" = {scope.TenantId} AND "PrincipalId" = {scope.PrincipalId}
              AND "Namespace" = {query.Namespace.Value}
              AND jsonb_extract_path_text("Payload"::jsonb, 'definitionSnapshot', 'scopeRef') = {query.DefinitionOwner.Value}
              AND jsonb_extract_path_text("Payload"::jsonb, 'definitionSnapshot', 'resourceUid') = {uid}
              AND ({version} = '' OR "Version" = {version})
              AND COALESCE(jsonb_extract_path_text("Payload"::jsonb, 'scope', 'logicalScopeRef'), "ScopeRef") = {scope.AccessScopeRef.Value}
              AND ({hash} = '' OR jsonb_extract_path_text("Payload"::jsonb, 'definitionSnapshot', 'definitionHash') = {hash})
              AND ("UpdatedAt" >= {query.WindowStart} OR "Status" NOT IN ({(int)FlowRunStatus.Succeeded},{(int)FlowRunStatus.Failed},{(int)FlowRunStatus.Cancelled},{(int)FlowRunStatus.TimedOut}))
            ORDER BY "UpdatedAt" DESC, "Key" DESC LIMIT {query.Take + 1}
            """).AsNoTracking().ToArrayAsync(cancellationToken);
        return new(documents.Take(query.Take).Select(ToRun).ToArray(), documents.Length > query.Take);
    }

    public async Task<IReadOnlyList<FlowRunKey>> ListRunKeysAsync(int skip, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await context.Documents.AsNoTracking().Where(value => value.Kind == RunKind)
            .OrderBy(value => value.UpdatedAt).Skip(skip).Take(Math.Min(take, 1000)).ToArrayAsync(cancellationToken);
        return documents.Select(ToRun).Select(value => new FlowRunKey(value.Value.Scope.ScopeRef, value.Value.Id)).ToArray();
    }

    public async Task<StoredFlowRun> UpdateRunAsync(FlowRun run, string expectedETag, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.SingleOrDefaultAsync(value => value.Key == RunKey(run.Scope.ScopeRef, run.Id), cancellationToken)
            ?? throw new FlowRunNotFoundException(run.Id);
        if (!string.Equals(document.ETag, expectedETag, StringComparison.Ordinal)) throw new FlowConcurrencyException("The Flow Run was modified concurrently.");
        var existing = ToRun(document).Value;
        if (existing.Scope != run.Scope)
            throw new FlowConcurrencyException("The Flow Run execution scope is immutable.");
        var now = timeProvider.GetUtcNow();
        document.Payload = Serialize(run);
        document.Status = run.Status;
        document.ETag = NewETag();
        document.UpdatedAt = now;
        await SaveUpdateAsync(context, cancellationToken);
        return new StoredFlowRun(run, document.ETag, now);
    }

    public async Task DeleteRunExactAsync(ResourceScopeRef executionScopeRef, string runId, string expectedETag, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await context.Documents.Where(value =>
            value.ScopeRef == executionScopeRef.Value
            && (value.Key == RunKey(executionScopeRef, runId)
                || (value.FlowId == runId && (value.Kind == RunEventKind || value.Kind == ExecutionMetricCursor.Kind || value.Kind == InputRequestKind || value.Kind == ToolResponseKind))))
            .ToArrayAsync(cancellationToken);
        var run = documents.SingleOrDefault(value => value.Kind == RunKind)
            ?? throw new FlowRunNotFoundException(runId);
        if (!string.Equals(run.ETag, expectedETag, StringComparison.Ordinal))
            throw new FlowConcurrencyException("The supplied ETag does not match the current Flow Run version.");
        context.Documents.RemoveRange(documents);
        await SaveUpdateAsync(context, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<(ResourceScopeRef ScopeRef, FlowId FlowId), string>> ListPublishedVersionsAsync(
        IReadOnlyCollection<(ResourceScopeRef ScopeRef, FlowId FlowId)> flows, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(flows.Count, 200);
        if (flows.Count == 0) return new Dictionary<(ResourceScopeRef, FlowId), string>();
        var keys = flows.Select(flow => $"{flow.ScopeRef.Value}|{flow.FlowId.Namespace.Value}|{flow.FlowId.Value}").Distinct().ToArray();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var publications = await context.Documents.AsNoTracking()
            .Where(value => value.Kind == VersionKind && keys.Contains(value.ScopeRef + "|" + value.Namespace + "|" + value.FlowId))
            .GroupBy(value => new { value.ScopeRef, value.Namespace, value.FlowId })
            .Select(group => group.OrderByDescending(value => value.UpdatedAt).ThenByDescending(value => value.Key).First())
            .ToArrayAsync(cancellationToken);
        return publications.ToDictionary(value => (ResourceScopeRef.Parse(value.ScopeRef), new FlowId(value.FlowId, new(value.Namespace))), value => value.Version!);
    }

    public async Task<StoredFlowDraft> CreateDraftAsync(FlowDraft draft, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var ownerScopeRef = DraftOwnerScope(draft);
        var document = Document(ownerScopeRef, DraftKey(draft.WorkspaceId, ownerScopeRef, draft.FlowId), DraftKind, draft.FlowId, null, draft, now);
        context.Documents.Add(document);
        await SaveCreateAsync(context, cancellationToken);
        return new StoredFlowDraft(draft, document.ETag, now);
    }

    public async Task<StoredFlowDraft?> GetDraftExactAsync(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef, FlowId flowId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.AsNoTracking().SingleOrDefaultAsync(value => value.Key == DraftKey(workspaceId, ownerScopeRef, flowId), cancellationToken);
        return document is null ? null : ToDraft(document);
    }

    public async Task<StoredFlowDraft> UpdateDraftAsync(FlowDraft draft, string expectedETag, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.SingleOrDefaultAsync(value => value.Key == DraftKey(draft.WorkspaceId, DraftOwnerScope(draft), draft.FlowId), cancellationToken)
            ?? throw new FlowNotFoundException(draft.FlowId);
        if (!string.Equals(document.ETag, expectedETag, StringComparison.Ordinal)) throw new FlowConcurrencyException("The supplied ETag does not match the current Flow Draft revision.");
        var now = timeProvider.GetUtcNow();
        document.Payload = JsonSerializer.Serialize(draft, JsonOptions);
        document.ETag = NewETag();
        document.UpdatedAt = now;
        await SaveUpdateAsync(context, cancellationToken);
        return new StoredFlowDraft(draft, document.ETag, now);
    }

    public async Task StoreToolResponseAsync(ResourceScopeRef scopeRef, string runId, string captureId,
        JsonElement capture, DateTimeOffset capturedAt, CancellationToken cancellationToken)
    {
        await using var strategyContext = await contextFactory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            if (!await context.Documents.AnyAsync(value => value.Key == RunKey(scopeRef, runId), cancellationToken))
                throw new FlowRunNotFoundException(runId);
            var key = ToolResponseKey(scopeRef, runId, captureId);
            var existing = await context.Documents.SingleOrDefaultAsync(value => value.Key == key, cancellationToken);
            if (existing is null)
                context.Documents.Add(Document(scopeRef, key, ToolResponseKind, new FlowId(runId), null, capture, capturedAt));
            else
            {
                existing.Payload = Serialize(capture);
                existing.UpdatedAt = capturedAt;
            }
            await SaveUpdateAsync(context, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });
    }

    public async Task<JsonElement?> GetToolResponseAsync(ResourceScopeRef scopeRef, string runId, string captureId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var key = ToolResponseKey(scopeRef, runId, captureId);
        var document = await context.Documents.AsNoTracking().SingleOrDefaultAsync(value => value.Key == key, cancellationToken);
        return document is null ? null : Deserialize<JsonElement>(document);
    }

    public async Task<FlowRunEvent> AppendRunEventAsync(FlowRunEvent runEvent, CancellationToken cancellationToken)
    {
        var owner = await GetRunExactAsync(runEvent.ScopeRef, runEvent.RunId, cancellationToken);
        runEvent = runEvent with { TransientPayloads = owner?.Value.TransientPayloads == true };
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var key = MetricKey(runEvent.ScopeRef, runEvent.RunId, ExecutionMetricCursor.Header);
        var header = await context.Documents.SingleOrDefaultAsync(value => value.Key == key, cancellationToken);
        // Some callers append standalone events before the owning Run exists.
        if (header is null && owner is null)
        {
            header = MetricDocument(runEvent.ScopeRef, runEvent.RunId, runEvent.Timestamp,
                new(ExecutionMetricCursor.Header, new ExecutionMetricCursor().Serialize()));
            context.Documents.Add(header);
        }
        if (header is null) throw new FlowConcurrencyException("Missing Flow metric cursor.");
        var cursor = ExecutionMetricCursor.Parse(header.Payload);
        var sequenced = runEvent with { Sequence = checked(++cursor.Sequence) };
        if (FlowRunUsageMetrics.Record(cursor, sequenced) is { } row)
            context.Documents.Add(MetricDocument(runEvent.ScopeRef, runEvent.RunId, runEvent.Timestamp, row));
        header.Payload = cursor.Serialize();
        header.ETag = NewETag();
        context.Documents.Add(Document(runEvent.ScopeRef, RunEventKey(runEvent.ScopeRef, runEvent.RunId, sequenced.Sequence), RunEventKind, new FlowId(runEvent.RunId), sequenced.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture), sequenced, runEvent.Timestamp));
        await SaveCreateAsync(context, cancellationToken);
        return sequenced;
    }

    private static string MetricKey(ResourceScopeRef scope, string runId, string ordinal) =>
        $"scope:{scope.Value}:metrics:{runId}:{ordinal}";

    private static FlowDocument MetricDocument(ResourceScopeRef scope, string runId, DateTimeOffset timestamp,
        ExecutionMetricRow row) => new()
        {
            WorkspaceId = scope.Kind == ResourceScopeKind.Workspace ? scope.TargetId!.Value : Guid.Empty,
            ScopeRef = scope.Value,
            FlowId = runId,
            Key = MetricKey(scope, runId, row.Key),
            Kind = ExecutionMetricCursor.Kind,
            Version = row.Key,
            Payload = row.Payload,
            ETag = NewETag(),
            UpdatedAt = timestamp
        };

    public async Task<ExecutionMetricProjection<FlowRunEvent>> ReadMetricsExactAsync(ResourceScopeRef scopeRef,
        string runId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = context.Documents.AsNoTracking().Where(value => value.ScopeRef == scopeRef.Value
            && value.Namespace == ResourceNamespace.DefaultValue && value.Kind == ExecutionMetricCursor.Kind && value.FlowId == runId)
            .OrderBy(value => value.Version).Select(value => new ExecutionMetricRow(value.Version!, value.Payload));
        return await ExecutionMetricCursor.ReadAsync<FlowRunEvent>(rows.AsAsyncEnumerable(),
            entry => entry.ScopeRef == scopeRef && entry.RunId == runId ? entry.Sequence : 0, cancellationToken);
    }

    public async Task<IReadOnlyList<FlowRunEvent>> ListRunEventsExactAsync(ResourceScopeRef executionScopeRef, string runId, long afterSequence, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await context.Documents.AsNoTracking().Where(value => value.ScopeRef == executionScopeRef.Value && value.Kind == RunEventKind && value.FlowId == runId).OrderBy(value => value.Key).ToArrayAsync(cancellationToken);
        return documents.Select(document => Deserialize<FlowRunEvent>(document)).Where(runEvent => runEvent.Sequence > afterSequence).ToArray();
    }

    public async Task<IReadOnlyList<FlowRunEvent>> ReadRunEventPageAsync(ResourceScopeRef executionScopeRef, string runId,
        long afterSequence, int take, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var limit = Math.Clamp(take, 1, 1000);
        // Event versions store the sequence, including rows with legacy key prefixes.
        var documents = await context.Documents.FromSql($"""
            SELECT * FROM flow."FlowResources"
            WHERE "ScopeRef" = {executionScopeRef.Value} AND "Kind" = {RunEventKind} AND "FlowId" = {runId}
                AND CASE WHEN "Kind" = {RunEventKind} THEN CAST("Version" AS bigint) END > {afterSequence}
            ORDER BY CAST("Version" AS bigint) LIMIT {limit}
            """).AsNoTracking().ToArrayAsync(cancellationToken);
        return documents.Select(Deserialize<FlowRunEvent>).ToArray();
    }

    public async Task<StoredInputRequest> CreateInputRequestAsync(InputRequest request, CancellationToken cancellationToken)
    {
        var owner = await GetRunExactAsync(request.ScopeRef, request.RunId, cancellationToken);
        request = request with { TransientPayloads = owner?.Value.TransientPayloads == true };
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var document = Document(request.ScopeRef, InputRequestKey(request.ScopeRef, request.RunId, request.Id), InputRequestKind, new FlowId(request.RunId), request.Id, request, now);
        context.Documents.Add(document);
        await SaveCreateAsync(context, cancellationToken);
        return new StoredInputRequest(request, document.ETag, now);
    }

    public async Task<StoredInputRequest?> GetInputRequestExactAsync(ResourceScopeRef executionScopeRef, string runId, string requestId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.AsNoTracking().SingleOrDefaultAsync(value => value.Key == InputRequestKey(executionScopeRef, runId, requestId), cancellationToken);
        return document is null ? null : ToInputRequest(document);
    }

    public async Task<IReadOnlyList<StoredInputRequest>> ListInputRequestsExactAsync(ResourceScopeRef executionScopeRef, string runId, InputRequestStatus? status, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await context.Documents.AsNoTracking()
            .Where(value => value.ScopeRef == executionScopeRef.Value && value.Kind == InputRequestKind && value.FlowId == runId)
            .OrderBy(value => value.UpdatedAt)
            .ToArrayAsync(cancellationToken);
        var requests = documents.Select(ToInputRequest);
        if (status is not null) requests = requests.Where(value => value.Value.Status == status);
        return requests.ToArray();
    }

    public async Task<StoredInputRequest> UpdateInputRequestAsync(InputRequest request, string expectedETag, CancellationToken cancellationToken)
    {
        var owner = await GetRunExactAsync(request.ScopeRef, request.RunId, cancellationToken);
        request = request with { TransientPayloads = owner?.Value.TransientPayloads == true };
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Documents.SingleOrDefaultAsync(value => value.Key == InputRequestKey(request.ScopeRef, request.RunId, request.Id), cancellationToken)
            ?? throw new FlowRunNotFoundException(request.RunId);
        if (!string.Equals(document.ETag, expectedETag, StringComparison.Ordinal))
            throw new FlowConcurrencyException("The Input Request was modified concurrently.");
        var now = timeProvider.GetUtcNow();
        document.Payload = Serialize(request);
        document.ETag = NewETag();
        document.UpdatedAt = now;
        await SaveUpdateAsync(context, cancellationToken);
        return new StoredInputRequest(request, document.ETag, now);
    }

    private FlowDocument Document<T>(ResourceScopeRef scopeRef, string key, string kind, FlowId id, string? version, T value, DateTimeOffset now) => new()
    {
        WorkspaceId = scopeRef.Kind == ResourceScopeKind.Workspace ? scopeRef.TargetId!.Value : Guid.Empty,
        ScopeRef = scopeRef.Value,
        Key = key,
        Kind = kind,
        FlowId = id.Value,
        Namespace = id.Namespace.Value,
        Version = version,
        Payload = Serialize(value),
        ETag = NewETag(),
        UpdatedAt = now
    };
    private FlowDocument Document<T>(WorkspaceId workspaceId, string key, string kind, FlowId id, string? version, T value, DateTimeOffset now) =>
        Document(ResourceScopeRef.Workspace(workspaceId.Value), key, kind, id, version, value, now);
    private StoredFlow ToFlow(FlowDocument document) => new(Deserialize<FlowResource>(document), document.ETag, document.UpdatedAt);
    private StoredFlowVersion ToVersion(FlowDocument document) => new(Deserialize<FlowVersion>(document), document.ETag, document.UpdatedAt);
    private StoredFlowRun ToRun(FlowDocument document) => new(Deserialize<FlowRun>(document), document.ETag, document.UpdatedAt);
    private StoredFlowDraft ToDraft(FlowDocument document) => new(Deserialize<FlowDraft>(document), document.ETag, document.UpdatedAt);
    private StoredInputRequest ToInputRequest(FlowDocument document) => new(Deserialize<InputRequest>(document), document.ETag, document.UpdatedAt);
    private string Serialize<T>(T value)
    {
        object? stored = value switch
        {
            FlowRun run => payloads?.Store(run) ?? (run.TransientPayloads ? throw new InvalidOperationException("Direct payload persistence is unavailable.") : run),
            FlowRunEvent valueEvent => payloads?.Store(valueEvent) ?? (valueEvent.TransientPayloads ? throw new InvalidOperationException("Direct payload persistence is unavailable.") : valueEvent),
            InputRequest input => payloads?.Store(input) ?? (input.TransientPayloads ? throw new InvalidOperationException("Direct payload persistence is unavailable.") : input),
            _ => value
        };
        return JsonSerializer.Serialize(stored, JsonOptions);
    }
    private T Deserialize<T>(FlowDocument document)
    {
        var value = JsonSerializer.Deserialize<T>(document.Payload, JsonOptions) ?? throw new InvalidOperationException($"Stored Flow resource '{document.Key}' is invalid.");
        return (T)(object)(value switch
        {
            FlowRun run => payloads?.Restore(run) ?? run,
            FlowRunEvent valueEvent => payloads?.Restore(valueEvent) ?? valueEvent,
            InputRequest input => payloads?.Restore(input) ?? input,
            _ => (object)value
        });
    }
    private static async Task MigrateLegacyDefinitionScopesAsync(FlowDbContext context, CancellationToken cancellationToken)
    {
        var legacy = await context.Documents.Where(value =>
                (value.Kind == DefinitionKind || value.Kind == VersionKind)
                && value.Key.StartsWith("workspace:"))
            .ToArrayAsync(cancellationToken);
        if (legacy.Length == 0) return;

        var replacements = legacy.Select(document =>
        {
            if (document.WorkspaceId == Guid.Empty)
                throw new InvalidOperationException($"Legacy Flow resource '{document.Key}' has no Workspace owner.");
            var workspaceId = new WorkspaceId(document.WorkspaceId);
            var oldPrefix = $"workspace:{workspaceId}:";
            if (!document.Key.StartsWith(oldPrefix, StringComparison.Ordinal))
                throw new InvalidOperationException($"Legacy Flow resource key '{document.Key}' does not match its Workspace owner.");
            var scopeRef = ResourceScopeRef.Workspace(document.WorkspaceId);
            return new FlowDocument
            {
                WorkspaceId = document.WorkspaceId,
                ScopeRef = scopeRef.Value,
                Key = $"scope:{scopeRef.Value}:{document.Key[oldPrefix.Length..]}",
                Kind = document.Kind,
                FlowId = document.FlowId,
                Namespace = document.Namespace,
                Version = document.Version,
                TenantId = document.TenantId,
                PrincipalId = document.PrincipalId,
                Status = document.Status,
                Payload = MigrateLegacyDefinitionPayload(document.Payload, scopeRef, document.Key),
                ETag = document.ETag,
                UpdatedAt = document.UpdatedAt
            };
        }).ToArray();
        var replacementKeys = replacements.Select(value => value.Key).ToArray();
        if (await context.Documents.AnyAsync(value => replacementKeys.Contains(value.Key), cancellationToken))
            throw new InvalidOperationException("A legacy Flow definition cannot be migrated because its scoped identity already exists.");

        context.Documents.RemoveRange(legacy);
        context.Documents.AddRange(replacements);
        await context.SaveChangesAsync(cancellationToken);
    }

    private static string MigrateLegacyDefinitionPayload(string payload, ResourceScopeRef scopeRef, string key)
    {
        var root = JsonNode.Parse(payload) as JsonObject
            ?? throw new InvalidOperationException($"Legacy Flow resource '{key}' has an invalid payload.");
        root.Remove("workspaceId");
        root["scopeRef"] = scopeRef.Value;
        return root.ToJsonString(JsonOptions);
    }
    private static string ScopePrefix(ResourceScopeRef scopeRef) => $"scope:{scopeRef.Value}:";
    private static string FlowPrefix(ResourceScopeRef scopeRef, FlowId id) => $"{ScopePrefix(scopeRef)}flow:{id.Namespace.Value}:{id.Value}";
    private static string DefinitionKey(ResourceScopeRef scopeRef, FlowId id) => FlowPrefix(scopeRef, id);
    private static string VersionKey(ResourceScopeRef scopeRef, FlowId id, string version) => $"{FlowPrefix(scopeRef, id)}:version:{version}";
    private static string RunKey(ResourceScopeRef scopeRef, string id) => $"scope:{scopeRef.Value}:run:{id}";
    private static string DraftKey(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef, FlowId id) =>
        $"workspace:{workspaceId}:owner:{ownerScopeRef.Value}:flow:{id.Namespace.Value}:{id.Value}:draft";
    private static ResourceScopeRef DraftOwnerScope(FlowDraft draft) => draft.ScopeRef ?? ResourceScopeRef.Workspace(draft.WorkspaceId.Value);
    private static string ToolResponseKey(ResourceScopeRef scopeRef, string runId, string captureId) =>
        $"scope:{scopeRef.Value}:run:{runId}:tool-response:{captureId}";
    private static string RunEventKey(ResourceScopeRef scopeRef, string runId, long sequence) => $"scope:{scopeRef.Value}:run:{runId}:event:{sequence:D12}";
    private static string InputRequestKey(ResourceScopeRef scopeRef, string runId, string requestId) => $"scope:{scopeRef.Value}:run:{runId}:input:{requestId}";
    private static string NewETag() => $"\"{Guid.NewGuid():N}\"";

    private static async Task SaveCreateAsync(FlowDbContext context, CancellationToken cancellationToken)
    {
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) { throw new FlowConcurrencyException(exception.InnerException?.Message ?? exception.Message); }
    }
    private static async Task SaveUpdateAsync(FlowDbContext context, CancellationToken cancellationToken)
    {
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException exception) { throw new FlowConcurrencyException(exception.Message); }
    }
}

public static class PostgreSqlFlowServiceCollectionExtensions
{
    public static IServiceCollection AddPostgreSqlFlowStorage(this IServiceCollection services, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddDbContextFactory<FlowDbContext>(options => options.UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", "flow").EnableRetryOnFailure()).AddInterceptors(new UtcDateTimeOffsetInterceptor()));
        services.AddSingleton<IFlowRepository, PostgreSqlFlowRepository>();
        return services;
    }
}
