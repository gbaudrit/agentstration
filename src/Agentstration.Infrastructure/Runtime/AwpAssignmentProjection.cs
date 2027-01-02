using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.Options;

namespace Agentstration.Infrastructure.Runtime;

public sealed class AwpAssignmentProjection(
    IRuntimeRunStore runtimeRuns,
    IFlowRepository flowRuns,
    IFlowRunEventSink flowEvents,
    TimeProvider timeProvider,
    IOptions<FlowRunExecutionOptions> flowOptions,
    IFlowInputRequestSink? inputRequestSink = null,
    FlowRunTokenUsageConsolidator? configuredTokenUsageConsolidator = null,
    Agentstration.DataSources.DataSourceFlowOutcomeService? dataSourceOutcomes = null) : IRuntimeAssignmentProjection
{
    private static readonly JsonSerializerOptions ContractJson = new(JsonSerializerDefaults.Web);
    private readonly FlowRunTokenUsageConsolidator tokenUsageConsolidator =
        configuredTokenUsageConsolidator ?? new(flowRuns);

    public async Task ProjectEventsAsync(RuntimeWorkerAssignment assignment,
        IReadOnlyList<RuntimeAssignmentExecutionEvent> events, CancellationToken cancellationToken)
    {
        foreach (var executionEvent in events)
        {
            if (assignment.TargetKind == RuntimeAssignmentTargetKind.RuntimeRun)
                await ProjectRuntimeEventAsync(assignment, executionEvent, cancellationToken);
            else
                await ProjectFlowEventAsync(assignment, executionEvent, cancellationToken);
        }
    }

    public async Task ProjectTerminalAsync(RuntimeAssignmentTerminalResult result,
        CancellationToken cancellationToken)
    {
        if (result.Assignment.TargetKind != RuntimeAssignmentTargetKind.FlowRun) return;
        var runs = new List<FlowRun>();
        const int pageSize = 200;
        for (var skip = 0; ; skip += pageSize)
        {
            var keys = await flowRuns.ListRunKeysAsync(skip, pageSize, cancellationToken);
            foreach (var key in keys.Where(value => value.ScopeRef == result.Assignment.ExecutionScopeRef))
            {
                var candidate = await flowRuns.GetRunExactAsync(key.ScopeRef, key.RunId, cancellationToken);
                if (candidate?.Value.RootFlowRunId == result.Assignment.TargetRunId)
                    runs.Add(candidate.Value);
            }
            if (keys.Count < pageSize) break;
        }
        foreach (var run in runs.OrderByDescending(value => value.NestingDepth))
            await ProjectFlowTerminalAsync(result.Assignment, run.Id, result, cancellationToken);
        await ProjectFlowTerminalAsync(result.Assignment, result.Assignment.TargetRunId, result, cancellationToken);
    }

    private async Task ProjectFlowTerminalAsync(RuntimeWorkerAssignment assignment, string runId,
        RuntimeAssignmentTerminalResult result, CancellationToken cancellationToken)
    {
        var stored = await flowRuns.GetRunExactAsync(result.Assignment.ExecutionScopeRef,
            runId, cancellationToken);
        if (stored is null || stored.Value.Status.IsTerminal()
            || stored.Value.Status == FlowRunStatus.WaitingForInput) return;

        var now = timeProvider.GetUtcNow();
        var assignmentSucceeded = assignment.State == RuntimeAssignmentState.Succeeded;
        var cancelled = assignment.State == RuntimeAssignmentState.Cancelled;
        var terminalPayload = TerminalPayload(assignment, runId);
        var functionalFailure = assignmentSucceeded && IsFailed(terminalPayload);
        var succeeded = assignmentSucceeded && !functionalFailure;
        var output = assignmentSucceeded ? Property(terminalPayload, "output") : null;
        var errorCode = assignment.TerminationErrorCode ?? assignment.CurrentAttempt?.ErrorCode ?? (cancelled ? "flow_run_cancelled" : "worker_execution_failed");
        if (functionalFailure) errorCode = StringProperty(terminalPayload, "errorCode") ?? "FLOW_FAILED";
        var diagnostic = errorCode switch
        {
            "deferred_flow_execution_unsupported" or "deferred_flow_step_unsupported" => "The graph cannot resume this Tool invocation.",
            "deferred_tool_outcome_uncertain" => "The Tool outcome could not be confirmed.",
            "flow_checkpoint_invalid" => "The recorded graph continuation is invalid.",
            _ => null
        };
        var graphFailure = diagnostic is null ? null : assignment.GraphAdmission?.UnsupportedStep
            ?? stored.Value.Steps.LastOrDefault(step => step.Status == FlowStepRunStatus.Running)?.StepName;
        var unknown = assignment.DeferredBatch?.Calls.FirstOrDefault(call =>
            call.GraphToolStep is not null && call.OutcomeCode == "deferred_tool_outcome_uncertain");
        if (unknown is not null && errorCode == "deferred_tool_outcome_uncertain")
            graphFailure = unknown.GraphToolStep;
        var timedOut = string.Equals(errorCode, "flow_run_timed_out", StringComparison.Ordinal);
        var status = succeeded ? FlowRunStatus.Succeeded : cancelled ? FlowRunStatus.Cancelled
            : timedOut ? FlowRunStatus.TimedOut : FlowRunStatus.Failed;
        var updated = stored.Value with
        {
            Status = status,
            Output = output,
            OutputName = StringProperty(terminalPayload, "outputName"),
            OutputOutcome = ParseOutcome(terminalPayload),
            Error = succeeded ? null : new FlowRunError(errorCode,
                diagnostic is not null ? diagnostic
                : cancelled ? "The Flow Run was cancelled."
                : functionalFailure ? StringProperty(terminalPayload, "error") ?? "Flow execution failed."
                : SafeAssignmentFailureMessage(errorCode, result.ErrorMessage),
                diagnostic is not null ? null : functionalFailure ? StringProperty(terminalPayload, "errorDetails")
                    : stored.Value.Steps.LastOrDefault(value => value.Error?.Details is not null)?.Error?.Details ?? assignment.CurrentAttempt?.ErrorDetails)
            {
                Origin = graphFailure is not null ? new FlowFailureOrigin(runId, graphFailure)
                    : stored.Value.Steps.LastOrDefault(value => value.Error is not null)?.Error?.Origin
                    ?? (errorCode is "required_tool_not_called" or "required_tool_call_failed"
                        && stored.Value.Steps.LastOrDefault(value => value.Status == FlowStepRunStatus.Running) is { } active
                        ? new(runId, active.StepName, stored.Value.ProcessOrigin?.UnitKey) : null),
                InvocationId = unknown?.Id,
                AttemptId = unknown?.ExecutionId
            },
            CompletedAt = now,
            ExecutionLeaseId = null,
            ExecutionLeaseExpiresAt = null,
            Steps = stored.Value.Steps.Select(step => step.Status switch
            {
                FlowStepRunStatus.Running => step with
                {
                    Status = cancelled ? FlowStepRunStatus.Cancelled : FlowStepRunStatus.Failed,
                    CompletedAt = now,
                    Error = succeeded ? null : new FlowRunError(errorCode, "The Runtime Worker stopped during this step.")
                },
                FlowStepRunStatus.NotStarted => step with
                {
                    Status = FlowStepRunStatus.Skipped,
                    CompletedAt = now
                },
                _ => step
            }).ToArray()
        };
        updated = updated with
        {
            TokenUsage = await tokenUsageConsolidator.FinalizeAsync(updated, cancellationToken)
        };
        await flowRuns.UpdateRunAsync(updated, stored.ETag, cancellationToken);
        if (dataSourceOutcomes is not null && runId == assignment.TargetRunId)
            await dataSourceOutcomes.ApplyAsync(updated.WorkspaceId.Value, runId, status switch
            {
                FlowRunStatus.Succeeded => Agentstration.DataSources.Contracts.DataSourceAcquisitionState.Succeeded,
                FlowRunStatus.Cancelled => Agentstration.DataSources.Contracts.DataSourceAcquisitionState.Cancelled,
                FlowRunStatus.TimedOut => Agentstration.DataSources.Contracts.DataSourceAcquisitionState.TimedOut,
                _ => Agentstration.DataSources.Contracts.DataSourceAcquisitionState.Failed
            }, now, updated.Error?.Code, updated.Output, Agentstration.Infrastructure.Flows.DataSourceAcquisitionFlowGateway.Progress(updated),
                Agentstration.Schemas.DataContracts.ParseFailure(updated.Error?.Details), cancellationToken);
        await AppendFlowEventAsync(updated, status switch
        {
            FlowRunStatus.Succeeded => FlowRunEventType.FlowRunCompleted,
            FlowRunStatus.Cancelled => FlowRunEventType.FlowRunCancelled,
            FlowRunStatus.TimedOut => FlowRunEventType.FlowRunTimedOut,
            _ => FlowRunEventType.FlowRunFailed
        }, null, succeeded ? output : JsonSerializer.SerializeToElement(updated.Error), now, cancellationToken);
    }

    private async Task ProjectRuntimeEventAsync(RuntimeWorkerAssignment assignment,
        RuntimeAssignmentExecutionEvent executionEvent, CancellationToken cancellationToken)
    {
        var kind = executionEvent.Kind switch
        {
            "RunStarted" => RuntimeRunEventKind.StatusChanged,
            "StepStarted" => RuntimeRunEventKind.StepStarted,
            "StepCompleted" => RuntimeRunEventKind.StepCompleted,
            "TurnStarted" => RuntimeRunEventKind.StepStarted,
            "TurnCompleted" => RuntimeRunEventKind.StepCompleted,
            "ResponseDelta" => RuntimeRunEventKind.ResponseDelta,
            "ToolCallStarted" => RuntimeRunEventKind.ToolCallStarted,
            "ToolCallCompleted" => RuntimeRunEventKind.ToolCallCompleted,
            "ToolCallFailed" => RuntimeRunEventKind.ToolCallFailed,
            "Diagnostic" => RuntimeRunEventKind.Metrics,
            _ => (RuntimeRunEventKind?)null
        };
        if (kind is null) return;
        var content = executionEvent.Payload is { } payload && payload.TryGetProperty("content", out var value)
            ? value.GetString() : null;
        await runtimeRuns.AppendEventAsync(new RuntimeRunEvent
        {
            ScopeRef = assignment.ExecutionScopeRef,
            EventId = executionEvent.EventId,
            RunId = executionEvent.RunId,
            Kind = kind.Value,
            Timestamp = executionEvent.OccurredAt,
            Message = executionEvent.Kind,
            Content = content,
            State = executionEvent.Kind == "RunStarted" ? RuntimeRunState.Running : null
        }, cancellationToken);
    }

    private async Task ProjectFlowEventAsync(RuntimeWorkerAssignment assignment,
        RuntimeAssignmentExecutionEvent executionEvent, CancellationToken cancellationToken)
    {
        var stored = await flowRuns.GetRunExactAsync(assignment.ExecutionScopeRef, executionEvent.RunId, cancellationToken);
        if (stored is null) return;
        var step = executionEvent.StepExecutionId is { } stepId
            ? assignment.StepExecutions.SingleOrDefault(value => value.Id == stepId)
            : null;
        var durableGraph = assignment.GraphAdmission is not null && executionEvent.RunId == assignment.TargetRunId;
        if (durableGraph && (assignment.CancellationRequestedAt is not null || stored.Value.Status.IsTerminal())) return;
        var notifyProcess = false;
        switch (executionEvent.Kind)
        {
            case "RunStarted":
                if (stored.Value.Status is FlowRunStatus.Pending or FlowRunStatus.WaitingForChild)
                {
                    notifyProcess = true;
                    await UpdateFlowAsync(stored, stored.Value with
                    {
                        Status = FlowRunStatus.Running,
                        StartedAt = stored.Value.StartedAt ?? executionEvent.OccurredAt,
                        ExecutionLeaseId = assignment.Id.Value.ToString("N"),
                        ExecutionLeaseExpiresAt = assignment.CurrentAttempt?.LeaseExpiresAt
                    }, FlowRunEventType.FlowRunStarted, null, null, executionEvent.OccurredAt, cancellationToken);
                }
                break;
            case "StepStarted" when step is not null:
                if ((durableGraph || stored.Value.ProcessOrigin is not null) && (stored.Value.Status.IsTerminal()
                    || stored.Value.Steps.Single(value => value.StepName == step.StepDefinitionId).Status != FlowStepRunStatus.NotStarted)) break;
                notifyProcess = true;
                await MutateStepAsync(stored, step.StepDefinitionId, current => current with
                {
                    Status = FlowStepRunStatus.Running,
                    StartedAt = current.StartedAt ?? executionEvent.OccurredAt,
                    Attempt = Math.Max(1, current.Attempt)
                }, FlowRunEventType.StepRunStarted, executionEvent.Payload, executionEvent.OccurredAt, step.Id, cancellationToken);
                break;
            case "StepCompleted" when step is not null:
                if ((durableGraph || stored.Value.ProcessOrigin is not null) && (stored.Value.Status.IsTerminal()
                    || stored.Value.Steps.Single(value => value.StepName == step.StepDefinitionId).Status is FlowStepRunStatus.Succeeded or FlowStepRunStatus.Failed)) break;
                notifyProcess = true;
                var failed = executionEvent.Payload is { } completedPayload
                    && completedPayload.TryGetProperty("status", out var completedStatus)
                    && string.Equals(completedStatus.GetString(), "failed", StringComparison.OrdinalIgnoreCase);
                if (!failed && stored.Value.Steps.Single(value => value.StepName == step.StepDefinitionId).Process is { } processAdmission)
                {
                    if (processAdmission.RequiresClosure && !processAdmission.Closed
                        || processAdmission.TotalUnits is { } total && total != processAdmission.Units.Count)
                        throw new RuntimeGovernedOperationException("process_incomplete", "The owning step cannot complete before process admission closes and all required units are admitted.");
                    foreach (var unit in processAdmission.Units)
                    {
                        var child = await flowRuns.GetRunExactAsync(stored.Value.ExecutionScopeRef, unit.RunId, cancellationToken);
                        if (child?.Value.Status != FlowRunStatus.Succeeded || child.Value.ParentFlowRunId != stored.Value.Id)
                            throw new RuntimeGovernedOperationException("process_incomplete", "The owning step cannot succeed before its process runs succeed.");
                    }
                }
                var childFlowRunIds = StringArrayProperty(executionEvent.Payload, "childFlowRunIds");
                var artifactStorageFlowRunId = StringProperty(executionEvent.Payload, "artifactStorageFlowRunId");
                var artifacts = ParseArtifacts(executionEvent.Payload);
                var usage = FlowStepRunUsage.ReadFromStepPayload(executionEvent.Payload);
                var failureOrigin = failed ? await ResolveFailureOriginAsync(stored.Value, step.StepDefinitionId,
                    executionEvent.Payload, cancellationToken) : null;
                await MutateStepAsync(stored, step.StepDefinitionId, current => current with
                {
                    Status = failed ? FlowStepRunStatus.Failed : FlowStepRunStatus.Succeeded,
                    CompletedAt = executionEvent.OccurredAt,
                    Output = Property(executionEvent.Payload, "output"),
                    Contracts = Property(executionEvent.Payload, "contracts")?.Deserialize<Agentstration.Schemas.InvocationDataContracts>(ContractJson),
                    ArtifactContracts = Property(executionEvent.Payload, "artifactContracts")?.Deserialize<Agentstration.Schemas.InvocationDataContracts[]>(ContractJson) ?? [],
                    MoreArtifactContracts = Property(executionEvent.Payload, "moreArtifactContracts") is { ValueKind: JsonValueKind.True },
                    SelectedTransition = StringProperty(executionEvent.Payload, "selectedTransition"),
                    AgentResourceId = StringProperty(executionEvent.Payload, "agentResourceId") ?? current.AgentResourceId,
                    AgentVersion = LongProperty(executionEvent.Payload, "agentVersion") ?? current.AgentVersion,
                    ModelProfileResourceId = StringProperty(executionEvent.Payload, "modelProfileResourceId")
                        ?? current.ModelProfileResourceId,
                    ChildFlowRunId = childFlowRunIds.LastOrDefault(value =>
                            !string.Equals(value, artifactStorageFlowRunId, StringComparison.Ordinal))
                        ?? current.ChildFlowRunId,
                    ChildFlowRunIds = Merge(current.ChildFlowRunIds, childFlowRunIds),
                    RepeatIteration = IntProperty(executionEvent.Payload, "repeatIteration") ?? current.RepeatIteration,
                    ToolRoute = ParseToolRoute(executionEvent.Payload) ?? current.ToolRoute,
                    Tools = ParseToolIdentity(executionEvent.Payload) is { } tool ? [tool] : current.Tools,
                    Provider = ParseProviderIdentity(executionEvent.Payload) ?? current.Provider,
                    Usage = usage ?? current.Usage,
                    UsageStepExecutionId = usage is null ? current.UsageStepExecutionId : step.Id,
                    Artifacts = artifacts.Count > 0 ? artifacts : current.Artifacts,
                    ArtifactStorageFlowRunId = artifactStorageFlowRunId ?? current.ArtifactStorageFlowRunId,
                    Error = failed ? new FlowRunError(StringProperty(executionEvent.Payload, "errorCode") ?? "flow_step_failed",
                        StringProperty(executionEvent.Payload, "error") ?? "The Flow step failed.", StringProperty(executionEvent.Payload, "errorDetails"))
                    { Origin = failureOrigin } : null
                }, failed ? FlowRunEventType.StepRunFailed : FlowRunEventType.StepRunCompleted,
                    executionEvent.Payload, executionEvent.OccurredAt, step.Id, cancellationToken);
                break;
            case "ResponseDelta":
                await AppendFlowEventAsync(stored.Value, FlowRunEventType.StepOutputDelta, step?.StepDefinitionId,
                    executionEvent.Payload, executionEvent.OccurredAt, cancellationToken);
                break;
            case "TurnStarted":
                await AppendFlowEventAsync(stored.Value, FlowRunEventType.ParticipantTurnStarted, step?.StepDefinitionId,
                    executionEvent.Payload, executionEvent.OccurredAt, cancellationToken);
                break;
            case "TurnCompleted":
                await AppendFlowEventAsync(stored.Value, FlowRunEventType.ParticipantTurnCompleted, step?.StepDefinitionId,
                    executionEvent.Payload, executionEvent.OccurredAt, cancellationToken);
                break;
            case "RunCompleted" when executionEvent.RunId != assignment.TargetRunId || assignment.RunDeadline is null:
                if (stored.Value.Status.IsTerminal()) break;
                notifyProcess = true;
                await CompleteChildAsync(stored, executionEvent.Payload, executionEvent.OccurredAt, cancellationToken);
                break;
            case "WaitingForInput":
                await SuspendForInputAsync(assignment, stored, executionEvent.Payload,
                    executionEvent.OccurredAt, cancellationToken);
                break;
        }
        if (notifyProcess && stored.Value.ProcessOrigin is { } process)
        {
            var ownerIds = new[] { process.OwnerRunId, stored.Value.RootFlowRunId }.OfType<string>().Distinct(StringComparer.Ordinal);
            foreach (var ownerId in ownerIds)
            {
                var owner = await flowRuns.GetRunExactAsync(stored.Value.ExecutionScopeRef, ownerId, cancellationToken);
                if (owner?.Value.Scope != stored.Value.Scope) continue;
                await AppendFlowEventAsync(owner.Value, FlowRunEventType.ProcessUnitChanged, ownerId == process.OwnerRunId ? process.OwnerStepName : null,
                    JsonSerializer.SerializeToElement(new
                    {
                        processRunId = stored.Value.Id,
                        process.OwnerRunId,
                        process.OwnerStepName,
                        process.UnitKey,
                        process.Ordinal,
                        stepName = step?.StepDefinitionId,
                        sourceEventId = executionEvent.EventId
                    }),
                    executionEvent.OccurredAt, cancellationToken);
            }
        }
    }

    private async Task SuspendForInputAsync(RuntimeWorkerAssignment assignment, StoredFlowRun stored,
        JsonElement? payload, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        if (stored.Value.ToolExecutionDeadline is not null)
            throw new RuntimeExecutionMaterialException("tool_flow_input_unsupported",
                "A Flow invoked by a Tool cannot wait for external input.");
        var runtimeRequestId = RequiredString(payload, "runtimeRequestId");
        var stateId = RequiredString(payload, "stateId");
        var runtimeType = RequiredString(payload, "runtimeType");
        if (!assignment.Checkpoints.Any(value => value.CheckpointId == stateId
            && string.Equals(value.CompatibilityKey, assignment.ExecutionMaterialDigest, StringComparison.Ordinal)))
            throw new RuntimeExecutionMaterialException("flow_checkpoint_incompatible",
                "The Flow cannot suspend without a compatible checkpoint persisted by this assignment.");
        var existing = (await flowRuns.ListInputRequestsExactAsync(stored.Value.ExecutionScopeRef, stored.Value.Id,
            null, cancellationToken)).FirstOrDefault(value => string.Equals(
                value.Value.RuntimeRequestId, runtimeRequestId, StringComparison.Ordinal));
        var request = existing?.Value ?? new InputRequest
        {
            ScopeRef = stored.Value.ExecutionScopeRef,
            Id = $"input-{Guid.NewGuid():N}",
            RunId = stored.Value.Id,
            RuntimeRequestId = runtimeRequestId,
            Prompt = RequiredString(payload, "prompt"),
            Type = Enum.TryParse<InputRequestType>(StringProperty(payload, "type"), true, out var type)
                ? type : InputRequestType.Text,
            Options = Property(payload, "options") is { ValueKind: JsonValueKind.Array } options
                ? options.EnumerateArray().Select(value => value.GetString()!).ToArray() : [],
            Source = StringProperty(payload, "source"),
            CreatedAt = occurredAt,
            ExpiresAt = occurredAt + flowOptions.Value.InputRequestTimeout
        };
        if (existing is null) await flowRuns.CreateInputRequestAsync(request, cancellationToken);
        var updated = stored.Value with
        {
            Status = FlowRunStatus.WaitingForInput,
            RuntimeState = new(runtimeType, stateId, occurredAt),
            ExecutionLeaseId = null,
            ExecutionLeaseExpiresAt = null
        };
        await UpdateFlowAsync(stored, updated, FlowRunEventType.InputRequested, request.Source,
            JsonSerializer.SerializeToElement(new { request.Id, request.Prompt, request.Type, request.ExpiresAt }),
            occurredAt, cancellationToken);
        if (inputRequestSink is not null)
            await inputRequestSink.PublishRequestedAsync(updated, request, cancellationToken);
    }

    private async Task CompleteChildAsync(StoredFlowRun stored, JsonElement? payload, DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        if (stored.Value.RootFlowRunId is null || stored.Value.Status.IsTerminal()) return;
        var failure = RuntimeAssignmentExecutionEvent.ChildFailure(StringProperty(payload, "status"));
        var timedOut = failure == RuntimeChildFlowFailure.TimedOut;
        var cancelled = failure == RuntimeChildFlowFailure.Cancelled;
        var failed = failure is not null;
        var origin = failed ? await ResolveFailureOriginAsync(stored.Value, null, payload, cancellationToken) : null;
        var updated = stored.Value with
        {
            Status = cancelled ? FlowRunStatus.Cancelled : timedOut ? FlowRunStatus.TimedOut
                : failed ? FlowRunStatus.Failed : FlowRunStatus.Succeeded,
            Output = Property(payload, "output"),
            OutputName = StringProperty(payload, "outputName"),
            OutputOutcome = ParseOutcome(payload),
            Error = failed ? new FlowRunError(StringProperty(payload, "errorCode") ?? "child_flow_failed",
                StringProperty(payload, "error") ?? "The child Flow failed.",
                StringProperty(payload, "errorDetails"))
            { Origin = origin } : null,
            CompletedAt = occurredAt,
            ExecutionLeaseId = null,
            ExecutionLeaseExpiresAt = null,
            Steps = stored.Value.Steps.Select(step => step.Status == FlowStepRunStatus.NotStarted
                ? step with { Status = FlowStepRunStatus.Skipped, CompletedAt = occurredAt }
                : step.Status == FlowStepRunStatus.Running && failed
                    ? step with { Status = cancelled ? FlowStepRunStatus.Cancelled : FlowStepRunStatus.Failed, CompletedAt = occurredAt }
                    : step).ToArray()
        };
        await UpdateFlowAsync(stored, updated, cancelled ? FlowRunEventType.FlowRunCancelled : timedOut ? FlowRunEventType.FlowRunTimedOut
                : failed ? FlowRunEventType.FlowRunFailed : FlowRunEventType.FlowRunCompleted,
            null, payload, occurredAt, cancellationToken);
    }

    private async Task<FlowFailureOrigin?> ResolveFailureOriginAsync(FlowRun current, string? stepName, JsonElement? payload, CancellationToken token)
    {
        var proposed = Property(payload, "errorOrigin")?.Deserialize<FlowFailureOrigin>(ContractJson);
        if (proposed is not null)
        {
            if (proposed.RunId == current.Id && (proposed.StepName == stepName
                || current.Steps.Any(step => step.StepName == proposed.StepName && step.Error is not null)))
                return proposed with { UnitKey = current.ProcessOrigin?.UnitKey };
            // Only a proven descendant with an already-projected failure may originate this failure.
            var source = await flowRuns.GetRunExactAsync(current.ExecutionScopeRef, proposed.RunId, token);
            if (source?.Value.Scope == current.Scope && source.Value.RootFlowRunId == (current.RootFlowRunId ?? current.Id)
                && source.Value.Steps.SingleOrDefault(step => step.StepName == proposed.StepName)?.Error is { } sourceError)
            {
                var candidate = source.Value;
                for (var depth = 0; depth <= flowOptions.Value.MaximumNestingDepth && candidate.ParentFlowRunId is { } parentId; depth++)
                {
                    if (parentId == current.Id)
                        return sourceError.Origin ?? new(source.Value.Id, proposed.StepName, source.Value.ProcessOrigin?.UnitKey);
                    var parent = await flowRuns.GetRunExactAsync(current.ExecutionScopeRef, parentId, token);
                    if (parent?.Value.Scope != current.Scope) break;
                    candidate = parent.Value;
                }
            }
        }
        var failed = current.Steps.LastOrDefault(step => step.Error is not null);
        var sourceStep = stepName ?? failed?.StepName ?? current.Steps.LastOrDefault(step => step.Status == FlowStepRunStatus.Running)?.StepName;
        return failed?.Error?.Origin ?? (sourceStep is null ? null : new(current.Id, sourceStep, current.ProcessOrigin?.UnitKey));
    }

    private async Task MutateStepAsync(StoredFlowRun stored, string stepName,
        Func<FlowStepRun, FlowStepRun> mutate, FlowRunEventType eventType, JsonElement? payload,
        DateTimeOffset occurredAt, Guid stepExecutionId, CancellationToken cancellationToken)
    {
        var updated = stored.Value with
        {
            Steps = stored.Value.Steps.Select(value => value.StepName == stepName ? mutate(value) : value).ToArray()
        };
        await UpdateFlowAsync(stored, updated, eventType, stepName, payload, occurredAt, cancellationToken, stepExecutionId);
    }

    private async Task UpdateFlowAsync(StoredFlowRun stored, FlowRun updated, FlowRunEventType eventType,
        string? stepId, JsonElement? payload, DateTimeOffset occurredAt, CancellationToken cancellationToken,
        Guid? stepExecutionId = null)
    {
        if (updated.Status.IsTerminal())
            updated = updated with
            {
                TokenUsage = await tokenUsageConsolidator.FinalizeAsync(updated, cancellationToken)
            };
        await flowRuns.UpdateRunAsync(updated, stored.ETag, cancellationToken);
        await AppendFlowEventAsync(updated, eventType, stepId, payload, occurredAt, cancellationToken, stepExecutionId);
    }

    private async Task AppendFlowEventAsync(FlowRun run, FlowRunEventType type, string? stepId,
        JsonElement? payload, DateTimeOffset occurredAt, CancellationToken cancellationToken, Guid? stepExecutionId = null)
    {
        var appended = await flowRuns.AppendRunEventAsync(new FlowRunEvent(run.ExecutionScopeRef, run.Id, 0,
            type, stepId, payload?.Clone(), occurredAt)
        { StepExecutionId = stepExecutionId }, cancellationToken);
        await flowEvents.PublishAsync(appended, cancellationToken);
    }

    private static JsonElement? TerminalPayload(RuntimeWorkerAssignment assignment, string runId) =>
        assignment.ExecutionEvents.LastOrDefault(value => value.Kind == "RunCompleted"
            && string.Equals(value.RunId, runId, StringComparison.Ordinal))?.Payload;

    private static string SafeAssignmentFailureMessage(string errorCode, string? errorMessage) =>
        (errorCode is "required_tool_not_called" or "required_tool_call_failed" or "agent_model_profile_unavailable" || errorCode.StartsWith("data_contract_", StringComparison.Ordinal)
            || errorCode.StartsWith("flow_input_", StringComparison.Ordinal) || errorCode.StartsWith("flow_composition_", StringComparison.Ordinal))
            && !string.IsNullOrWhiteSpace(errorMessage)
            ? errorMessage
            : "The Runtime Worker could not complete the Flow Run.";

    private static JsonElement? Property(JsonElement? payload, string name)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } value) return null;
        if (value.TryGetProperty(name, out var property)) return property.Clone();
        foreach (var candidate in value.EnumerateObject())
            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
                return candidate.Value.Clone();
        return null;
    }

    private static string? StringProperty(JsonElement? payload, string name) =>
        Property(payload, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long? LongProperty(JsonElement? payload, string name) =>
        Property(payload, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;

    private static int? IntProperty(JsonElement? payload, string name) =>
        Property(payload, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static IReadOnlyList<string> StringArrayProperty(JsonElement? payload, string name) =>
        Property(payload, name) is { ValueKind: JsonValueKind.Array } value
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).ToArray()
            : [];

    private static IReadOnlyList<string> Merge(IReadOnlyList<string> current, IReadOnlyList<string> added) =>
        current.Concat(added).Distinct(StringComparer.Ordinal).ToArray();

    private static IReadOnlyList<FlowStepArtifactReference> ParseArtifacts(JsonElement? payload)
    {
        if (Property(payload, "artifacts") is not { ValueKind: JsonValueKind.Array } artifacts) return [];
        var result = new List<FlowStepArtifactReference>();
        foreach (var artifact in artifacts.EnumerateArray())
        {
            var artifactId = StringProperty(artifact, "artifactId");
            var fileName = StringProperty(artifact, "fileName");
            var mediaType = StringProperty(artifact, "mediaType");
            if (string.IsNullOrWhiteSpace(artifactId)
                || string.IsNullOrWhiteSpace(fileName)
                || string.IsNullOrWhiteSpace(mediaType))
                continue;
            result.Add(new(
                artifactId,
                fileName,
                mediaType,
                StringProperty(artifact, "kind") ?? "staged",
                StringProperty(artifact, "storageFlowRunId"),
                StringProperty(artifact, "localArtifactId")));
        }
        return result;
    }

    private static bool IsFailed(JsonElement? payload) =>
        string.Equals(StringProperty(payload, "status"), "failed", StringComparison.OrdinalIgnoreCase)
        || string.Equals(StringProperty(payload, "outcome"), "error", StringComparison.OrdinalIgnoreCase);

    private static FlowOutputOutcome? ParseOutcome(JsonElement? payload) =>
        StringProperty(payload, "outcome")?.ToLowerInvariant() switch
        {
            "success" => FlowOutputOutcome.Success,
            "error" => FlowOutputOutcome.Error,
            _ => null
        };

    private static FlowToolRouteResolution? ParseToolRoute(JsonElement? payload)
    {
        var route = Property(payload, "toolRoute");
        var tool = Property(payload, "tool");
        if (route is not { ValueKind: JsonValueKind.Object }
            || tool is not { ValueKind: JsonValueKind.Object }
            || GuidProperty(tool, "toolUid") is not { } toolUid
            || LongProperty(tool, "toolGeneration") is not { } generation)
            return null;
        return new(
            RequiredString(route, "toolSetName"),
            ResourceNamespace.Parse(RequiredString(route, "toolSetNamespace")),
            RequiredString(route, "toolSetVersion"),
            RequiredString(route, "capability"),
            RequiredString(route, "route"),
            RequiredString(tool, "toolName"),
            ResourceNamespace.Parse(RequiredString(tool, "toolNamespace")),
            toolUid,
            generation,
            RequiredString(tool, "providerName"),
            ResourceNamespace.Parse(RequiredString(tool, "providerNamespace")));
    }

    private static string? ParseToolIdentity(JsonElement? payload) =>
        Property(payload, "tool") is { ValueKind: JsonValueKind.Object } tool
            ? CatalogId(StringProperty(tool, "toolNamespace"), StringProperty(tool, "toolName")) : null;

    private static string? ParseProviderIdentity(JsonElement? payload) =>
        StringProperty(payload, "provider") is { Length: > 0 } provider ? provider
        : Property(payload, "tool") is { ValueKind: JsonValueKind.Object } tool
            ? CatalogId(StringProperty(tool, "providerNamespace"), StringProperty(tool, "providerName")) : null;

    private static string? CatalogId(string? @namespace, string? name) => string.IsNullOrWhiteSpace(name) ? null
        : string.IsNullOrWhiteSpace(@namespace) || string.Equals(@namespace, ResourceNamespace.Default.Value, StringComparison.Ordinal)
            ? name : $"{@namespace}/{name}";

    private static Guid? GuidProperty(JsonElement? payload, string name) =>
        Property(payload, name) is { ValueKind: JsonValueKind.String } value
            && Guid.TryParse(value.GetString(), out var id) ? id : null;

    private static string RequiredString(JsonElement? payload, string name) =>
        StringProperty(payload, name) is { Length: > 0 } value ? value
        : throw new RuntimeExecutionMaterialException("flow_input_request_invalid",
            $"The Worker input request is missing '{name}'.");
}
