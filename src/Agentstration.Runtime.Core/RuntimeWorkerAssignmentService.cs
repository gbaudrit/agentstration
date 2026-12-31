using System.Security.Cryptography;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed record RuntimeWorkerLeaseOptions
{
    public const string SectionName = "Agentstration:RuntimeWorker:Lease";

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(45);
    public TimeSpan MinimumSideEffectLeaseRemaining { get; init; } = TimeSpan.FromSeconds(5);

    public void Validate()
    {
        if (HeartbeatInterval < TimeSpan.FromSeconds(1))
            throw new InvalidOperationException("The Runtime Worker heartbeat interval must be at least one second.");
        if (LeaseDuration < HeartbeatInterval * 3)
            throw new InvalidOperationException("The Runtime Worker lease duration must be at least three heartbeat intervals.");
        if (LeaseDuration > TimeSpan.FromMinutes(15))
            throw new InvalidOperationException("The Runtime Worker lease duration cannot exceed fifteen minutes.");
        if (MinimumSideEffectLeaseRemaining < TimeSpan.FromSeconds(1)
            || MinimumSideEffectLeaseRemaining >= LeaseDuration)
            throw new InvalidOperationException("The side-effect lease safety margin must be at least one second and shorter than the lease duration.");
    }
}

public sealed partial class RuntimeWorkerAssignmentService(
    IRuntimeWorkerAssignmentStore assignments,
    TimeProvider timeProvider,
    RuntimeWorkerLeaseOptions options,
    RuntimeAssignmentAvailabilitySignal availability,
    RuntimeAssignmentLeaseGuardRegistry leaseGuards,
    IRuntimeAssignmentProjection? configuredProjection = null,
    IRuntimeAssignmentAdmission? admission = null)
{
    private const int MaximumEventPayloadLength = 2 * 1024 * 1024;

    private readonly IRuntimeAssignmentProjection projection = configuredProjection ?? new NullRuntimeAssignmentProjection();
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        options.Validate();
        await assignments.InitializeAsync(cancellationToken);
    }

    public Task<StoredRuntimeWorkerAssignment> CreateAsync(
        WorkspaceId workspaceId,
        string runId,
        string runtimeCapability,
        string runtimeCapabilityVersion,
        string executionMaterialVersion,
        string executionMaterialId,
        string executionMaterialDigest,
        CancellationToken cancellationToken)
        => CreateAsync(ResourceScopeRef.Workspace(workspaceId.Value), workspaceId, Guid.Empty, RuntimeAssignmentTargetKind.RuntimeRun, runId, runtimeCapability,
            runtimeCapabilityVersion, executionMaterialVersion, executionMaterialId, executionMaterialDigest, cancellationToken);

    public Task<StoredRuntimeWorkerAssignment> CreateAsync(
        WorkspaceId workspaceId,
        Guid tenantId,
        RuntimeAssignmentTargetKind targetKind,
        string runId,
        string runtimeCapability,
        string runtimeCapabilityVersion,
        string executionMaterialVersion,
        string executionMaterialId,
        string executionMaterialDigest,
        CancellationToken cancellationToken)
        => CreateAsync(ResourceScopeRef.Workspace(workspaceId.Value), workspaceId, tenantId, targetKind, runId,
            runtimeCapability, runtimeCapabilityVersion, executionMaterialVersion, executionMaterialId,
            executionMaterialDigest, cancellationToken);

    public Task<StoredRuntimeWorkerAssignment> CreateExactAsync(
        ResourceScopeRef scopeRef,
        Guid? tenantId,
        RuntimeAssignmentTargetKind targetKind,
        string runId,
        string runtimeCapability,
        string runtimeCapabilityVersion,
        string executionMaterialVersion,
        string executionMaterialId,
        string executionMaterialDigest,
        CancellationToken cancellationToken,
        DateTimeOffset? runDeadline = null,
        ToolInvocationOwner? invocationOwner = null) =>
        CreateAsync(scopeRef,
            scopeRef.Kind == ResourceScopeKind.Workspace && scopeRef.TargetId is { } workspaceId ? new WorkspaceId(workspaceId) : default,
            tenantId ?? Guid.Empty,
            targetKind, runId, runtimeCapability, runtimeCapabilityVersion, executionMaterialVersion,
            executionMaterialId, executionMaterialDigest, cancellationToken, runDeadline, invocationOwner);

    private Task<StoredRuntimeWorkerAssignment> CreateAsync(
        ResourceScopeRef scopeRef,
        WorkspaceId workspaceId,
        Guid tenantId,
        RuntimeAssignmentTargetKind targetKind,
        string runId,
        string runtimeCapability,
        string runtimeCapabilityVersion,
        string executionMaterialVersion,
        string executionMaterialId,
        string executionMaterialDigest,
        CancellationToken cancellationToken,
        DateTimeOffset? runDeadline = null,
        ToolInvocationOwner? invocationOwner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeCapability);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeCapabilityVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(executionMaterialVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(executionMaterialId);
        ArgumentException.ThrowIfNullOrWhiteSpace(executionMaterialDigest);
        ValidateExecutionCoordinates(scopeRef, tenantId, workspaceId);
        var now = timeProvider.GetUtcNow();
        return CreateAndSignalAsync(new RuntimeWorkerAssignment
        {
            WorkspaceId = workspaceId,
            ScopeRef = scopeRef,
            TenantId = tenantId,
            Id = new RuntimeAssignmentId(Guid.NewGuid()),
            TargetKind = targetKind,
            TargetRunId = runId,
            RuntimeCapability = runtimeCapability,
            RuntimeCapabilityVersion = runtimeCapabilityVersion,
            ExecutionMaterialVersion = executionMaterialVersion,
            ExecutionMaterialId = executionMaterialId,
            ExecutionMaterialDigest = executionMaterialDigest,
            RunDeadline = invocationOwner is { } owner && (runDeadline is null || owner.ExpiresAt < runDeadline)
                ? owner.ExpiresAt : runDeadline,
            InvocationOwner = invocationOwner,
            CreatedAt = now,
            UpdatedAt = now
        }, cancellationToken);
    }

    public async Task<ClaimedRuntimeWorkerAssignment?> ClaimNextAsync(
        RuntimeWorkerId workerId,
        RuntimeWorkerSessionId workerSessionId,
        string runtimeCapability,
        IReadOnlySet<string> runtimeCapabilityVersions,
        IReadOnlySet<string> executionMaterialVersions,
        int maximumConcurrentAssignments,
        CancellationToken cancellationToken)
    {
        if (workerId.Value == Guid.Empty || workerSessionId.Value == Guid.Empty)
            throw new ArgumentException("Worker and Worker session identifiers must be non-empty.");
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeCapability);
        if (runtimeCapabilityVersions.Count == 0 || executionMaterialVersions.Count == 0)
            throw new ArgumentException("At least one Runtime capability and execution-material version is required.");
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumConcurrentAssignments, 1);

        var now = timeProvider.GetUtcNow();
        var token = CreateOwnershipToken();
        var request = new RuntimeWorkerClaimRequest
        {
            AllowedAssignmentIds = admission?.ClaimableAssignmentIds,
            AttemptId = new RuntimeAssignmentAttemptId(Guid.NewGuid()),
            WorkerId = workerId,
            WorkerSessionId = workerSessionId,
            RuntimeCapability = runtimeCapability,
            RuntimeCapabilityVersions = runtimeCapabilityVersions,
            ExecutionMaterialVersions = executionMaterialVersions,
            MaximumConcurrentAssignments = maximumConcurrentAssignments
        };
        if (request.AllowedAssignmentIds is { Count: 0 }) return null;
        var claimed = await assignments.ClaimNextAsync(request, Digest(token), now, now.Add(options.LeaseDuration), cancellationToken);
        if (claimed is null) return null;
        if (admission?.ClaimableAssignmentIds is { } currentAdmission && !currentAdmission.Contains(claimed.Value.Id))
        {
            _ = await assignments.RequestCancellationExactAsync(claimed.Value.ExecutionScopeRef, claimed.Value.Id, timeProvider.GetUtcNow(), cancellationToken);
            return null;
        }
        var attempt = claimed.Value.CurrentAttempt ?? throw new InvalidOperationException("The claimed assignment has no active attempt.");
        return new ClaimedRuntimeWorkerAssignment(
            claimed.Value,
            new RuntimeAssignmentOwnershipProof
            {
                WorkspaceId = claimed.Value.WorkspaceId,
                ScopeRef = claimed.Value.ExecutionScopeRef,
                AssignmentId = claimed.Value.Id,
                AttemptId = attempt.Id,
                WorkerId = attempt.WorkerId,
                WorkerSessionId = attempt.WorkerSessionId,
                FencingGeneration = attempt.FencingGeneration,
                OwnershipToken = token
            },
            options.HeartbeatInterval);
    }

    public async Task<RuntimeAssignmentHeartbeat> HeartbeatAsync(RuntimeAssignmentOwnershipProof proof, CancellationToken cancellationToken)
    {
        EnsureAdmitted(proof);
        var renewed = await RetryAssignmentMutationAsync(() =>
        {
            var observed = timeProvider.GetUtcNow();
            return assignments.RenewAsync(proof, Digest(proof.OwnershipToken), observed, observed.Add(options.LeaseDuration), cancellationToken);
        }, cancellationToken);
        var cancellationRequested = renewed.Value.CancellationRequestedAt is not null;
        var attempt = renewed.Value.CurrentAttempt
            ?? throw new InvalidOperationException("A renewed assignment has no current attempt.");
        leaseGuards.Renew(proof, attempt.LeaseExpiresAt, cancellationRequested);
        return new RuntimeAssignmentHeartbeat(renewed.Value, cancellationRequested);
    }

    private static async Task<T> RetryAssignmentMutationAsync<T>(Func<Task<T>> mutate, CancellationToken token)
    {
        for (var retry = 0; ; retry++)
        {
            token.ThrowIfCancellationRequested();
            try { return await mutate(); }
            catch (RuntimeRunConcurrencyException) when (retry < 32) { await Task.Yield(); }
        }
    }

    private static Task RetryAssignmentMutationAsync(Func<Task> mutate, CancellationToken token) =>
        RetryAssignmentMutationAsync(async () => { await mutate(); return true; }, token);

    public async Task<RuntimeAssignmentAuthorization> AuthorizeAsync(
        RuntimeAssignmentOwnershipProof proof,
        CancellationToken cancellationToken)
    {
        EnsureAdmitted(proof);
        var authorization = await assignments.ValidateOwnershipAsync(proof, Digest(proof.OwnershipToken), timeProvider.GetUtcNow(), cancellationToken);
        if (authorization.Assignment.InvocationOwner is { } owner)
        {
            var parent = (await assignments.GetExactAsync(owner.AssignmentScope, new(owner.AssignmentId), cancellationToken))?.Value;
            if (!owner.Authorizes(parent, timeProvider.GetUtcNow()))
                throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.NotOwned, "The parent Tool invocation is no longer authorized.");
        }
        return authorization;
    }

    public Task<RuntimeAssignmentStepExecution> OpenStepExecutionAsync(
        RuntimeAssignmentOwnershipProof proof,
        string flowRunId,
        string flowVersion,
        string flowDefinitionHash,
        string stepDefinitionId,
        string stepName,
        string stepType,
        int definitionPosition,
        CancellationToken cancellationToken) => OpenStepExecutionAsync(proof, Guid.NewGuid(), flowRunId, flowVersion,
            flowDefinitionHash, stepDefinitionId, stepName, stepType, definitionPosition, cancellationToken);

    public Task<RuntimeAssignmentStepExecution> OpenStepExecutionAsync(
        RuntimeAssignmentOwnershipProof proof,
        Guid commandId,
        string flowRunId,
        string flowVersion,
        string flowDefinitionHash,
        string stepDefinitionId,
        string stepName,
        string stepType,
        int definitionPosition,
        CancellationToken cancellationToken)
    {
        if (commandId == Guid.Empty) throw new ArgumentException("The command identity must not be empty.", nameof(commandId));
        EnsureAdmitted(proof);
        ArgumentException.ThrowIfNullOrWhiteSpace(flowRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(flowVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(flowDefinitionHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepDefinitionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepName);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepType);
        ArgumentOutOfRangeException.ThrowIfNegative(definitionPosition);
        var now = timeProvider.GetUtcNow();
        return RetryAssignmentMutationAsync(() => assignments.OpenStepExecutionAsync(proof, Digest(proof.OwnershipToken), new RuntimeAssignmentStepExecution
        {
            CommandId = commandId,
            Id = Guid.NewGuid(),
            FlowRunId = flowRunId,
            FlowVersion = flowVersion,
            FlowDefinitionHash = flowDefinitionHash,
            StepDefinitionId = stepDefinitionId,
            StepName = stepName,
            StepType = stepType,
            DefinitionPosition = definitionPosition,
            OpenedAt = now
        }, timeProvider.GetUtcNow(), cancellationToken), cancellationToken);
    }

    public Task<RuntimeAssignmentTurn> OpenTurnAsync(
        RuntimeAssignmentOwnershipProof proof,
        string runId,
        Guid? stepExecutionId,
        string? participantId,
        CancellationToken cancellationToken) => OpenTurnAsync(proof, Guid.NewGuid(), runId, stepExecutionId, participantId, cancellationToken);

    public Task<RuntimeAssignmentTurn> OpenTurnAsync(
        RuntimeAssignmentOwnershipProof proof,
        Guid commandId,
        string runId,
        Guid? stepExecutionId,
        string? participantId,
        CancellationToken cancellationToken)
    {
        if (commandId == Guid.Empty) throw new ArgumentException("The command identity must not be empty.", nameof(commandId));
        EnsureAdmitted(proof);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var now = timeProvider.GetUtcNow();
        return RetryAssignmentMutationAsync(() => assignments.OpenTurnAsync(proof, Digest(proof.OwnershipToken), new RuntimeAssignmentTurn
        {
            CommandId = commandId,
            Id = Guid.NewGuid(),
            AttemptId = Guid.NewGuid(),
            AttemptNumber = 1,
            RunId = runId,
            StepExecutionId = stepExecutionId,
            ParticipantId = participantId,
            OpenedAt = now
        }, timeProvider.GetUtcNow(), cancellationToken), cancellationToken);
    }

    public Task RegisterChildFlowAsync(RuntimeAssignmentOwnershipProof proof, string childFlowRunId,
        CancellationToken cancellationToken)
    {
        EnsureAdmitted(proof);
        ArgumentException.ThrowIfNullOrWhiteSpace(childFlowRunId);
        return RetryAssignmentMutationAsync(() => assignments.RegisterChildFlowAsync(proof, Digest(proof.OwnershipToken), childFlowRunId,
            timeProvider.GetUtcNow(), cancellationToken), cancellationToken);
    }

    public async Task<RuntimeAssignmentEventAppendResult> AppendEventsAsync(
        RuntimeAssignmentOwnershipProof proof,
        IReadOnlyList<RuntimeAssignmentExecutionEvent> events,
        CancellationToken cancellationToken)
    {
        EnsureAdmitted(proof);
        if (events.Any(value => string.IsNullOrWhiteSpace(value.Kind) || value.Kind.Length > 128
            || value.Payload?.GetRawText().Length > MaximumEventPayloadLength))
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LimitExceeded,
                "Event kinds are limited to 128 characters and individual payloads to 2 MiB.");
        var result = await RetryAssignmentMutationAsync(() => assignments.AppendEventsAsync(proof, Digest(proof.OwnershipToken), events,
            timeProvider.GetUtcNow(), cancellationToken), cancellationToken);
        var assignment = (await assignments.GetExactAsync(proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken))!.Value;
        await projection.ProjectEventsAsync(assignment, events, cancellationToken);
        return result;
    }

    public Task StoreCheckpointAsync(
        RuntimeAssignmentOwnershipProof proof,
        string checkpointId,
        string schemaVersion,
        string compatibilityKey,
        System.Text.Json.JsonElement payload,
        CancellationToken cancellationToken)
    {
        EnsureAdmitted(proof);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointId);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(compatibilityKey);
        if (payload.GetRawText().Length > 1_048_576)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LimitExceeded,
                "A checkpoint payload cannot exceed 1 MiB.");
        var now = timeProvider.GetUtcNow();
        return RetryAssignmentMutationAsync(() => assignments.StoreCheckpointAsync(proof, Digest(proof.OwnershipToken),
            new RuntimeAssignmentCheckpoint(checkpointId, schemaVersion, compatibilityKey, payload.Clone(), now), timeProvider.GetUtcNow(), cancellationToken), cancellationToken);
    }

    public Task<RuntimeAssignmentCheckpoint?> GetCheckpointAsync(
        RuntimeAssignmentOwnershipProof proof,
        string checkpointId,
        CancellationToken cancellationToken)
    {
        EnsureAdmitted(proof);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointId);
        return assignments.GetCheckpointAsync(proof, Digest(proof.OwnershipToken), checkpointId,
            timeProvider.GetUtcNow(), cancellationToken);
    }

    public async Task<bool> IsToolSuspensionReplayAsync(RuntimeAssignmentOwnershipProof proof, string checkpointId,
        byte[] receipt, CancellationToken cancellationToken)
    {
        EnsureAdmitted(proof);
        var stored = await assignments.GetExactAsync(proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
        return stored?.Value.DeferredBatch is { SuspensionProof: { } accepted } batch
            && string.Equals(batch.CheckpointId, checkpointId, StringComparison.Ordinal)
            && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(accepted), receipt);
    }

    public async Task SuspendForToolAsync(RuntimeAssignmentOwnershipProof proof, RuntimeAssignmentCheckpoint checkpoint,
        RuntimeDeferredToolBatch batch, CancellationToken cancellationToken)
    {
        EnsureAdmitted(proof);
        await RetryAssignmentMutationAsync(() => assignments.SuspendForToolAsync(proof, Digest(proof.OwnershipToken),
            checkpoint, batch, timeProvider.GetUtcNow(), cancellationToken), cancellationToken);
        leaseGuards.Revoke(proof);
        availability.Pulse();
    }

    public async Task<StoredRuntimeWorkerAssignment> RequestCancellationAsync(
        WorkspaceId workspaceId,
        RuntimeAssignmentId assignmentId,
        CancellationToken cancellationToken)
    {
        var result = await assignments.RequestCancellationAsync(
            workspaceId, assignmentId, timeProvider.GetUtcNow(), cancellationToken);
        leaseGuards.Revoke(workspaceId, assignmentId);
        return result;
    }

    public async Task<StoredRuntimeWorkerAssignment> RequestCancellationExactAsync(
        ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId,
        CancellationToken cancellationToken)
    {
        var result = await assignments.RequestCancellationExactAsync(
            scopeRef, assignmentId, timeProvider.GetUtcNow(), cancellationToken);
        leaseGuards.Revoke(result.Value.WorkspaceId, assignmentId);
        return result;
    }

    public Task<RuntimeAssignmentTerminalResult> CompleteAsync(
        RuntimeAssignmentOwnershipProof proof,
        RuntimeAssignmentTerminalCommand command,
        CancellationToken cancellationToken,
        RuntimeReferenceFinalizer? referenceFinalizer = null) =>
        CompleteAsync(proof, command, null, cancellationToken, referenceFinalizer);

    internal async Task<RuntimeAssignmentTerminalResult> CompleteAsync(
        RuntimeAssignmentOwnershipProof proof,
        RuntimeAssignmentTerminalCommand command,
        Func<RuntimeWorkerAssignment, CancellationToken, Task>? validateSuccess,
        CancellationToken cancellationToken,
        RuntimeReferenceFinalizer? referenceFinalizer = null)
    {
        EnsureAdmitted(proof);
        var digest = Digest(proof.OwnershipToken);
        var result = await RetryAssignmentMutationAsync(async () =>
        {
            var validated = command;
            if (command.Outcome == RuntimeAssignmentTerminalOutcome.Succeeded && (validateSuccess is not null || referenceFinalizer is not null))
            {
                RuntimeAssignmentAuthorization authorization;
                try
                {
                    authorization = await AuthorizeAsync(proof, cancellationToken);
                }
                catch (RuntimeAssignmentException error) when (error.Code == RuntimeAssignmentErrorCodes.NotOwned)
                {
                    // A concurrent completion may already have retired the active lease.
                    // Only the terminal store can authenticate a replay against that lease.
                    var snapshot = await assignments.GetExactAsync(proof.ExecutionScopeRef, proof.AssignmentId, cancellationToken);
                    if (snapshot?.Value.State is not (RuntimeAssignmentState.Succeeded or RuntimeAssignmentState.Failed or RuntimeAssignmentState.Cancelled))
                        throw;
                    return await assignments.CompleteAsync(proof, digest, command, timeProvider.GetUtcNow(), cancellationToken);
                }

                if (!authorization.CancellationRequested)
                {
                    if (validateSuccess is not null)
                        await validateSuccess(authorization.Assignment, cancellationToken);
                    if (referenceFinalizer is not null &&
                        await referenceFinalizer.RequiresValidationAsync(authorization.Assignment, command, cancellationToken))
                        validated = await referenceFinalizer.ValidateAsync(authorization.Assignment, command, cancellationToken);
                }
                // The store verifies that the append-only coordinates do not change between validation and completion.
                validated = validated with { ValidatedExecution = RuntimeAssignmentExecutionFence.From(authorization.Assignment) };
            }
            return await assignments.CompleteAsync(proof, digest, validated, timeProvider.GetUtcNow(), cancellationToken);
        }, cancellationToken);
        leaseGuards.Revoke(proof.WorkspaceId, proof.AssignmentId);
        await projection.ProjectTerminalAsync(result, cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<RuntimeAssignmentTerminalResult>> ExpireLeasesAsync(int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        var results = await assignments.ExpireLeasesAsync(timeProvider.GetUtcNow(), Math.Min(take, 1000), cancellationToken);
        foreach (var result in results) leaseGuards.Revoke(result.Assignment.WorkspaceId, result.Assignment.Id);
        foreach (var result in results) await projection.ProjectTerminalAsync(result, cancellationToken);
        return results;
    }

    public async Task<IReadOnlyList<RuntimeAssignmentTerminalResult>> InterruptSupersededSessionsAsync(
        RuntimeWorkerId workerId,
        RuntimeWorkerSessionId activeSessionId,
        CancellationToken cancellationToken)
    {
        var results = await assignments.InterruptSupersededSessionsAsync(workerId, activeSessionId, timeProvider.GetUtcNow(), cancellationToken);
        foreach (var result in results) leaseGuards.Revoke(result.Assignment.WorkspaceId, result.Assignment.Id);
        foreach (var result in results) await projection.ProjectTerminalAsync(result, cancellationToken);
        return results;
    }

    public Task<StoredRuntimeWorkerAssignment?> GetByTargetAsync(
        WorkspaceId workspaceId,
        RuntimeAssignmentTargetKind targetKind,
        string targetRunId,
        CancellationToken cancellationToken) =>
        assignments.GetByTargetAsync(workspaceId, targetKind, targetRunId, cancellationToken);

    public Task<StoredRuntimeWorkerAssignment?> GetByTargetExactAsync(
        ResourceScopeRef scopeRef,
        RuntimeAssignmentTargetKind targetKind,
        string targetRunId,
        CancellationToken cancellationToken) =>
        assignments.GetByTargetExactAsync(scopeRef, targetKind, targetRunId, cancellationToken);

    public async Task<StoredRuntimeWorkerAssignment> RequeueAsync(
        WorkspaceId workspaceId,
        RuntimeAssignmentId assignmentId,
        CancellationToken cancellationToken)
    {
        var stored = await assignments.RequeueAsync(workspaceId, assignmentId, timeProvider.GetUtcNow(), cancellationToken);
        availability.Pulse();
        return stored;
    }

    public async Task<StoredRuntimeWorkerAssignment> RequeueExactAsync(
        ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId,
        CancellationToken cancellationToken)
    {
        var stored = await assignments.RequeueExactAsync(scopeRef, assignmentId, timeProvider.GetUtcNow(), cancellationToken);
        availability.Pulse();
        return stored;
    }

    private async Task<StoredRuntimeWorkerAssignment> CreateAndSignalAsync(
        RuntimeWorkerAssignment assignment,
        CancellationToken cancellationToken)
    {
        StoredRuntimeWorkerAssignment stored;
        try
        {
            stored = await assignments.CreateAsync(assignment, cancellationToken);
        }
        catch (RuntimeAssignmentTargetConflictException)
        {
            // Initial delivery and recovery can both observe an empty target. The winner may
            // already have an active lease, so join its original admission without requeueing.
            var winner = await assignments.GetByTargetExactAsync(assignment.ExecutionScopeRef, assignment.TargetKind,
                assignment.TargetRunId, cancellationToken);
            if (winner is null || !SameAdmission(winner.Value, assignment)) throw;
            return winner;
        }
        availability.Pulse();
        return stored;
    }

    private static bool SameAdmission(RuntimeWorkerAssignment current, RuntimeWorkerAssignment requested) =>
        current.ExecutionScopeRef == requested.ExecutionScopeRef
        && current.WorkspaceId == requested.WorkspaceId
        && current.TenantId == requested.TenantId
        && current.TargetKind == requested.TargetKind
        && current.TargetRunId == requested.TargetRunId
        && current.RuntimeCapability == requested.RuntimeCapability
        && current.RuntimeCapabilityVersion == requested.RuntimeCapabilityVersion
        && current.ExecutionMaterialVersion == requested.ExecutionMaterialVersion
        && current.ExecutionMaterialId == requested.ExecutionMaterialId
        && current.ExecutionMaterialDigest == requested.ExecutionMaterialDigest
        && current.RunDeadline == requested.RunDeadline
        && current.InvocationOwner == requested.InvocationOwner;

    public async Task<StoredRuntimeWorkerAssignment> RequeueInterruptedFlowExactAsync(ResourceScopeRef scopeRef,
        RuntimeAssignmentId assignmentId, CancellationToken cancellationToken)
    {
        var stored = await assignments.RequeueInterruptedFlowExactAsync(scopeRef, assignmentId, timeProvider.GetUtcNow(), cancellationToken);
        availability.Pulse();
        return stored;
    }

    private void EnsureAdmitted(RuntimeAssignmentOwnershipProof proof)
    {
        if (admission?.ClaimableAssignmentIds is { } allowed && !allowed.Contains(proof.AssignmentId))
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.ExecutionSuspended, "Assignment execution is suspended by the host.");
    }

    private static string CreateOwnershipToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Digest(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        return SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
    }

    private static void ValidateExecutionCoordinates(ResourceScopeRef scopeRef, Guid tenantId, WorkspaceId workspaceId)
    {
        var valid = scopeRef.Kind switch
        {
            ResourceScopeKind.Instance => tenantId == Guid.Empty && workspaceId.Value == Guid.Empty,
            ResourceScopeKind.Tenant => scopeRef.TargetId == tenantId && workspaceId.Value == Guid.Empty,
            // TenantId was not persisted by the original Workspace-only assignment contract. Keep
            // those records readable while exact-scope producers always supply the tenant coordinate.
            ResourceScopeKind.Workspace => scopeRef.TargetId == workspaceId.Value,
            _ => false
        };
        if (!valid)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.InvalidCoordinate,
                "The assignment coordinates do not match the exact execution scope.");
    }
}
