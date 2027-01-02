using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed class RuntimeRunStateManager
{
    private readonly IRuntimeRunStore runs;
    private readonly TimeProvider timeProvider;
    private readonly ToolExecutionCaptureOptions captureOptions;

    public RuntimeRunStateManager(IRuntimeRunStore runs, TimeProvider timeProvider)
        : this(runs, timeProvider, new ToolExecutionCaptureOptions()) { }

    public RuntimeRunStateManager(
        IRuntimeRunStore runs,
        TimeProvider timeProvider,
        ToolExecutionCaptureOptions captureOptions)
    {
        this.runs = runs;
        this.timeProvider = timeProvider;
        this.captureOptions = captureOptions;
    }

    public Task CompleteFailureAsync(WorkspaceId workspaceId, string runId, RuntimeRunState state, string error, CancellationToken cancellationToken) =>
        CompleteFailureAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, state, error, cancellationToken);

    public async Task CompleteFailureAsync(ResourceScopeRef scopeRef, string runId, RuntimeRunState state, string error, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var current = await RequiredAsync(scopeRef, runId, cancellationToken);
            if (current.Value.Status.State.IsTerminal()) return;
            try
            {
                await TransitionAsync(current, state, null, error, cancellationToken);
                await AppendEventAsync(scopeRef, runId, RuntimeRunEventKind.Error, error, state: state, cancellationToken: cancellationToken);
                await AppendEventAsync(scopeRef, runId, RuntimeRunEventKind.RunCompleted, error, state: state, cancellationToken: cancellationToken);
                return;
            }
            catch (RuntimeRunConcurrencyException) when (attempt < 2)
            {
                // A concurrent cancellation or completion may already have made the run terminal.
            }
        }
    }

    public Task<StoredRuntimeRun> TransitionAsync(
        StoredRuntimeRun stored,
        RuntimeRunState state,
        string? response,
        string? error,
        CancellationToken cancellationToken,
        string? modelProvider = null,
        string? resolvedModel = null,
        ModelExecutionOptions? effectiveOptions = null)
    {
        var now = timeProvider.GetUtcNow();
        var status = stored.Value.Status with
        {
            State = state,
            StartedAt = state == RuntimeRunState.Running ? stored.Value.Status.StartedAt ?? now : stored.Value.Status.StartedAt,
            CompletedAt = state.IsTerminal() ? now : null,
            Response = response ?? stored.Value.Status.Response,
            Error = error,
            ModelProvider = modelProvider ?? stored.Value.Status.ModelProvider,
            ResolvedModel = resolvedModel ?? stored.Value.Status.ResolvedModel,
            EffectiveTemperature = effectiveOptions?.Temperature ?? stored.Value.Status.EffectiveTemperature,
            EffectiveMaxOutputTokens = effectiveOptions?.MaxOutputTokens ?? stored.Value.Status.EffectiveMaxOutputTokens
        };
        return runs.UpdateAsync(stored.Value with { Status = status }, stored.ETag, cancellationToken);
    }

    public Task TraceStepAsync(WorkspaceId workspaceId, string runId, string step, CancellationToken cancellationToken) =>
        TraceStepAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, step, cancellationToken);

    public async Task TraceStepAsync(ResourceScopeRef scopeRef, string runId, string step, CancellationToken cancellationToken)
    {
        await AppendEventAsync(scopeRef, runId, RuntimeRunEventKind.StepStarted, step, step, cancellationToken: cancellationToken);
        await AppendEventAsync(scopeRef, runId, RuntimeRunEventKind.StepCompleted, step, step, cancellationToken: cancellationToken);
    }

    public Task<RuntimeRunEvent> AppendEventAsync(
        WorkspaceId workspaceId,
        string runId,
        RuntimeRunEventKind kind,
        string? message = null,
        string? step = null,
        string? content = null,
        RuntimeRunState? state = null,
        RuntimeToolCall? toolCall = null,
        CancellationToken cancellationToken = default) =>
        AppendEventAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, kind, message, step, content, state, toolCall, cancellationToken);

    public Task<RuntimeRunEvent> AppendEventAsync(
        ResourceScopeRef scopeRef,
        string runId,
        RuntimeRunEventKind kind,
        string? message = null,
        string? step = null,
        string? content = null,
        RuntimeRunState? state = null,
        RuntimeToolCall? toolCall = null,
        CancellationToken cancellationToken = default) =>
        runs.AppendEventAsync(new RuntimeRunEvent
        {
            ScopeRef = scopeRef,
            EventId = Guid.NewGuid(),
            RunId = runId,
            Kind = kind,
            Timestamp = timeProvider.GetUtcNow(),
            Message = message,
            Step = step,
            Content = content,
            State = state,
            ToolCall = toolCall
        }, cancellationToken);

    public async Task<RuntimeToolCall> ProjectToolCallAsync(
        WorkspaceId workspaceId,
        string runId,
        ToolExecutionLifecycleEvent executionEvent,
        CancellationToken cancellationToken) =>
        await ProjectToolCallAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, executionEvent, cancellationToken);

    public async Task<RuntimeToolCall> ProjectToolCallAsync(
        ResourceScopeRef scopeRef,
        string runId,
        ToolExecutionLifecycleEvent executionEvent,
        CancellationToken cancellationToken)
    {
        for (var retry = 0; ; retry++)
        {
            var current = await RequiredAsync(scopeRef, runId, cancellationToken);
            var existing = current.Value.Status.ToolCalls.FirstOrDefault(call =>
                string.Equals(call.Id, executionEvent.Context.ToolCallId, StringComparison.Ordinal));
            var projected = Project(existing, executionEvent);
            var calls = current.Value.Status.ToolCalls
                .Where(call => !string.Equals(call.Id, projected.Id, StringComparison.Ordinal))
                .Append(projected)
                .ToArray();
            try
            {
                // A competing append must roll back the attempt counter as well as the event.
                await runs.UpdateWithEventAsync(
                    current.Value with { Status = current.Value.Status with { ToolCalls = calls } },
                    current.ETag,
                    new RuntimeRunEvent
                    {
                        ScopeRef = scopeRef,
                        RunId = runId,
                        EventId = Guid.NewGuid(),
                        Kind = EventKind(executionEvent),
                        Timestamp = timeProvider.GetUtcNow(),
                        Message = EventMessage(executionEvent),
                        State = projected.State,
                        ToolCall = projected
                    },
                    cancellationToken);
                return projected;
            }
            catch (RuntimeRunConcurrencyException) when (retry < 2)
            {
                // Reload and merge with the concurrent Runtime Run projection.
            }
        }
    }

    private RuntimeToolCall Project(RuntimeToolCall? current, ToolExecutionLifecycleEvent executionEvent)
    {
        var context = executionEvent.Context;
        return executionEvent switch
        {
            ToolExecutionStarted started => new RuntimeToolCall
            {
                Id = context.ToolCallId,
                ModelToolCallId = context.ModelToolCallId,
                InvocationId = context.InvocationId,
                ToolId = context.ToolId,
                Name = context.ToolName,
                State = RuntimeRunState.Running,
                Attempt = (current?.Attempt ?? 0) + 1,
                StartedAt = started.Timestamp,
                ProviderId = context.ToolProviderId,
                ExternalToolId = context.ExternalToolId,
                AgentName = context.AgentName ?? context.AgentId,
                Arguments = captureOptions.CaptureArguments(context.Arguments, context.PersistArguments),
                ModelArguments = context.ModelArguments is { } modelArguments
                    ? captureOptions.CaptureArguments(modelArguments, context.PersistArguments) : null,
                CorrelationId = context.CorrelationId
            },
            ToolExecutionGovernanceEvaluated governance => Governance(current, governance),
            ToolExecutionAcquisitionStarted acquisition when current is not null => current with
            {
                AcquisitionId = acquisition.AcquisitionId,
                AcquisitionFlowRunId = acquisition.FlowRunId
            },
            ToolExecutionCompleted completed => Terminal(
                current,
                completed.Context,
                completed.Timestamp,
                completed.Duration,
                RuntimeRunState.Succeeded,
                null) with
            {
                EstimatedResultTokens = completed.EstimatedResultTokens,
                HasResponse = completed.Response is not null
            },
            ToolExecutionFailed failed => Terminal(
                current,
                failed.Context,
                failed.Timestamp,
                failed.Duration,
                failed.Cancelled ? RuntimeRunState.Cancelled : RuntimeRunState.Failed,
                failed.ErrorMessage,
                failed.FailureKind,
                failed.ErrorCode),
            _ => throw new ArgumentOutOfRangeException(nameof(executionEvent))
        };
    }

    private RuntimeToolCall Governance(
        RuntimeToolCall? current,
        ToolExecutionGovernanceEvaluated evaluated) => new()
        {
            Id = evaluated.Context.ToolCallId,
            ModelToolCallId = evaluated.Context.ModelToolCallId,
            InvocationId = evaluated.Context.InvocationId,
            ToolId = evaluated.Context.ToolId,
            Name = evaluated.Context.ToolName,
            State = RuntimeRunState.Running,
            Attempt = Math.Max(1, current?.Attempt ?? 0),
            StartedAt = current?.StartedAt ?? evaluated.Timestamp,
            ProviderId = evaluated.Context.ToolProviderId,
            ExternalToolId = evaluated.Context.ExternalToolId,
            AgentName = evaluated.Context.AgentName ?? evaluated.Context.AgentId,
            Arguments = captureOptions.CaptureArguments(evaluated.Context.Arguments, evaluated.Context.PersistArguments),
            ModelArguments = evaluated.Context.ModelArguments is { } modelArguments
                ? captureOptions.CaptureArguments(modelArguments, evaluated.Context.PersistArguments) : null,
            CorrelationId = evaluated.Context.CorrelationId,
            Governance = evaluated.Evaluations.ToArray()
        };

    private RuntimeToolCall Terminal(
        RuntimeToolCall? current,
        ToolExecutionContext context,
        DateTimeOffset completedAt,
        TimeSpan duration,
        RuntimeRunState state,
        string? error,
        ToolExecutionFailureKind? failureKind = null,
        string? errorCode = null) => new()
        {
            Id = context.ToolCallId,
            ModelToolCallId = context.ModelToolCallId,
            InvocationId = context.InvocationId,
            ToolId = context.ToolId,
            Name = context.ToolName,
            State = state,
            Attempt = Math.Max(1, current?.Attempt ?? 0),
            StartedAt = current?.StartedAt ?? completedAt - duration,
            AgentTurnAttemptId = context.AgentTurnAttemptId,
            CompletedAt = completedAt,
            DurationMilliseconds = duration.TotalMilliseconds,
            ProviderId = context.ToolProviderId,
            ExternalToolId = context.ExternalToolId,
            AgentName = context.AgentName ?? context.AgentId,
            Arguments = captureOptions.CaptureArguments(context.Arguments, context.PersistArguments),
            ModelArguments = context.ModelArguments is { } modelArguments
                ? captureOptions.CaptureArguments(modelArguments, context.PersistArguments) : null,
            Error = error,
            FailureKind = failureKind,
            ErrorCode = errorCode,
            AcquisitionId = current?.AcquisitionId,
            AcquisitionFlowRunId = current?.AcquisitionFlowRunId,
            CorrelationId = context.CorrelationId,
            Governance = current?.Governance ?? []
        };

    private static RuntimeRunEventKind EventKind(ToolExecutionLifecycleEvent executionEvent) => executionEvent switch
    {
        ToolExecutionStarted => RuntimeRunEventKind.ToolCallStarted,
        ToolExecutionGovernanceEvaluated => RuntimeRunEventKind.ToolCallGovernanceEvaluated,
        ToolExecutionAcquisitionStarted => RuntimeRunEventKind.ToolCallAcquisitionStarted,
        ToolExecutionCompleted => RuntimeRunEventKind.ToolCallCompleted,
        ToolExecutionFailed => RuntimeRunEventKind.ToolCallFailed,
        _ => throw new ArgumentOutOfRangeException(nameof(executionEvent))
    };

    private static string EventMessage(ToolExecutionLifecycleEvent executionEvent) => executionEvent switch
    {
        ToolExecutionStarted => "Tool call started",
        ToolExecutionGovernanceEvaluated => "Tool call governance evaluated",
        ToolExecutionAcquisitionStarted => "Tool call acquisition started",
        ToolExecutionCompleted => "Tool call completed",
        ToolExecutionFailed failed when failed.Cancelled => "Tool call cancelled",
        ToolExecutionFailed failed when failed.FailureKind == ToolExecutionFailureKind.Denied => "Tool call denied",
        ToolExecutionFailed => "Tool call failed",
        _ => throw new ArgumentOutOfRangeException(nameof(executionEvent))
    };

    private async Task<StoredRuntimeRun> RequiredAsync(ResourceScopeRef scopeRef, string runId, CancellationToken cancellationToken) =>
        await runs.GetExactAsync(scopeRef, runId, cancellationToken) ?? throw new RuntimeRunNotFoundException(runId);
}
