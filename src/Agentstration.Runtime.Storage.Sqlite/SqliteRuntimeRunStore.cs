using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Runtime.Storage.Sqlite;

public sealed class RuntimeRunDbContext(DbContextOptions<RuntimeRunDbContext> options) : DbContext(options)
{
    internal DbSet<RuntimeRunDocument> Runs => Set<RuntimeRunDocument>();
    internal DbSet<RuntimeRunEventDocument> Events => Set<RuntimeRunEventDocument>();
    internal DbSet<RuntimeExecutionStateDocument> ExecutionStates => Set<RuntimeExecutionStateDocument>();
    internal DbSet<RuntimeWorkerAssignmentDocument> WorkerAssignments => Set<RuntimeWorkerAssignmentDocument>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var run = modelBuilder.Entity<RuntimeRunDocument>();
        run.ToTable("RuntimeRuns");
        run.HasKey(value => new { value.ScopeRef, value.RunId });
        run.Property(value => value.ScopeRef).HasMaxLength(64);
        run.Property(value => value.WorkspaceId);
        run.Property(value => value.RunId).HasMaxLength(64);
        run.Property(value => value.AgentResourceId).HasMaxLength(1024);
        run.Property(value => value.State).HasMaxLength(32);
        run.Property(value => value.ETag).HasMaxLength(64).IsConcurrencyToken();
        run.HasIndex(value => new { value.ScopeRef, value.AgentResourceId, value.CreatedAt });

        var runEvent = modelBuilder.Entity<RuntimeRunEventDocument>();
        runEvent.ToTable("RuntimeRunEvents");
        runEvent.HasKey(value => new { value.ScopeRef, value.RunId, value.Sequence });
        runEvent.Property(value => value.ScopeRef).HasMaxLength(64);
        runEvent.Property(value => value.WorkspaceId);
        runEvent.Property(value => value.RunId).HasMaxLength(64);
        runEvent.HasIndex(value => new { value.ScopeRef, value.RunId, value.Sequence });

        var executionState = modelBuilder.Entity<RuntimeExecutionStateDocument>();
        executionState.ToTable("RuntimeExecutionStates");
        executionState.HasKey(value => new { value.ScopeRef, value.RunId, value.RuntimeType, value.StateId });
        executionState.Property(value => value.ScopeRef).HasMaxLength(64);
        executionState.Property(value => value.WorkspaceId);
        executionState.Property(value => value.RunId).HasMaxLength(160);
        executionState.Property(value => value.RuntimeType).HasMaxLength(64);
        executionState.Property(value => value.StateId).HasMaxLength(256);
        executionState.Property(value => value.ParentStateId).HasMaxLength(256);
        executionState.HasIndex(value => new { value.ScopeRef, value.RunId, value.RuntimeType, value.CreatedAt });

        RuntimeWorkerAssignmentModel.Configure(modelBuilder);
    }
}

internal sealed class RuntimeExecutionStateDocument
{
    public required string ScopeRef { get; set; }
    public required Guid WorkspaceId { get; set; }
    public required string RunId { get; set; }
    public required string RuntimeType { get; set; }
    public required string StateId { get; set; }
    public string? ParentStateId { get; set; }
    public required string Payload { get; set; }
    public long CreatedAt { get; set; }
}

internal sealed class RuntimeRunDocument
{
    public required string ScopeRef { get; set; }
    public Guid WorkspaceId { get; set; }
    public required string RunId { get; set; }
    public required string AgentResourceId { get; set; }
    public required string State { get; set; }
    public required string Payload { get; set; }
    public required string ETag { get; set; }
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
}

internal sealed class RuntimeRunEventDocument
{
    public required string ScopeRef { get; set; }
    public Guid WorkspaceId { get; set; }
    public required string RunId { get; set; }
    public long Sequence { get; set; }
    public required string Payload { get; set; }
    public required DateTimeOffset Timestamp { get; set; }
}

