using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.Runtime.Storage.Sqlite;

internal sealed class RuntimeWorkerAssignmentDocument
{
    public required string ScopeRef { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid AssignmentId { get; set; }
    public required string TargetKind { get; set; }
    public required string TargetRunId { get; set; }
    public required string RuntimeCapability { get; set; }
    public required string RuntimeCapabilityVersion { get; set; }
    public required string ExecutionMaterialVersion { get; set; }
    public required string State { get; set; }
    public long FencingGeneration { get; set; }
    public long? LeaseExpiresAt { get; set; }
    public long? DeferredDispatchAt { get; set; }
    public long? RunDeadline { get; set; }
    public string? OwnerScopeRef { get; set; }
    public Guid? OwnerAssignmentId { get; set; }
    public Guid? ActiveWorkerId { get; set; }
    public Guid? ActiveWorkerSessionId { get; set; }
    public string? OwnershipTokenDigest { get; set; }
    public required string Payload { get; set; }
    public required string MetricsPayload { get; set; }
    public required string ETag { get; set; }
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
}

internal static class RuntimeWorkerAssignmentModel
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        var assignment = modelBuilder.Entity<RuntimeWorkerAssignmentDocument>();
        assignment.ToTable("RuntimeWorkerAssignments");
        assignment.HasKey(value => new { value.ScopeRef, value.AssignmentId });
        assignment.Property(value => value.ScopeRef).HasMaxLength(64);
        assignment.Property(value => value.TargetKind).HasMaxLength(32);
        assignment.Property(value => value.TargetRunId).HasMaxLength(64);
        assignment.Property(value => value.RuntimeCapability).HasMaxLength(128);
        assignment.Property(value => value.RuntimeCapabilityVersion).HasMaxLength(64);
        assignment.Property(value => value.ExecutionMaterialVersion).HasMaxLength(64);
        assignment.Property(value => value.State).HasMaxLength(32);
        assignment.Property(value => value.OwnershipTokenDigest).HasMaxLength(64);
        assignment.Property(value => value.ETag).HasMaxLength(64).IsConcurrencyToken();
        assignment.HasIndex(value => new { value.ScopeRef, value.TargetKind, value.TargetRunId }).IsUnique();
        assignment.HasIndex(value => new { value.State, value.RuntimeCapability, value.CreatedAt });
        assignment.HasIndex(value => new { value.State, value.LeaseExpiresAt });
        assignment.HasIndex(value => new { value.State, value.DeferredDispatchAt, value.CreatedAt, value.AssignmentId })
            .HasDatabaseName("IX_RuntimeWorkerAssignments_DeferredDispatch");
        assignment.HasIndex(value => new { value.State, value.RunDeadline });
        assignment.Property(value => value.OwnerScopeRef).HasMaxLength(64);
        assignment.HasIndex(value => new { value.OwnerScopeRef, value.OwnerAssignmentId, value.State })
            .HasDatabaseName("IX_RuntimeWorkerAssignments_Owner");
        assignment.HasIndex(value => new { value.State, value.ActiveWorkerId, value.ActiveWorkerSessionId });
    }
}