public sealed class SqliteRuntimeRunStore(IDbContextFactory<RuntimeRunDbContext> contextFactory, TimeProvider timeProvider) : IRuntimeRunStore
{
    private static readonly JsonSerializerOptions JsonOptions = ExecutionOriginPersistence.Options();

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.Database.EnsureCreatedAsync(cancellationToken);
        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS RuntimeExecutionStates (
                ScopeRef TEXT NOT NULL,
                WorkspaceId TEXT NOT NULL,
                RunId TEXT NOT NULL,
                RuntimeType TEXT NOT NULL,
                StateId TEXT NOT NULL,
                ParentStateId TEXT NULL,
                Payload TEXT NOT NULL,
                CreatedAt INTEGER NOT NULL,
                CONSTRAINT PK_RuntimeExecutionStates PRIMARY KEY (ScopeRef, RunId, RuntimeType, StateId)
            );
            CREATE INDEX IF NOT EXISTS IX_RuntimeExecutionStates_ScopeRef_RunId_RuntimeType_CreatedAt
                ON RuntimeExecutionStates (ScopeRef, RunId, RuntimeType, CreatedAt);
            CREATE TABLE IF NOT EXISTS RuntimeWorkerAssignments (
                ScopeRef TEXT NOT NULL,
                WorkspaceId TEXT NOT NULL,
                AssignmentId TEXT NOT NULL,
                TargetKind TEXT NOT NULL,
                TargetRunId TEXT NOT NULL,
                RuntimeCapability TEXT NOT NULL,
                RuntimeCapabilityVersion TEXT NOT NULL,
                ExecutionMaterialVersion TEXT NOT NULL,
                State TEXT NOT NULL,
                FencingGeneration INTEGER NOT NULL,
                LeaseExpiresAt INTEGER NULL,
                OwnershipTokenDigest TEXT NULL,
                Payload TEXT NOT NULL,
                MetricsPayload TEXT NOT NULL,
                ETag TEXT NOT NULL,
                CreatedAt INTEGER NOT NULL,
                UpdatedAt INTEGER NOT NULL,
                CONSTRAINT PK_RuntimeWorkerAssignments PRIMARY KEY (ScopeRef, AssignmentId)
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_RuntimeWorkerAssignments_ScopeRef_TargetKind_TargetRunId
                ON RuntimeWorkerAssignments (ScopeRef, TargetKind, TargetRunId);
            CREATE INDEX IF NOT EXISTS IX_RuntimeWorkerAssignments_State_RuntimeCapability_CreatedAt
                ON RuntimeWorkerAssignments (State, RuntimeCapability, CreatedAt);
            CREATE INDEX IF NOT EXISTS IX_RuntimeWorkerAssignments_State_LeaseExpiresAt
                ON RuntimeWorkerAssignments (State, LeaseExpiresAt);
            """, cancellationToken);
    }

    public async Task<StoredRuntimeRun> CreateAsync(RuntimeRun run, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var etag = NewETag();
        var now = timeProvider.GetUtcNow();
        var versioned = run with { ETag = etag };
        context.Runs.Add(ToDocument(versioned, etag, now));
        context.ExecutionStates.Add(MetricDocument(run.ExecutionScopeRef, run.Id, now,
            new(ExecutionMetricCursor.Header, new ExecutionMetricCursor().Serialize())));
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) { throw new RuntimeRunConcurrencyException(exception.InnerException?.Message ?? exception.Message); }
        return new StoredRuntimeRun(versioned, etag, now);
    }

    public async Task<StoredRuntimeRun?> GetAsync(WorkspaceId workspaceId, string runId, CancellationToken cancellationToken)
        => await GetExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, cancellationToken);

    public async Task<StoredRuntimeRun?> GetExactAsync(ResourceScopeRef scopeRef, string runId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Runs.AsNoTracking().SingleOrDefaultAsync(value => value.ScopeRef == scopeRef.Value && value.RunId == runId, cancellationToken);
        return document is null ? null : Deserialize(document);
    }

    public async Task<IReadOnlyList<StoredRuntimeRun>> ListAsync(WorkspaceId workspaceId, string? agentResourceId, int skip, int take, CancellationToken cancellationToken)
        => await ListExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), agentResourceId, skip, take, cancellationToken);

    public async Task<IReadOnlyList<StoredRuntimeRun>> ListExactAsync(ResourceScopeRef scopeRef, string? agentResourceId, int skip, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Runs.AsNoTracking().Where(value => value.ScopeRef == scopeRef.Value);
        if (!string.IsNullOrWhiteSpace(agentResourceId)) query = query.Where(value => value.AgentResourceId == agentResourceId);
        var documents = await query.OrderByDescending(value => value.CreatedAt).Skip(skip).Take(Math.Min(take, 1000)).ToArrayAsync(cancellationToken);
        return documents.Select(Deserialize).ToArray();
    }

    public async Task<IReadOnlyList<StoredRuntimeRun>> ListByIdentityAsync(RuntimeRunIdentityQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.AgentUid is null && query.RevisionUid is null || query.Take is < 1 or > 201)
            throw new ArgumentException("A bounded exact Runtime identity is required.", nameof(query));
        var agent = query.AgentUid?.ToString("D") ?? "";
        var revision = query.RevisionUid?.ToString("D") ?? "";
        var generation = query.Generation ?? -1;
        var invocation = (query.InvocationScope ?? query.ExecutionScope).Value;
        var hash = query.DefinitionHash ?? "";
        var deployment = query.DeploymentUid?.ToString("D") ?? "";
        var configuration = query.DeploymentConfigurationId?.ToString("D") ?? "";
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await context.Runs.FromSqlInterpolated($"""
            SELECT * FROM "RuntimeRuns"
            WHERE "ScopeRef" = {query.ExecutionScope.Value}
              AND json_extract("Payload", '$.properties.agent.scopeRef') = {query.DefinitionOwner.Value}
              AND COALESCE(json_extract("Payload", '$.properties.agent.namespace'), 'default') = {query.Namespace.Value}
              AND ({agent} = '' OR json_extract("Payload", '$.properties.agent.resourceUid') = {agent})
              AND ({revision} = '' OR json_extract("Payload", '$.properties.agent.revisionUid') = {revision})
              AND ({generation} = -1 OR json_extract("Payload", '$.properties.agent.version') = {generation})
              AND COALESCE(json_extract("Payload", '$.scope.logicalScopeRef'), "ScopeRef") = {invocation}
              AND ({hash} = '' OR json_extract("Payload", '$.properties.agent.definitionHash') = {hash})
              AND ({deployment} = '' OR json_extract("Payload", '$.properties.agent.deployment.uid') = {deployment})
              AND ({configuration} = '' OR json_extract("Payload", '$.properties.agent.deployment.configurationId') = {configuration})
              AND ("UpdatedAt" >= {query.WindowStart.UtcTicks} OR "State" NOT IN ('Succeeded','Failed','Cancelled','TimedOut'))
            ORDER BY "CreatedAt" DESC, "RunId" DESC LIMIT {query.Take}
            """).AsNoTracking().ToArrayAsync(cancellationToken);
        return documents.Select(Deserialize).ToArray();
    }

    public async Task<IReadOnlyList<RuntimeRunKey>> ListRecoverableAsync(int skip, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var values = await context.Runs.AsNoTracking()
            .Where(value => value.State == nameof(RuntimeRunState.Pending) || value.State == nameof(RuntimeRunState.Running))
            .OrderBy(value => value.CreatedAt)
            .Skip(skip)
            .Take(Math.Min(take, 1000))
            .Select(value => new { value.ScopeRef, value.RunId })
            .ToArrayAsync(cancellationToken);
        return values.Select(value => new RuntimeRunKey(ResourceScopeRef.Parse(value.ScopeRef), value.RunId)).ToArray();
    }

    public Task<StoredRuntimeRun> UpdateAsync(RuntimeRun run, string expectedETag, CancellationToken cancellationToken) =>
        UpdateCoreAsync(run, expectedETag, null, cancellationToken);

    public Task UpdateWithEventAsync(RuntimeRun run, string expectedETag, RuntimeRunEvent runEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runEvent);
        if (runEvent.ScopeRef != run.ExecutionScopeRef || runEvent.RunId != run.Id)
            throw new ArgumentException("The event must belong to the updated Runtime Run.", nameof(runEvent));
        return UpdateCoreAsync(run, expectedETag, runEvent, cancellationToken);
    }

    private async Task<StoredRuntimeRun> UpdateCoreAsync(RuntimeRun run, string expectedETag, RuntimeRunEvent? runEvent,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.Runs.SingleOrDefaultAsync(value => value.ScopeRef == run.ExecutionScopeRef.Value && value.RunId == run.Id, cancellationToken);
        if (document is null)
        {
            if (await context.Runs.AnyAsync(value => value.RunId == run.Id && value.ETag == expectedETag, cancellationToken))
                throw new RuntimeRunConcurrencyException("The Runtime Run execution scope is immutable.");
            throw new RuntimeRunNotFoundException(run.Id);
        }
        if (!string.Equals(document.ETag, expectedETag, StringComparison.Ordinal))
            throw new RuntimeRunConcurrencyException("The supplied ETag does not match the current runtime run version.");
        var current = Deserialize(document).Value;
        if (current.Properties.Scope != run.Properties.Scope)
            throw new RuntimeRunConcurrencyException("The Runtime Run execution scope is immutable.");
        var etag = NewETag();
        var now = timeProvider.GetUtcNow();
        var versioned = run with { ETag = etag };
        document.State = versioned.Status.State.ToString();
        document.Payload = JsonSerializer.Serialize(versioned, JsonOptions);
        document.ETag = etag;
        document.UpdatedAt = now.UtcTicks;
        if (runEvent is not null) await StageEventAsync(context, runEvent, cancellationToken);
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException exception) { throw new RuntimeRunConcurrencyException(exception.Message); }
        catch (DbUpdateException exception) when (runEvent is not null && IsEventCollision(exception))
        { throw new RuntimeRunConcurrencyException(exception.Message); }
        return new StoredRuntimeRun(versioned, etag, now);
    }

    public async Task DeleteAsync(WorkspaceId workspaceId, string runId, string expectedETag, CancellationToken cancellationToken)
        => await DeleteExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, expectedETag, cancellationToken);

    public async Task DeleteExactAsync(ResourceScopeRef scopeRef, string runId, string expectedETag, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var run = await context.Runs.SingleOrDefaultAsync(value => value.ScopeRef == scopeRef.Value && value.RunId == runId, cancellationToken)
            ?? throw new RuntimeRunNotFoundException(runId);
        if (!string.Equals(run.ETag, expectedETag, StringComparison.Ordinal))
            throw new RuntimeRunConcurrencyException("The supplied ETag does not match the current Runtime Run version.");
        context.Events.RemoveRange(await context.Events.Where(value => value.ScopeRef == scopeRef.Value && value.RunId == runId).ToArrayAsync(cancellationToken));
        context.ExecutionStates.RemoveRange(await context.ExecutionStates.Where(value => value.ScopeRef == scopeRef.Value && value.RunId == runId).ToArrayAsync(cancellationToken));
        context.WorkerAssignments.RemoveRange(await context.WorkerAssignments.Where(value =>
            value.ScopeRef == scopeRef.Value && value.TargetKind == nameof(RuntimeAssignmentTargetKind.RuntimeRun)
            && value.TargetRunId == runId).ToArrayAsync(cancellationToken));
        context.Runs.Remove(run);
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException exception) { throw new RuntimeRunConcurrencyException(exception.Message); }
    }

    public async Task<RuntimeRunEvent> AppendEventAsync(RuntimeRunEvent runEvent, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (!await context.Runs.AnyAsync(value => value.ScopeRef == runEvent.ScopeRef.Value && value.RunId == runEvent.RunId, cancellationToken)) throw new RuntimeRunNotFoundException(runEvent.RunId);
        var sequenced = await StageEventAsync(context, runEvent, cancellationToken);
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) { throw new RuntimeRunConcurrencyException(exception.InnerException?.Message ?? exception.Message); }
        return sequenced;
    }

    internal static bool IsEventCollision(DbUpdateException exception) =>
        exception.InnerException is Microsoft.Data.Sqlite.SqliteException
        { SqliteExtendedErrorCode: 1555 or 2067 } && exception.Entries.Any(entry =>
            entry.Entity is RuntimeRunEventDocument or RuntimeExecutionStateDocument);

    // Both the public append path and worker state transitions commit the
    // cursor, metric observation and uniquely sequenced event in one SaveChanges.
    internal static async Task<RuntimeRunEvent> StageEventAsync(RuntimeRunDbContext context, RuntimeRunEvent entry,
        CancellationToken cancellationToken)
    {
        var header = await context.ExecutionStates.SingleAsync(state => state.ScopeRef == entry.ScopeRef.Value
            && state.RunId == entry.RunId && state.RuntimeType == ExecutionMetricCursor.Kind
            && state.StateId == ExecutionMetricCursor.Header, cancellationToken);
        var cursor = ExecutionMetricCursor.Parse(header.Payload);
        var sequenced = entry with { Sequence = checked(++cursor.Sequence) };
        if (RuntimeRunUsageMetrics.Record(cursor, sequenced) is { } row)
            context.ExecutionStates.Add(MetricDocument(entry.ScopeRef, entry.RunId, entry.Timestamp, row));
        header.Payload = cursor.Serialize();
        context.Events.Add(new RuntimeRunEventDocument
        {
            ScopeRef = entry.ScopeRef.Value,
            WorkspaceId = entry.WorkspaceId.Value,
            RunId = entry.RunId,
            Sequence = sequenced.Sequence,
            Payload = JsonSerializer.Serialize(sequenced, JsonOptions),
            Timestamp = entry.Timestamp
        });
        return sequenced;
    }

    private static RuntimeExecutionStateDocument MetricDocument(ResourceScopeRef scope, string runId,
        DateTimeOffset timestamp, ExecutionMetricRow row) => new()
        {
            ScopeRef = scope.Value,
            WorkspaceId = scope.Kind == ResourceScopeKind.Workspace ? scope.TargetId!.Value : Guid.Empty,
            RunId = runId,
            RuntimeType = ExecutionMetricCursor.Kind,
            StateId = row.Key,
            Payload = row.Payload,
            CreatedAt = timestamp.UtcTicks
        };

    public async Task<ExecutionMetricProjection<RuntimeRunEvent>> ReadMetricsExactAsync(ResourceScopeRef scopeRef,
        string runId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ReadMetricsAsync(context, scopeRef, runId, cancellationToken);
    }

    internal static Task<ExecutionMetricProjection<RuntimeRunEvent>> ReadMetricsAsync(RuntimeRunDbContext context,
        ResourceScopeRef scopeRef, string runId, CancellationToken cancellationToken) =>
        ExecutionMetricCursor.ReadAsync<RuntimeRunEvent>(context.ExecutionStates.AsNoTracking()
            .Where(state => state.ScopeRef == scopeRef.Value && state.RunId == runId && state.RuntimeType == ExecutionMetricCursor.Kind)
            .OrderBy(state => state.StateId).Select(state => new ExecutionMetricRow(state.StateId, state.Payload)).AsAsyncEnumerable(),
            entry => entry.ScopeRef == scopeRef && entry.RunId == runId ? entry.Sequence : 0, cancellationToken);

    public async Task<IReadOnlyList<RuntimeRunEvent>> ListEventsAsync(WorkspaceId workspaceId, string runId, long afterSequence, CancellationToken cancellationToken)
        => await ListEventsExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, afterSequence, cancellationToken);

    public async Task<IReadOnlyList<RuntimeRunEvent>> ListEventsExactAsync(ResourceScopeRef scopeRef, string runId, long afterSequence, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await context.Events.AsNoTracking()
            .Where(value => value.ScopeRef == scopeRef.Value && value.RunId == runId && value.Sequence > afterSequence)
            .OrderBy(value => value.Sequence)
            .Take(1000)
            .ToArrayAsync(cancellationToken);
        return documents.Select(value => JsonSerializer.Deserialize<RuntimeRunEvent>(value.Payload, JsonOptions)
            ?? throw new InvalidOperationException($"Stored runtime event '{value.RunId}/{value.Sequence}' is invalid.")).ToArray();
    }

    private static RuntimeRunDocument ToDocument(RuntimeRun run, string etag, DateTimeOffset now) => new()
    {
        ScopeRef = run.ExecutionScopeRef.Value,
        WorkspaceId = run.WorkspaceId.Value,
        RunId = run.Id,
        AgentResourceId = run.Properties.Agent.ResourceId,
        State = run.Status.State.ToString(),
        Payload = JsonSerializer.Serialize(run, JsonOptions),
        ETag = etag,
        CreatedAt = run.Status.CreatedAt.UtcTicks,
        UpdatedAt = now.UtcTicks
    };

    private static StoredRuntimeRun Deserialize(RuntimeRunDocument document)
    {
        var run = JsonSerializer.Deserialize<RuntimeRun>(document.Payload, JsonOptions)
            ?? throw new InvalidOperationException($"Stored runtime run '{document.RunId}' is invalid.");
        return new StoredRuntimeRun(run with { ETag = document.ETag }, document.ETag, new DateTimeOffset(document.UpdatedAt, TimeSpan.Zero));
    }

    private static string NewETag() => $"\"{Guid.NewGuid():N}\"";

}

public sealed class SqliteRuntimeExecutionStateStore(
    IDbContextFactory<RuntimeRunDbContext> contextFactory) : IRuntimeExecutionStateStore
{
    public async Task<bool> TryReplaceAsync(RuntimeExecutionState state, string expectedPayload, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var payload = state.Payload.GetRawText();
        return await context.ExecutionStates.Where(value => value.ScopeRef == state.ScopeRef.Value
            && value.RunId == state.RunId && value.RuntimeType == state.RuntimeType
            && value.StateId == state.StateId && value.Payload == expectedPayload)
            .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.Payload, payload), cancellationToken) == 1;
    }

    public async Task<int> DeleteOlderThanAsync(string runtimeType, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.ExecutionStates
            .Where(state => state.RuntimeType == runtimeType && state.CreatedAt <= cutoff.UtcTicks)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<bool> TryCreateAsync(RuntimeExecutionState state, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(state.RuntimeType, ExecutionMetricCursor.Kind);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        context.ExecutionStates.Add(ToDocument(state));
        try { await context.SaveChangesAsync(cancellationToken); return true; }
        catch (DbUpdateException exception) when (exception.InnerException is Microsoft.Data.Sqlite.SqliteException
        { SqliteExtendedErrorCode: 1555 or 2067 })
        { return false; }
    }

    public async Task StoreAsync(RuntimeExecutionState state, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(state.RuntimeType, ExecutionMetricCursor.Kind);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await context.ExecutionStates.SingleOrDefaultAsync(value =>
            value.ScopeRef == state.ScopeRef.Value && value.RunId == state.RunId && value.RuntimeType == state.RuntimeType && value.StateId == state.StateId,
            cancellationToken);
        if (existing is null)
        {
            context.ExecutionStates.Add(ToDocument(state));
        }
        else
        {
            existing.ParentStateId = state.ParentStateId;
            existing.Payload = state.Payload.GetRawText();
        }
        await context.SaveChangesAsync(cancellationToken);
    }

    private static RuntimeExecutionStateDocument ToDocument(RuntimeExecutionState state) => new()
    {
        ScopeRef = state.ScopeRef.Value,
        WorkspaceId = state.WorkspaceId.Value,
        RunId = state.RunId,
        RuntimeType = state.RuntimeType,
        StateId = state.StateId,
        ParentStateId = state.ParentStateId,
        Payload = state.Payload.GetRawText(),
        CreatedAt = state.CreatedAt.UtcTicks
    };

    public async Task<RuntimeExecutionState?> GetAsync(WorkspaceId workspaceId, string runId, string runtimeType, string stateId, CancellationToken cancellationToken)
        => await GetExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, runtimeType, stateId, cancellationToken);

    public async Task<RuntimeExecutionState?> GetExactAsync(ResourceScopeRef scopeRef, string runId, string runtimeType, string stateId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var value = await context.ExecutionStates.AsNoTracking().SingleOrDefaultAsync(state =>
            state.ScopeRef == scopeRef.Value && state.RunId == runId && state.RuntimeType != ExecutionMetricCursor.Kind && state.RuntimeType == runtimeType && state.StateId == stateId,
            cancellationToken);
        return value is null ? null : ToState(value);
    }

    public async Task<IReadOnlyList<RuntimeExecutionState>> ListAsync(WorkspaceId workspaceId, string runId, string runtimeType, string? parentStateId, CancellationToken cancellationToken)
        => await ListExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, runtimeType, parentStateId, cancellationToken);

    public async Task<IReadOnlyList<RuntimeExecutionState>> ListExactAsync(ResourceScopeRef scopeRef, string runId, string runtimeType, string? parentStateId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.ExecutionStates.AsNoTracking().Where(state => state.ScopeRef == scopeRef.Value && state.RunId == runId && state.RuntimeType != ExecutionMetricCursor.Kind && state.RuntimeType == runtimeType);
        if (parentStateId is not null) query = query.Where(state => state.ParentStateId == parentStateId);
        var values = await query.OrderBy(state => state.CreatedAt).ToArrayAsync(cancellationToken);
        return values.Select(ToState).ToArray();
    }

    public async Task DeleteAsync(WorkspaceId workspaceId, string runId, string? runtimeType, CancellationToken cancellationToken)
        => await DeleteExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, runtimeType, cancellationToken);

    public async Task DeleteExactAsync(ResourceScopeRef scopeRef, string runId, string? runtimeType, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.ExecutionStates.Where(state => state.ScopeRef == scopeRef.Value && state.RunId == runId
            && state.RuntimeType != ExecutionMetricCursor.Kind);
        if (runtimeType is not null) query = query.Where(state => state.RuntimeType == runtimeType);
        context.ExecutionStates.RemoveRange(await query.ToArrayAsync(cancellationToken));
        await context.SaveChangesAsync(cancellationToken);
    }

    private static RuntimeExecutionState ToState(RuntimeExecutionStateDocument value) => new(
        ResourceScopeRef.Parse(value.ScopeRef),
        value.RunId,
        value.RuntimeType,
        value.StateId,
        JsonSerializer.Deserialize<JsonElement>(value.Payload),
        new DateTimeOffset(value.CreatedAt, TimeSpan.Zero),
        value.ParentStateId);
}

public static class SqliteRuntimeRunServiceCollectionExtensions
{
    public static IServiceCollection AddSqliteRuntimeRuns(this IServiceCollection services, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddDbContextFactory<RuntimeRunDbContext>(options => options.UseSqlite(connectionString));
        services.AddSingleton<IRuntimeRunStore, SqliteRuntimeRunStore>();
        services.AddSingleton<IRuntimeExecutionStateStore, SqliteRuntimeExecutionStateStore>();
        services.AddSingleton<IRuntimeWorkerAssignmentStore, SqliteRuntimeWorkerAssignmentStore>();
        return services;
    }
}