public sealed class SqliteRuntimeWorkerAssignmentStore(
    IDbContextFactory<RuntimeRunDbContext> contextFactory, IRuntimeAssignmentPayloadPersistence? payloads = null, TimeProvider? timeProvider = null) : IRuntimeWorkerAssignmentStore
{
    private static readonly JsonSerializerOptions JsonOptions = ExecutionOriginPersistence.Options();

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS RuntimeWorkerAssignments (
                ScopeRef TEXT NOT NULL, WorkspaceId TEXT NOT NULL, AssignmentId TEXT NOT NULL, TargetKind TEXT NOT NULL,
                TargetRunId TEXT NOT NULL, RuntimeCapability TEXT NOT NULL,
                RuntimeCapabilityVersion TEXT NOT NULL, ExecutionMaterialVersion TEXT NOT NULL,
                State TEXT NOT NULL, FencingGeneration INTEGER NOT NULL, LeaseExpiresAt INTEGER NULL,
                ActiveWorkerId TEXT NULL, ActiveWorkerSessionId TEXT NULL,
                OwnershipTokenDigest TEXT NULL, Payload TEXT NOT NULL, MetricsPayload TEXT NOT NULL, ETag TEXT NOT NULL,
                CreatedAt INTEGER NOT NULL, UpdatedAt INTEGER NOT NULL, DeferredDispatchAt INTEGER NULL, RunDeadline INTEGER NULL,
                OwnerScopeRef TEXT NULL, OwnerAssignmentId TEXT NULL,
                CONSTRAINT PK_RuntimeWorkerAssignments PRIMARY KEY (ScopeRef, AssignmentId));
            CREATE UNIQUE INDEX IF NOT EXISTS IX_RuntimeWorkerAssignments_ScopeRef_TargetKind_TargetRunId
                ON RuntimeWorkerAssignments (ScopeRef, TargetKind, TargetRunId);
            CREATE INDEX IF NOT EXISTS IX_RuntimeWorkerAssignments_State_RuntimeCapability_CreatedAt
                ON RuntimeWorkerAssignments (State, RuntimeCapability, CreatedAt);
            CREATE INDEX IF NOT EXISTS IX_RuntimeWorkerAssignments_State_LeaseExpiresAt
                ON RuntimeWorkerAssignments (State, LeaseExpiresAt);
            CREATE INDEX IF NOT EXISTS IX_RuntimeWorkerAssignments_State_ActiveWorkerId_ActiveWorkerSessionId
                ON RuntimeWorkerAssignments (State, ActiveWorkerId, ActiveWorkerSessionId);
            """, cancellationToken);
        await context.Database.OpenConnectionAsync(cancellationToken);
        await using var schema = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await EnsureDispatchColumnsAsync(context, cancellationToken);
        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE INDEX IF NOT EXISTS IX_RuntimeWorkerAssignments_DeferredDispatch
                ON RuntimeWorkerAssignments (State, DeferredDispatchAt, CreatedAt, AssignmentId);
            CREATE INDEX IF NOT EXISTS IX_RuntimeWorkerAssignments_State_RunDeadline
                ON RuntimeWorkerAssignments (State, RunDeadline);
            CREATE INDEX IF NOT EXISTS IX_RuntimeWorkerAssignments_Owner
                ON RuntimeWorkerAssignments (OwnerScopeRef, OwnerAssignmentId, State);
            """, cancellationToken);
        await BackfillDeferredDispatchAsync(context, cancellationToken);
        await schema.CommitAsync(cancellationToken);
    }

    private static async Task EnsureDispatchColumnsAsync(RuntimeRunDbContext context, CancellationToken cancellationToken)
    {
        const string missingDispatch = "SELECT COUNT(*) FROM pragma_table_info('RuntimeWorkerAssignments') WHERE name = 'DeferredDispatchAt'";
        const string missingDeadline = "SELECT COUNT(*) FROM pragma_table_info('RuntimeWorkerAssignments') WHERE name = 'RunDeadline'";
        if (!(await context.Database.SqlQueryRaw<long>(missingDispatch).ToListAsync(cancellationToken)).Any(count => count > 0))
            await context.Database.ExecuteSqlRawAsync("ALTER TABLE RuntimeWorkerAssignments ADD COLUMN DeferredDispatchAt INTEGER NULL;", cancellationToken);
        if (!(await context.Database.SqlQueryRaw<long>(missingDeadline).ToListAsync(cancellationToken)).Any(count => count > 0))
            await context.Database.ExecuteSqlRawAsync("ALTER TABLE RuntimeWorkerAssignments ADD COLUMN RunDeadline INTEGER NULL;", cancellationToken);
        const string missingOwner = "SELECT COUNT(*) FROM pragma_table_info('RuntimeWorkerAssignments') WHERE name = 'OwnerAssignmentId'";
        if (!(await context.Database.SqlQueryRaw<long>(missingOwner).ToListAsync(cancellationToken)).Any(count => count > 0))
            await context.Database.ExecuteSqlRawAsync(
                """
                ALTER TABLE RuntimeWorkerAssignments ADD COLUMN OwnerScopeRef TEXT NULL;
                ALTER TABLE RuntimeWorkerAssignments ADD COLUMN OwnerAssignmentId TEXT NULL;
                """, cancellationToken);
    }

    public async Task<StoredRuntimeWorkerAssignment> CreateAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            var runExists = await context.Runs.AnyAsync(value => value.ScopeRef == assignment.ExecutionScopeRef.Value
                && value.RunId == assignment.TargetRunId, cancellationToken);
            if (!runExists) throw new RuntimeRunNotFoundException(assignment.TargetRunId);
        }
        var etag = NewETag();
        context.WorkerAssignments.Add(ToDocument(assignment, etag, null));
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) when (exception.InnerException is Microsoft.Data.Sqlite.SqliteException
        { SqliteExtendedErrorCode: 2067 })
        {
            throw new RuntimeAssignmentTargetConflictException();
        }
        catch (DbUpdateException exception) { throw new RuntimeRunConcurrencyException(exception.InnerException?.Message ?? exception.Message); }
        return new StoredRuntimeWorkerAssignment(assignment, etag);
    }

    public async Task<StoredRuntimeWorkerAssignment?> GetAsync(WorkspaceId workspaceId, RuntimeAssignmentId assignmentId, CancellationToken cancellationToken)
        => await GetExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), assignmentId, cancellationToken);

    public async Task<StoredRuntimeWorkerAssignment?> GetExactAsync(ResourceScopeRef scopeRef, RuntimeAssignmentId assignmentId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await context.WorkerAssignments.AsNoTracking().SingleOrDefaultAsync(value =>
            value.ScopeRef == scopeRef.Value && value.AssignmentId == assignmentId.Value, cancellationToken);
        return document is null ? null : Deserialize(document);
    }

    public async Task<StoredRuntimeWorkerAssignment?> GetByTargetAsync(
        WorkspaceId workspaceId, RuntimeAssignmentTargetKind targetKind, string targetRunId,
        CancellationToken cancellationToken) =>
        await GetByTargetExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), targetKind, targetRunId, cancellationToken);

    public async Task<RuntimeAssignmentMetrics?> ReadAssignmentMetricsExactAsync(ResourceScopeRef scopeRef,
        RuntimeAssignmentTargetKind targetKind, string targetRunId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var kind = targetKind.ToString();
        var payload = await context.WorkerAssignments.AsNoTracking().Where(value =>
            value.ScopeRef == scopeRef.Value && value.TargetKind == kind && value.TargetRunId == targetRunId)
            .Select(value => value.MetricsPayload).SingleOrDefaultAsync(cancellationToken);
        return payload is null ? null : JsonSerializer.Deserialize<RuntimeAssignmentMetrics>(payload, JsonOptions)
            ?? throw new InvalidOperationException("Missing assignment metrics.");
    }

    public async Task<StoredRuntimeWorkerAssignment?> GetByTargetExactAsync(
        ResourceScopeRef scopeRef, RuntimeAssignmentTargetKind targetKind, string targetRunId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var kind = targetKind.ToString();
        var document = await context.WorkerAssignments.AsNoTracking().SingleOrDefaultAsync(value =>
            value.ScopeRef == scopeRef.Value && value.TargetKind == kind
            && value.TargetRunId == targetRunId, cancellationToken);
        return document is null ? null : Deserialize(document);
    }

    public async Task<IReadOnlyList<StoredRuntimeWorkerAssignment>> ListAsync(
        RuntimeWorkerAssignmentQuery query,
        CancellationToken cancellationToken)
    {
        if (query.Skip < 0 || query.Take is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(query), "Assignment query paging is invalid.");
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = context.WorkerAssignments.AsNoTracking().AsQueryable();
        if (query.ScopeRef is { } scopeRef)
            documents = documents.Where(value => value.ScopeRef == scopeRef.Value);
        else if (query.WorkspaceId is { } workspaceId)
            documents = documents.Where(value => value.WorkspaceId == workspaceId.Value);
        if (query.WorkerId is { } workerId)
        {
            var workerReference = $"\"workerId\":{{\"value\":\"{workerId.Value:D}\"}}";
            documents = documents.Where(value => value.Payload.Contains(workerReference));
        }
        if (query.States is { Count: > 0 })
        {
            var states = query.States.Select(value => value.ToString()).ToArray();
            documents = documents.Where(value => states.Contains(value.State));
        }
        return (await documents.OrderByDescending(value => value.UpdatedAt)
            .Skip(query.Skip).Take(query.Take).ToArrayAsync(cancellationToken))
            .Select(Deserialize).ToArray();
    }

    public async Task<IReadOnlyList<StoredRuntimeWorkerAssignment>> ListDueDeferredToolsAsync(
        DateTimeOffset now, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var documents = await context.WorkerAssignments.AsNoTracking()
            .Where(value => value.State == nameof(RuntimeAssignmentState.WaitingForTool) && value.DeferredDispatchAt <= now.UtcTicks
                && (value.RunDeadline == null || value.RunDeadline > now.UtcTicks))
            .OrderBy(value => value.DeferredDispatchAt).ThenBy(value => value.CreatedAt).ThenBy(value => value.AssignmentId)
            .Take(take).ToArrayAsync(cancellationToken);
        return documents.Select(Deserialize).ToArray();
    }

    public async Task<StoredRuntimeWorkerAssignment?> ClaimNextAsync(
        RuntimeWorkerClaimRequest request,
        byte[] ownershipTokenDigest,
        DateTimeOffset acquiredAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var activeCount = await context.WorkerAssignments.AsNoTracking()
            .Where(value => value.State == nameof(RuntimeAssignmentState.Assigned)
                && value.LeaseExpiresAt != null && value.LeaseExpiresAt > acquiredAt.UtcTicks
                && value.ActiveWorkerId == request.WorkerId.Value
                && value.ActiveWorkerSessionId == request.WorkerSessionId.Value)
            .CountAsync(cancellationToken);
        if (activeCount >= request.MaximumConcurrentAssignments) return null;
        var versions = request.RuntimeCapabilityVersions.ToArray();
        var materials = request.ExecutionMaterialVersions.ToArray();
        var admitted = request.AllowedAssignmentIds?.Select(value => value.Value).ToArray();
        var candidates = context.WorkerAssignments
            .Where(value => value.State == nameof(RuntimeAssignmentState.Pending)
                && (value.RunDeadline == null || value.RunDeadline > acquiredAt.UtcTicks)
                && value.RuntimeCapability == request.RuntimeCapability
                && versions.Contains(value.RuntimeCapabilityVersion)
                && materials.Contains(value.ExecutionMaterialVersion));
        candidates = candidates.Where(value => value.OwnerAssignmentId == null || context.WorkerAssignments.Any(parent =>
            parent.ScopeRef == value.OwnerScopeRef && parent.AssignmentId == value.OwnerAssignmentId
            && parent.State == nameof(RuntimeAssignmentState.WaitingForTool)
            && (parent.RunDeadline == null || parent.RunDeadline > acquiredAt.UtcTicks)));
        if (admitted is not null) candidates = candidates.Where(value => admitted.Contains(value.AssignmentId));
        var document = await candidates
            .OrderBy(value => value.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (document is null) return null;

        var assignment = Deserialize(document).Value;
        var generation = checked(assignment.FencingGeneration + 1);
        var attempt = new RuntimeAssignmentAttempt
        {
            Id = request.AttemptId,
            WorkerId = request.WorkerId,
            WorkerSessionId = request.WorkerSessionId,
            FencingGeneration = generation,
            AcquiredAt = acquiredAt,
            LastHeartbeatAt = acquiredAt,
            LeaseExpiresAt = leaseExpiresAt,
            State = RuntimeAssignmentAttemptState.Active
        };
        assignment = assignment with
        {
            State = RuntimeAssignmentState.Assigned,
            FencingGeneration = generation,
            UpdatedAt = acquiredAt,
            Attempts = assignment.Attempts.Append(attempt).ToArray()
        };
        Apply(document, assignment, Convert.ToHexString(ownershipTokenDigest), leaseExpiresAt);
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            await SetRunStateAsync(context, assignment, RuntimeRunState.Running, acquiredAt, null, null, cancellationToken);
            if (assignment.DeferredBatch is { Next: null } resumed)
                await AppendRunStateEventAsync(context, assignment, attempt.Id.Value, RuntimeRunState.Running, acquiredAt,
                    "Resumed after a deferred Tool batch.", cancellationToken, new(resumed.Id, assignment.Attempts.Count, resumed.Calls.Count));
        }
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException) { return null; }
        return Deserialize(document);
    }

    public async Task<StoredRuntimeWorkerAssignment> RenewAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        DateTimeOffset renewedAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        var assignment = ValidateOwnership(document, proof, ownershipTokenDigest, renewedAt);
        var current = assignment.CurrentAttempt! with { LastHeartbeatAt = renewedAt, LeaseExpiresAt = leaseExpiresAt };
        assignment = assignment with
        {
            UpdatedAt = renewedAt,
            Attempts = assignment.Attempts.Take(assignment.Attempts.Count - 1).Append(current).ToArray()
        };
        Apply(document, assignment, document.OwnershipTokenDigest, leaseExpiresAt);
        await SaveAsync(context, cancellationToken);
        return Deserialize(document);
    }

    public async Task<RuntimeAssignmentAuthorization> ValidateOwnershipAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        var assignment = ValidateOwnership(document, proof, ownershipTokenDigest, observedAt);
        return new RuntimeAssignmentAuthorization(
            assignment,
            assignment.CancellationRequestedAt is not null,
            assignment.CurrentAttempt!.LeaseExpiresAt - observedAt);
    }

    public async Task<RuntimeAssignmentStepExecution> OpenStepExecutionAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        RuntimeAssignmentStepExecution step,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        var assignment = ValidateOwnership(document, proof, ownershipTokenDigest, observedAt);
        var replay = assignment.StepExecutions.SingleOrDefault(value => value.CommandId == step.CommandId);
        if (replay is not null)
        {
            if (replay.FlowRunId != step.FlowRunId || replay.FlowVersion != step.FlowVersion
                || replay.FlowDefinitionHash != step.FlowDefinitionHash || replay.StepDefinitionId != step.StepDefinitionId)
                throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.ReplayConflict, "A replayed StepExecution command has different content.");
            return replay;
        }
        if (assignment.StepExecutions.Count >= 10_000)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LimitExceeded, "The assignment StepExecution limit was reached.");
        assignment = assignment with
        {
            UpdatedAt = observedAt,
            StepExecutions = assignment.StepExecutions.Append(step).ToArray(),
            Checkpoints = assignment.Checkpoints.Where(value =>
                value.SchemaVersion != RuntimeDeferredToolProtocol.GraphCorrectionCheckpointSchema).ToArray()
        };
        Apply(document, assignment, document.OwnershipTokenDigest, assignment.CurrentAttempt!.LeaseExpiresAt);
        await SaveAsync(context, cancellationToken);
        return step;
    }

    public async Task<RuntimeAssignmentTurn> OpenTurnAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        RuntimeAssignmentTurn turn,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        var assignment = ValidateOwnership(document, proof, ownershipTokenDigest, observedAt);
        var replay = assignment.Turns.SingleOrDefault(value => value.CommandId == turn.CommandId);
        if (replay is not null)
        {
            if (replay.RunId != turn.RunId || replay.StepExecutionId != turn.StepExecutionId
                || replay.ParticipantId != turn.ParticipantId)
                throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.ReplayConflict, "A replayed Turn command has different content.");
            return replay;
        }
        ValidateTurn(assignment, turn);
        if (assignment.Turns.Count >= 10_000)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LimitExceeded, "The assignment Turn limit was reached.");
        assignment = assignment with { UpdatedAt = observedAt, Turns = assignment.Turns.Append(turn).ToArray() };
        Apply(document, assignment, document.OwnershipTokenDigest, assignment.CurrentAttempt!.LeaseExpiresAt);
        await SaveAsync(context, cancellationToken);
        return turn;
    }

    public async Task RegisterChildFlowAsync(RuntimeAssignmentOwnershipProof proof, byte[] ownershipTokenDigest,
        string childFlowRunId, DateTimeOffset observedAt, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        var assignment = ValidateOwnership(document, proof, ownershipTokenDigest, observedAt);
        if (assignment.ChildFlowRunIds.Contains(childFlowRunId, StringComparer.Ordinal)) return;
        assignment = assignment with
        {
            UpdatedAt = observedAt,
            ChildFlowRunIds = assignment.ChildFlowRunIds.Append(childFlowRunId).ToArray()
        };
        Apply(document, assignment, document.OwnershipTokenDigest, assignment.CurrentAttempt!.LeaseExpiresAt);
        await SaveAsync(context, cancellationToken);
    }

    public async Task<RuntimeAssignmentEventAppendResult> AppendEventsAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        IReadOnlyList<RuntimeAssignmentExecutionEvent> events,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        if (events.Count is < 1 or > 256)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LimitExceeded, "An event batch must contain between 1 and 256 events.");
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        var assignment = ValidateOwnership(document, proof, ownershipTokenDigest, observedAt);
        if (assignment.GraphAdmission is not null && assignment.CancellationRequestedAt is not null)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.CancellationRequested, "Graph cancellation was requested.");
        var accepted = assignment.ExecutionEvents.ToList();
        var duplicates = new List<Guid>();
        var nextSequence = accepted.Count == 0 ? 1 : checked(accepted[^1].AttemptEventSequence + 1);
        foreach (var executionEvent in events)
        {
            var existing = accepted.FirstOrDefault(value => value.EventId == executionEvent.EventId);
            if (existing is not null)
            {
                if (!Equivalent(existing, executionEvent))
                    throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.ReplayConflict, "A replayed EventId has different content.");
                duplicates.Add(executionEvent.EventId);
                continue;
            }
            if (executionEvent.AttemptEventSequence != nextSequence)
                throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.InvalidEventSequence, $"Expected attempt event sequence {nextSequence}.");
            ValidateEventCoordinates(assignment, executionEvent);
            accepted.Add(executionEvent);
            nextSequence++;
        }
        if (accepted.Count > 10_000)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LimitExceeded, "The assignment event limit was reached.");
        assignment = assignment with { UpdatedAt = observedAt, ExecutionEvents = accepted };
        Apply(document, assignment, document.OwnershipTokenDigest, assignment.CurrentAttempt!.LeaseExpiresAt);
        await SaveAsync(context, cancellationToken);
        return new RuntimeAssignmentEventAppendResult(nextSequence - 1, duplicates);
    }

    public async Task StoreCheckpointAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        RuntimeAssignmentCheckpoint checkpoint,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        var assignment = ValidateOwnership(document, proof, ownershipTokenDigest, observedAt);
        var existing = assignment.Checkpoints.SingleOrDefault(value => value.CheckpointId == checkpoint.CheckpointId);
        if (existing is not null && (!string.Equals(existing.SchemaVersion, checkpoint.SchemaVersion, StringComparison.Ordinal)
            || !string.Equals(existing.CompatibilityKey, checkpoint.CompatibilityKey, StringComparison.Ordinal)))
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.ReplayConflict, "A checkpoint cannot be replaced with a different schema or compatibility key.");
        if (checkpoint.SchemaVersion == RuntimeDeferredToolProtocol.GraphCorrectionCheckpointSchema)
        {
            assignment.ValidateGraphCorrectionCheckpoint(checkpoint);
            if (existing is not null) return;
        }
        var checkpoints = assignment.Checkpoints.Where(value => value.CheckpointId != checkpoint.CheckpointId).Append(checkpoint).ToArray();
        if (checkpoints.Length > 100)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LimitExceeded, "The assignment checkpoint limit was reached.");
        assignment = assignment with { UpdatedAt = observedAt, Checkpoints = checkpoints };
        Apply(document, assignment, document.OwnershipTokenDigest, assignment.CurrentAttempt!.LeaseExpiresAt);
        await SaveAsync(context, cancellationToken);
    }

    public async Task<RuntimeAssignmentCheckpoint?> GetCheckpointAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        string checkpointId,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        var assignment = ValidateOwnership(document, proof, ownershipTokenDigest, observedAt);
        return assignment.Checkpoints.SingleOrDefault(value => value.CheckpointId == checkpointId);
    }

    public async Task SuspendForToolAsync(RuntimeAssignmentOwnershipProof proof, byte[] ownershipTokenDigest,
        RuntimeAssignmentCheckpoint checkpoint, RuntimeDeferredToolBatch batch, DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        var assignment = ValidateOwnership(document, proof, ownershipTokenDigest, observedAt);
        if (assignment.CancellationRequestedAt is not null || assignment.TransientPayloads || assignment.DeferredBatch?.Next is not null
            || assignment.HasGraphCorrectionCheckpoint(batch.Calls.FirstOrDefault()?.StepExecutionId)
            || assignment.Checkpoints.Count >= 100 || assignment.Checkpoints.Any(item => item.CheckpointId == checkpoint.CheckpointId))
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.TerminalConflict, "The assignment cannot suspend for this Tool.");
        var attempt = assignment.CurrentAttempt! with { State = RuntimeAssignmentAttemptState.Suspended, CompletedAt = observedAt };
        Apply(document, assignment.WithDeferredToolBatch(batch, observedAt) with
        {
            State = RuntimeAssignmentState.WaitingForTool,
            UpdatedAt = observedAt,
            Attempts = assignment.Attempts.Take(assignment.Attempts.Count - 1).Append(attempt).ToArray(),
            Checkpoints = assignment.Checkpoints
                .Where(item => item.CheckpointId != assignment.DeferredBatch?.CheckpointId).Append(checkpoint).ToArray()
        }, null, null);
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            await SetRunStateAsync(context, assignment, RuntimeRunState.WaitingForTool, observedAt, null, null, cancellationToken);
            await AppendRunStateEventAsync(context, assignment, batch.Id, RuntimeRunState.WaitingForTool, observedAt,
                "Waiting for a deferred Tool result.", cancellationToken, new(batch.Id, assignment.Attempts.Count, batch.Calls.Count));
        }
        await SaveAsync(context, cancellationToken);
    }

    public async Task<bool> TryUpdateDeferredToolAsync(StoredRuntimeWorkerAssignment expected, RuntimeDeferredToolWork work,
        RuntimeAssignmentState nextState, DateTimeOffset observedAt, CancellationToken cancellationToken)
    {
        var publishingResult = nextState == RuntimeAssignmentState.Pending;
        var rescheduling = nextState == RuntimeAssignmentState.WaitingForTool && work.ExecutionId is null;
        var expectedExecution = expected.Value.DeferredBatch?.Next?.ExecutionId;
        var batchId = expected.Value.DeferredBatch?.Id;
        // A sibling decision can update the document while this attempt is executing.
        // On publication the batch and the current call fence the saved result.
        for (var retry = 0; retry <= RuntimeDeferredToolProtocol.MaximumCalls; retry++)
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            var document = await RequiredAsync(context, expected.Value.ExecutionScopeRef, expected.Value.Id, cancellationToken);
            var assignment = Deserialize(document).Value;
            var now = timeProvider?.GetUtcNow() is { } currentTime && currentTime > observedAt ? currentTime : observedAt;
            if ((!publishingResult && !rescheduling && document.ETag != expected.ETag) || assignment.State != RuntimeAssignmentState.WaitingForTool
                || assignment.DeferredBatch is not { Next: { } current } batch || batch.Id != batchId || current.Id != work.Id
                || !current.CanUpdate(work, nextState, publishingResult ? now : observedAt)
                || (rescheduling && (expectedExecution is null || current.ExecutionId != expectedExecution
                    || current.LeaseExpiresAt <= now || assignment.GetRunDeadline(now) <= work.AvailableAt))
                || (!publishingResult && !rescheduling && !current.IsEligibleForAttempt(now))
                || assignment.CancellationRequestedAt is not null || assignment.GetRunDeadline(now) <= now)
                return false;
            Apply(document, assignment.WithDeferredToolProgress(batch.Replace(work), now), null, null);
            if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun && nextState == RuntimeAssignmentState.Pending)
            {
                var position = batch.Calls.Count(call => call.ProtectedResult is not null) + 1;
                await AppendRunStateEventAsync(context, assignment, work.Id, null, now, null, cancellationToken,
                    new(batch.Id, assignment.Attempts.Count, batch.Calls.Count, position, work.ToolId, work.OutcomeCode)
                    {
                        ExecutionId = work.ExecutionId,
                        ModelToolCallId = RuntimeToolCallIdentity.FromModelCallId(work.CallId)
                    });
            }
            try { await SaveAsync(context, cancellationToken); }
            // The public event writer can win the journal sequence between staging and
            // SaveChanges. The transaction rolled back, so retry publication with a fresh cursor.
            catch (DbUpdateException exception) when (publishingResult && SqliteRuntimeRunStore.IsEventCollision(exception))
            { continue; }
            catch (RuntimeRunConcurrencyException) when (publishingResult || rescheduling) { continue; }
            catch (RuntimeRunConcurrencyException) { return false; }
            return true;
        }
        return false;
    }

    public async Task<bool> TryResolveDeferredApprovalAsync(StoredRuntimeWorkerAssignment expected, Guid workId,
        RuntimeDeferredToolDecision decision, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, expected.Value.ExecutionScopeRef, expected.Value.Id, cancellationToken);
        var assignment = Deserialize(document).Value;
        if (document.ETag != expected.ETag || assignment.State != RuntimeAssignmentState.WaitingForTool
            || assignment.CancellationRequestedAt is not null || assignment.GetRunDeadline(decision.DecidedAt) <= decision.DecidedAt
            || assignment.DeferredBatch is not { } batch
            || batch.Calls.SingleOrDefault(value => value.Id == workId) is not { ProtectedResult: null, Approval: { } approval } work
            || !approval.CanAnswer(decision.DecidedAt))
            return false;

        Apply(document, assignment.WithDeferredToolBatch(batch.Replace(work.ResolveApproval(decision)), decision.DecidedAt) with
        {
            UpdatedAt = decision.DecidedAt
        }, null, null);
        try { await SaveAsync(context, cancellationToken); }
        catch (RuntimeRunConcurrencyException) { return false; }
        return true;
    }

    public async Task<StoredRuntimeWorkerAssignment> RequestCancellationAsync(
        WorkspaceId workspaceId,
        RuntimeAssignmentId assignmentId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken) =>
        await RequestCancellationExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), assignmentId, requestedAt, cancellationToken);

    public async Task<StoredRuntimeWorkerAssignment> RequestCancellationExactAsync(
        ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var document = await RequiredAsync(context, scopeRef, assignmentId, cancellationToken);
        var assignment = Deserialize(document).Value;
        if (assignment.State is RuntimeAssignmentState.Succeeded or RuntimeAssignmentState.Failed or RuntimeAssignmentState.Cancelled)
            return Deserialize(document);
        assignment = assignment with { CancellationRequestedAt = assignment.CancellationRequestedAt ?? requestedAt, UpdatedAt = requestedAt };
        if (assignment.State is RuntimeAssignmentState.Pending or RuntimeAssignmentState.WaitingForTool)
            assignment = assignment with { State = RuntimeAssignmentState.Cancelled };
        Apply(document, assignment, document.OwnershipTokenDigest, assignment.CurrentAttempt?.LeaseExpiresAt);
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            await SetRunStateAsync(context, assignment, RuntimeRunState.Cancelled, requestedAt, null, "Cancelled by the caller.", cancellationToken);
            if (assignment.State == RuntimeAssignmentState.Cancelled)
                await AppendRunStateEventAsync(context, assignment, Guid.NewGuid(), RuntimeRunState.Cancelled, requestedAt, "Run cancelled", cancellationToken);
        }
        await SaveAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Deserialize(document);
    }

    public async Task<StoredRuntimeWorkerAssignment> RequeueAsync(
        WorkspaceId workspaceId,
        RuntimeAssignmentId assignmentId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken) =>
        await RequeueExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), assignmentId, requestedAt, cancellationToken);

    public Task<StoredRuntimeWorkerAssignment> RequeueExactAsync(ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId, DateTimeOffset requestedAt, CancellationToken cancellationToken) =>
        RequeueCoreAsync(scopeRef, assignmentId, requestedAt, false, cancellationToken);

    public Task<StoredRuntimeWorkerAssignment> RequeueInterruptedFlowExactAsync(ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId, DateTimeOffset requestedAt, CancellationToken cancellationToken) =>
        RequeueCoreAsync(scopeRef, assignmentId, requestedAt, true, cancellationToken);

    private async Task<StoredRuntimeWorkerAssignment> RequeueCoreAsync(
        ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId,
        DateTimeOffset requestedAt,
        bool interruptedFlow,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var document = await RequiredAsync(context, scopeRef, assignmentId, cancellationToken);
        var assignment = Deserialize(document).Value;
        var eligible = interruptedFlow
            ? assignment.TargetKind == RuntimeAssignmentTargetKind.FlowRun
                && RuntimeExecutionMaterialVersions.SupportsGraphRecovery(assignment.ExecutionMaterialVersion)
                && assignment.State == RuntimeAssignmentState.Failed
                && assignment.CurrentAttempt?.State is RuntimeAssignmentAttemptState.Interrupted or RuntimeAssignmentAttemptState.Failed
            : assignment.State == RuntimeAssignmentState.Succeeded
                && assignment.CurrentAttempt?.State == RuntimeAssignmentAttemptState.Succeeded;
        if (!eligible)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.TerminalConflict,
                interruptedFlow ? "Only a failed durable Flow assignment can be resumed." : "Only a successfully suspended assignment can be requeued.");
        assignment = assignment with
        {
            State = RuntimeAssignmentState.Pending,
            UpdatedAt = requestedAt,
            CancellationRequestedAt = null
        };
        Apply(document, assignment, null, null);
        await SaveAsync(context, cancellationToken);
        return Deserialize(document);
    }

    public async Task<RuntimeAssignmentTerminalResult> CompleteAsync(
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        RuntimeAssignmentTerminalCommand command,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var document = await RequiredAsync(context, proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        var existing = Deserialize(document).Value;
        if (existing.CurrentAttempt?.TerminalEventId == command.EventId)
        {
            ValidateTerminalReplay(document, proof, ownershipTokenDigest);
            return new RuntimeAssignmentTerminalResult(existing, ToRunState(existing.State, existing.CurrentAttempt.ErrorCode), true,
                existing.CurrentAttempt.ErrorMessage);
        }
        if (existing.State is RuntimeAssignmentState.Succeeded or RuntimeAssignmentState.Failed or RuntimeAssignmentState.Cancelled)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.TerminalConflict, "The assignment already has a different terminal outcome.");
        var assignment = ValidateOwnership(document, proof, ownershipTokenDigest, completedAt);
        if (command.ValidatedExecution is { } fence && fence != RuntimeAssignmentExecutionFence.From(assignment))
            throw new RuntimeRunConcurrencyException("Assignment execution changed during completion validation.");
        var run = assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun
            ? await RequiredRunAsync(context, assignment, cancellationToken)
            : null;
        if (run is not null) command = command.SanitizeRunContractFailure(assignment.TargetRunId, JsonOptions);
        var cancelled = assignment.CancellationRequestedAt is not null || run?.State == nameof(RuntimeRunState.Cancelled)
            || await OwnerCancelledAsync(context, assignment, completedAt, cancellationToken);
        var assignmentState = cancelled ? RuntimeAssignmentState.Cancelled : command.Outcome == RuntimeAssignmentTerminalOutcome.Succeeded
            ? RuntimeAssignmentState.Succeeded : RuntimeAssignmentState.Failed;
        var attemptState = cancelled ? RuntimeAssignmentAttemptState.Interrupted : command.Outcome == RuntimeAssignmentTerminalOutcome.Succeeded
            ? RuntimeAssignmentAttemptState.Succeeded : RuntimeAssignmentAttemptState.Failed;
        var current = assignment.CurrentAttempt! with
        {
            State = attemptState,
            CompletedAt = completedAt,
            TerminalEventId = command.EventId,
            ErrorCode = cancelled ? null : command.ErrorCode,
            ErrorDetails = cancelled ? null : command.ErrorDetails,
            ErrorMessage = cancelled ? null : command.Error
        };
        assignment = assignment with
        {
            State = assignmentState,
            UpdatedAt = completedAt,
            Attempts = assignment.Attempts.Take(assignment.Attempts.Count - 1).Append(current).ToArray()
        };
        assignment = Apply(document, assignment, document.OwnershipTokenDigest, null);
        var runState = ToRunState(assignmentState, current.ErrorCode);
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
        {
            await SetRunStateAsync(context, assignment, runState, completedAt,
                cancelled ? null : command.Response,
                cancelled ? "Cancelled by the caller." : command.Error,
                cancellationToken,
                cancelled ? null : command.ErrorCode,
                cancelled || assignment.TransientPayloads ? null
                    : command.GetRunContractFailure(assignment.TargetRunId),
                runState == RuntimeRunState.Succeeded && !assignment.TransientPayloads ? command.ValidatedOutputContract : null);
            await AppendRunStateEventAsync(context, assignment, command.EventId, runState, completedAt,
                cancelled ? "Run cancelled" : command.Error ?? "Run completed", cancellationToken);
        }
        await SaveAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new RuntimeAssignmentTerminalResult(assignment, runState, false, current.ErrorMessage);
    }

    public async Task<IReadOnlyList<RuntimeAssignmentTerminalResult>> ExpireLeasesAsync(
        DateTimeOffset observedAt,
        int take,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var now = observedAt.UtcTicks;
        var documents = await context.WorkerAssignments
            .Where(value => (value.State == nameof(RuntimeAssignmentState.Assigned) && value.LeaseExpiresAt <= now)
                || ((value.State == nameof(RuntimeAssignmentState.Pending) || value.State == nameof(RuntimeAssignmentState.Assigned)
                    || value.State == nameof(RuntimeAssignmentState.WaitingForTool))
                && (value.RunDeadline <= now || (value.OwnerAssignmentId != null && !context.WorkerAssignments.Any(parent =>
                    parent.ScopeRef == value.OwnerScopeRef && parent.AssignmentId == value.OwnerAssignmentId
                    && parent.State == nameof(RuntimeAssignmentState.WaitingForTool))))))
            .OrderBy(value => value.LeaseExpiresAt == null || value.RunDeadline < value.LeaseExpiresAt
                ? value.RunDeadline : value.LeaseExpiresAt)
            .ThenBy(value => value.AssignmentId).Take(take).ToArrayAsync(cancellationToken);
        var results = new List<RuntimeAssignmentTerminalResult>(documents.Length);
        foreach (var document in documents)
        {
            var assignment = Deserialize(document).Value;
            var cancelled = assignment.CancellationRequestedAt is not null
                || await OwnerCancelledAsync(context, assignment, observedAt, cancellationToken);
            var timedOut = !cancelled && assignment.GetRunDeadline(observedAt) <= observedAt;
            var runState = cancelled ? RuntimeRunState.Cancelled : timedOut ? RuntimeRunState.TimedOut : RuntimeRunState.Failed;
            var errorCode = cancelled ? null : timedOut
                ? assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun ? "runtime_run_timed_out" : "flow_run_timed_out"
                : "worker_lost";
            var message = cancelled ? "Cancelled by the caller."
                : timedOut ? "The Run deadline expired." : "The Runtime Worker lease expired.";
            if (assignment.CurrentAttempt is { State: RuntimeAssignmentAttemptState.Active } current)
            {
                var ended = current with { State = RuntimeAssignmentAttemptState.Interrupted, CompletedAt = observedAt, ErrorCode = errorCode };
                assignment = assignment with { Attempts = assignment.Attempts.Take(assignment.Attempts.Count - 1).Append(ended).ToArray() };
            }
            if (!cancelled && !timedOut && assignment.CanRecoverGraphContinuation(observedAt))
            {
                Apply(document, assignment with { State = RuntimeAssignmentState.Pending, UpdatedAt = observedAt }, null, null);
                continue;
            }
            assignment = Apply(document, assignment with
            {
                State = cancelled ? RuntimeAssignmentState.Cancelled : RuntimeAssignmentState.Failed,
                TerminationErrorCode = errorCode,
                UpdatedAt = observedAt
            }, null, null);
            if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
            {
                await SetRunStateAsync(context, assignment, runState, observedAt, null, message, cancellationToken, errorCode);
                await AppendRunStateEventAsync(context, assignment, Guid.NewGuid(), runState, observedAt, message, cancellationToken);
            }
            results.Add(new RuntimeAssignmentTerminalResult(assignment, runState, false, message));
        }
        await SaveAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return results;
    }

    public async Task<IReadOnlyList<RuntimeAssignmentTerminalResult>> InterruptSupersededSessionsAsync(
        RuntimeWorkerId workerId,
        RuntimeWorkerSessionId activeSessionId,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var documents = await context.WorkerAssignments
            .Where(value => value.State == nameof(RuntimeAssignmentState.Assigned)
                && value.ActiveWorkerId == workerId.Value
                && value.ActiveWorkerSessionId != activeSessionId.Value)
            .ToArrayAsync(cancellationToken);
        var results = new List<RuntimeAssignmentTerminalResult>();
        foreach (var document in documents)
        {
            var assignment = Deserialize(document).Value;
            var attempt = assignment.CurrentAttempt;
            if (attempt?.WorkerId != workerId || attempt.WorkerSessionId == activeSessionId) continue;
            var cancelled = assignment.CancellationRequestedAt is not null;
            var interrupted = attempt with
            {
                State = RuntimeAssignmentAttemptState.Interrupted,
                CompletedAt = observedAt,
                ErrorCode = cancelled ? null : "worker_lost"
            };
            assignment = assignment with
            {
                State = cancelled ? RuntimeAssignmentState.Cancelled : RuntimeAssignmentState.Failed,
                UpdatedAt = observedAt,
                Attempts = assignment.Attempts.Take(assignment.Attempts.Count - 1).Append(interrupted).ToArray()
            };
            if (assignment.CanRecoverGraphContinuation(observedAt))
            {
                Apply(document, assignment with { State = RuntimeAssignmentState.Pending }, null, null);
                continue;
            }
            assignment = Apply(document, assignment, null, null);
            var runState = cancelled ? RuntimeRunState.Cancelled : RuntimeRunState.Failed;
            if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
            {
                await SetRunStateAsync(context, assignment, runState, observedAt, null,
                    cancelled ? "Cancelled by the caller." : "The Runtime Worker session was superseded.", cancellationToken,
                    cancelled ? null : "worker_lost");
                await AppendRunStateEventAsync(context, assignment, Guid.NewGuid(), runState, observedAt,
                    cancelled ? "Run cancelled after Worker session replacement" : "Runtime Worker session superseded", cancellationToken);
            }
            results.Add(new RuntimeAssignmentTerminalResult(assignment, runState, false));
        }
        await SaveAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return results;
    }

    private async Task<bool> OwnerCancelledAsync(RuntimeRunDbContext context, RuntimeWorkerAssignment assignment,
        DateTimeOffset observedAt, CancellationToken cancellationToken)
    {
        if (assignment.InvocationOwner is not { } owner) return false;
        var document = await context.WorkerAssignments.SingleOrDefaultAsync(value =>
            value.ScopeRef == owner.AssignmentScope.Value && value.AssignmentId == owner.AssignmentId, cancellationToken);
        var parent = document is null ? null : Deserialize(document).Value;
        if (assignment.GetRunDeadline(observedAt) <= observedAt)
            return parent?.CancellationRequestedAt is { } cancelledAt && cancelledAt < assignment.GetRunDeadline(observedAt);
        return !owner.Authorizes(parent, observedAt);
    }

    private RuntimeWorkerAssignment ValidateOwnership(
        RuntimeWorkerAssignmentDocument document,
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest,
        DateTimeOffset observedAt)
    {
        var assignment = Deserialize(document).Value;
        if (assignment.TransientPayloads && !assignment.TransientPayloadsAvailable)
            throw new RuntimeAssignmentException("direct_content_unavailable", "The ephemeral execution payload is no longer available.");
        var attempt = assignment.CurrentAttempt;
        if (assignment.State != RuntimeAssignmentState.Assigned || attempt is null || attempt.State != RuntimeAssignmentAttemptState.Active
            || attempt.Id != proof.AttemptId || attempt.WorkerId != proof.WorkerId || attempt.WorkerSessionId != proof.WorkerSessionId)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.NotOwned, "The assignment is not owned by this Worker session and attempt.");
        if (attempt.FencingGeneration != proof.FencingGeneration || assignment.FencingGeneration != proof.FencingGeneration)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.FencingRejected, "The assignment fencing generation is no longer current.");
        if (assignment.GetRunDeadline(observedAt) <= observedAt)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.RunDeadlineExpired, "The Run deadline has expired.");
        if (attempt.LeaseExpiresAt <= observedAt)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LeaseExpired, "The assignment lease has expired.");
        var storedDigest = document.OwnershipTokenDigest is null ? [] : Convert.FromHexString(document.OwnershipTokenDigest);
        if (storedDigest.Length != ownershipTokenDigest.Length || !CryptographicOperations.FixedTimeEquals(storedDigest, ownershipTokenDigest))
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.NotOwned, "The ownership token is invalid.");
        return assignment;
    }

    private static void ValidateTurn(RuntimeWorkerAssignment assignment, RuntimeAssignmentTurn turn)
    {
        var step = turn.StepExecutionId is { } stepId
            ? assignment.StepExecutions.SingleOrDefault(value => value.Id == stepId)
            : null;
        var expectedRunId = step?.FlowRunId ?? assignment.TargetRunId;
        if (turn.AttemptNumber != 1 || turn.AttemptId == Guid.Empty || turn.Id == Guid.Empty
            || !string.Equals(turn.RunId, expectedRunId, StringComparison.Ordinal))
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.InvalidCoordinate, "The Turn coordinate is invalid for this assignment.");
        if (turn.StepExecutionId is { } referencedStepId && assignment.StepExecutions.All(value => value.Id != referencedStepId))
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.InvalidCoordinate, "The Turn references an unknown StepExecution.");
    }

    private static void ValidateEventCoordinates(RuntimeWorkerAssignment assignment, RuntimeAssignmentExecutionEvent executionEvent)
    {
        var step = executionEvent.StepExecutionId is { } eventStepId
            ? assignment.StepExecutions.SingleOrDefault(value => value.Id == eventStepId)
            : null;
        var validRun = step is not null
            ? string.Equals(executionEvent.RunId, step.FlowRunId, StringComparison.Ordinal)
            : string.Equals(executionEvent.RunId, assignment.TargetRunId, StringComparison.Ordinal)
              || assignment.ChildFlowRunIds.Contains(executionEvent.RunId, StringComparer.Ordinal);
        if (executionEvent.EventId == Guid.Empty || executionEvent.AttemptEventSequence < 1
            || !validRun)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.InvalidCoordinate, "The execution event identity is invalid.");
        if (executionEvent.StepExecutionId is { } stepId && assignment.StepExecutions.All(value => value.Id != stepId))
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.InvalidCoordinate, "The event references an unknown StepExecution.");
        if (executionEvent.TurnId is not { } turnId) return;
        var turn = assignment.Turns.SingleOrDefault(value => value.Id == turnId)
            ?? throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.InvalidCoordinate, "The event references an unknown Turn.");
        if (executionEvent.TurnAttemptId != turn.AttemptId)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.InvalidCoordinate, "The event references an unknown TurnAttempt.");
        if (executionEvent.StepExecutionId != turn.StepExecutionId)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.InvalidCoordinate, "The event Turn and StepExecution do not belong to the same coordinate.");
    }

    private static bool Equivalent(RuntimeAssignmentExecutionEvent left, RuntimeAssignmentExecutionEvent right) =>
        left.EventId == right.EventId
        && left.AttemptEventSequence == right.AttemptEventSequence
        && left.OccurredAt == right.OccurredAt
        && string.Equals(left.Kind, right.Kind, StringComparison.Ordinal)
        && string.Equals(left.RunId, right.RunId, StringComparison.Ordinal)
        && left.StepExecutionId == right.StepExecutionId
        && left.TurnId == right.TurnId
        && left.TurnAttemptId == right.TurnAttemptId
        && left.ToolCallId == right.ToolCallId
        && NullableJsonEquals(left.Payload, right.Payload);

    private static bool NullableJsonEquals(JsonElement? left, JsonElement? right) =>
        left.HasValue == right.HasValue && (!left.HasValue || JsonElement.DeepEquals(left.Value, right!.Value));

    private void ValidateTerminalReplay(
        RuntimeWorkerAssignmentDocument document,
        RuntimeAssignmentOwnershipProof proof,
        byte[] ownershipTokenDigest)
    {
        var attempt = Deserialize(document).Value.CurrentAttempt;
        var storedDigest = document.OwnershipTokenDigest is null ? [] : Convert.FromHexString(document.OwnershipTokenDigest);
        if (attempt is null || attempt.Id != proof.AttemptId || attempt.WorkerId != proof.WorkerId
            || attempt.WorkerSessionId != proof.WorkerSessionId || attempt.FencingGeneration != proof.FencingGeneration
            || storedDigest.Length != ownershipTokenDigest.Length
            || !CryptographicOperations.FixedTimeEquals(storedDigest, ownershipTokenDigest))
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.NotOwned, "The terminal command does not belong to this assignment owner.");
    }

    private static async Task<RuntimeWorkerAssignmentDocument> RequiredAsync(
        RuntimeRunDbContext context,
        ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId,
        CancellationToken cancellationToken) =>
        await context.WorkerAssignments.SingleOrDefaultAsync(value => value.ScopeRef == scopeRef.Value
            && value.AssignmentId == assignmentId.Value, cancellationToken)
        ?? throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.NotOwned, "The assignment was not found.");

    private static async Task<RuntimeRunDocument> RequiredRunAsync(
        RuntimeRunDbContext context,
        RuntimeWorkerAssignment assignment,
        CancellationToken cancellationToken) =>
        await context.Runs.SingleOrDefaultAsync(value => value.ScopeRef == assignment.ExecutionScopeRef.Value
            && value.RunId == assignment.TargetRunId, cancellationToken)
        ?? throw new RuntimeRunNotFoundException(assignment.TargetRunId);

    private static async Task SetRunStateAsync(
        RuntimeRunDbContext context,
        RuntimeWorkerAssignment assignment,
        RuntimeRunState state,
        DateTimeOffset now,
        string? response,
        string? error,
        CancellationToken cancellationToken,
        string? errorCode = null,
        Agentstration.Schemas.DataContractFailure? contractFailure = null,
        RuntimeOutputValidation? validatedOutputContract = null)
    {
        var document = await RequiredRunAsync(context, assignment, cancellationToken);
        var run = JsonSerializer.Deserialize<RuntimeRun>(document.Payload, JsonOptions)
            ?? throw new InvalidOperationException($"Stored runtime run '{document.RunId}' is invalid.");
        if (run.Status.State.IsTerminal() && run.Status.State != RuntimeRunState.Cancelled) return;
        var usage = assignment.DeferredBatch is not null || state.IsTerminal() || state == RuntimeRunState.WaitingForTool
            ? assignment.GetRuntimeRunUsage(await ReadModelCallsAsync(context, assignment, cancellationToken)) : null;
        var status = run.Status with
        {
            State = state,
            StartedAt = state == RuntimeRunState.Running ? run.Status.StartedAt ?? now : run.Status.StartedAt,
            CompletedAt = state.IsTerminal() ? now : null,
            Response = response ?? run.Status.Response,
            Error = error,
            ErrorCode = errorCode,
            ContractFailure = contractFailure,
            ValidatedOutputContract = validatedOutputContract,
            InputTokens = usage?.InputTokens ?? run.Status.InputTokens,
            OutputTokens = usage?.OutputTokens ?? run.Status.OutputTokens,
            TotalTokens = usage?.TotalTokens ?? run.Status.TotalTokens
        };
        var etag = NewETag();
        document.State = state.ToString();
        document.ETag = etag;
        document.UpdatedAt = now.UtcTicks;
        document.Payload = JsonSerializer.Serialize(run with { Status = status, ETag = etag }, JsonOptions);
    }

    private static async Task<RuntimeModelCall[]> ReadModelCallsAsync(RuntimeRunDbContext context,
        RuntimeWorkerAssignment assignment, CancellationToken cancellationToken)
    {
        var projection = await SqliteRuntimeRunStore.ReadMetricsAsync(context, assignment.ExecutionScopeRef,
            assignment.TargetRunId, cancellationToken);
        return projection.Observations.Where(entry => entry.Kind == RuntimeRunEventKind.ModelCallCompleted)
            .Select(entry => entry.ModelCall).OfType<RuntimeModelCall>().ToArray();
    }

    private static async Task AppendRunStateEventAsync(
        RuntimeRunDbContext context,
        RuntimeWorkerAssignment assignment,
        Guid eventId,
        RuntimeRunState? state,
        DateTimeOffset timestamp,
        string? message,
        CancellationToken cancellationToken,
        RuntimeDeferredToolObservation? deferredTool = null)
    {
        var runEvent = new RuntimeRunEvent
        {
            ScopeRef = assignment.ExecutionScopeRef,
            EventId = eventId,
            RunId = assignment.TargetRunId,
            Kind = state is { } current && current.IsTerminal() ? RuntimeRunEventKind.RunCompleted : RuntimeRunEventKind.StatusChanged,
            DeferredTool = deferredTool,
            Timestamp = timestamp,
            Message = message,
            State = state
        };
        await SqliteRuntimeRunStore.StageEventAsync(context, runEvent, cancellationToken);
    }

    private RuntimeWorkerAssignment Apply(RuntimeWorkerAssignmentDocument document, RuntimeWorkerAssignment assignment, string? digest,
        DateTimeOffset? leaseExpiresAt)
    {
        assignment = assignment.WithoutTerminalDeferredToolPayloads();
        var etag = NewETag();
        document.State = assignment.State.ToString();
        document.FencingGeneration = assignment.FencingGeneration;
        document.LeaseExpiresAt = leaseExpiresAt?.UtcTicks;
        var activeAttempt = assignment.State == RuntimeAssignmentState.Assigned ? assignment.CurrentAttempt : null;
        document.ActiveWorkerId = activeAttempt?.WorkerId.Value;
        document.ActiveWorkerSessionId = activeAttempt?.WorkerSessionId.Value;
        document.OwnershipTokenDigest = digest;
        document.MetricsPayload = JsonSerializer.Serialize(RuntimeAssignmentMetrics.From(assignment), JsonOptions);
        document.Payload = JsonSerializer.Serialize(payloads?.Store(assignment) ?? assignment, JsonOptions);
        document.ETag = etag;
        document.UpdatedAt = assignment.UpdatedAt.UtcTicks;
        document.DeferredDispatchAt = DeferredDispatchTicks(assignment);
        document.RunDeadline = assignment.GetRunDeadline(DateTimeOffset.MaxValue)?.UtcTicks;
        return assignment;
    }

    private RuntimeWorkerAssignmentDocument ToDocument(RuntimeWorkerAssignment assignment, string etag, string? digest) => new()
    {
        ScopeRef = assignment.ExecutionScopeRef.Value,
        WorkspaceId = assignment.WorkspaceId.Value,
        AssignmentId = assignment.Id.Value,
        TargetKind = assignment.TargetKind.ToString(),
        TargetRunId = assignment.TargetRunId,
        RuntimeCapability = assignment.RuntimeCapability,
        RuntimeCapabilityVersion = assignment.RuntimeCapabilityVersion,
        ExecutionMaterialVersion = assignment.ExecutionMaterialVersion,
        State = assignment.State.ToString(),
        FencingGeneration = assignment.FencingGeneration,
        LeaseExpiresAt = assignment.CurrentAttempt?.LeaseExpiresAt.UtcTicks,
        ActiveWorkerId = assignment.State == RuntimeAssignmentState.Assigned ? assignment.CurrentAttempt?.WorkerId.Value : null,
        ActiveWorkerSessionId = assignment.State == RuntimeAssignmentState.Assigned ? assignment.CurrentAttempt?.WorkerSessionId.Value : null,
        OwnershipTokenDigest = digest,
        MetricsPayload = JsonSerializer.Serialize(RuntimeAssignmentMetrics.From(assignment), JsonOptions),
        Payload = JsonSerializer.Serialize(payloads?.Store(assignment) ?? assignment, JsonOptions),
        ETag = etag,
        CreatedAt = assignment.CreatedAt.UtcTicks,
        DeferredDispatchAt = DeferredDispatchTicks(assignment),
        RunDeadline = assignment.GetRunDeadline(DateTimeOffset.MaxValue)?.UtcTicks,
        OwnerScopeRef = assignment.InvocationOwner?.AssignmentScope.Value,
        OwnerAssignmentId = assignment.InvocationOwner?.AssignmentId,
        UpdatedAt = assignment.UpdatedAt.UtcTicks
    };

    private static long? DeferredDispatchTicks(RuntimeWorkerAssignment assignment) =>
        assignment.State == RuntimeAssignmentState.WaitingForTool ? assignment.DeferredBatch?.Next?.GetDispatchAt().UtcTicks : null;

    private async Task BackfillDeferredDispatchAsync(RuntimeRunDbContext context, CancellationToken cancellationToken)
    {
        var documents = await context.WorkerAssignments
            .Where(value => value.State == nameof(RuntimeAssignmentState.WaitingForTool) && value.DeferredDispatchAt == null)
            .ToArrayAsync(cancellationToken);
        foreach (var document in documents)
            document.DeferredDispatchAt = DeferredDispatchTicks(Deserialize(document).Value);
        await SaveAsync(context, cancellationToken);
    }

    private StoredRuntimeWorkerAssignment Deserialize(RuntimeWorkerAssignmentDocument document)
    {
        var assignment = JsonSerializer.Deserialize<RuntimeWorkerAssignment>(document.Payload, JsonOptions)
            ?? throw new InvalidOperationException($"Stored Runtime Worker assignment '{document.AssignmentId}' is invalid.");
        return new StoredRuntimeWorkerAssignment(payloads?.Restore(assignment) ?? assignment, document.ETag);
    }

    private static RuntimeRunState ToRunState(RuntimeAssignmentState state, string? errorCode) => state switch
    {
        RuntimeAssignmentState.Succeeded => RuntimeRunState.Succeeded,
        RuntimeAssignmentState.Cancelled => RuntimeRunState.Cancelled,
        RuntimeAssignmentState.Failed when errorCode is "runtime_run_timed_out" or "flow_run_timed_out" => RuntimeRunState.TimedOut,
        RuntimeAssignmentState.Failed => RuntimeRunState.Failed,
        _ => RuntimeRunState.Running
    };

    private static async Task SaveAsync(RuntimeRunDbContext context, CancellationToken cancellationToken)
    {
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException exception) { throw new RuntimeRunConcurrencyException(exception.Message); }
    }

    private static string NewETag() => $"\"{Guid.NewGuid():N}\"";
}
