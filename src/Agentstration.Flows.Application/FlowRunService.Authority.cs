using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;

namespace Agentstration.Flows.Application;

public sealed partial class FlowRunService
{
    private async Task ValidateCoordinatedParentAsync(EnsureRootFlowRunCommand command, CancellationToken token)
    {
        if (command.CausalParentStepName is not { } stepName) return;
        var parent = command.ParentFlowRunId is { } parentId
            ? await repository.GetRunExactAsync(command.Scope.ScopeRef, parentId, token) : null;
        if (parent?.Value.AuthorityCoordinated != true || !SameCoordinationScope(parent.Value.Scope, command.Scope)
            || parent.Value.CorrelationId != command.CorrelationId || parent.Value.Status != FlowRunStatus.Running
            || !parent.Value.Steps.Any(step => step.StepName == stepName && step.Status == FlowStepRunStatus.Running))
            throw new FlowValidationException("flow_authority_parent_invalid", "The originating authority Flow and step must be active in the same execution context.");
    }

    private async Task AttachCoordinatedChildAsync(EnsureRootFlowRunCommand command, CancellationToken token)
    {
        if (command.CausalParentStepName is not { } stepName || command.ParentFlowRunId is not { } parentId) return;
        var parent = await repository.GetRunExactAsync(command.Scope.ScopeRef, parentId, token);
        if (parent?.Value.Steps.Any(step => step.StepName == stepName && step.ChildFlowRunIds.Contains(command.RunId)) == true) return;
        await ValidateCoordinatedParentAsync(command, token);
        await AttachChildAsync(command.Scope.ScopeRef, parentId, stepName, command.RunId, false, token);
        await EmitAsync(command.Scope.ScopeRef, parentId, FlowRunEventType.ChildFlowRunCreated, stepName,
            JsonSerializer.SerializeToElement(new { childFlowRunId = command.RunId, flowId = command.FlowId.Value, flowNamespace = command.FlowId.Namespace.Value, flowVersion = command.Version }), token);
    }

    private static bool SameCoordinationScope(FlowRunScope left, FlowRunScope right) =>
        left.Exact == right.Exact && left.AccessScopeRef == right.AccessScopeRef;

    public async Task ReportAuthorityStepAsync(string runId, FlowRunScope scope, string? stepName,
        FlowStepRunStatus status, FlowRunError? error, FlowOperationProgress? progress, JsonElement? output,
        CancellationToken token)
    {
        for (var retry = 0; ; retry++)
        {
            var stored = await repository.GetRunExactAsync(scope.ScopeRef, runId, token) ?? throw new FlowRunNotFoundException(runId);
            var run = stored.Value;
            if (!run.AuthorityCoordinated || run.Scope != scope)
                throw new FlowValidationException("flow_authority_coordinator_required", "The execution does not belong to this authority.");
            if (run.Status.IsTerminal())
            {
                if (run.TokenUsage.State == FlowRunTokenUsageState.Final) return;
                var usage = await tokenUsageConsolidator.FinalizeAsync(run, token);
                if (usage == run.TokenUsage) return;
                try { await repository.UpdateRunAsync(run with { TokenUsage = usage }, stored.ETag, token); }
                catch (FlowConcurrencyException) when (retry < 20) { continue; }
                return;
            }
            var graph = run.DefinitionSnapshot.Graph!;
            var step = stepName is null
                ? run.Steps.First(value => value.StepName != graph.EntryStep && value.Status != FlowStepRunStatus.Succeeded)
                : run.Steps.Single(value => value.StepName == stepName);
            var activeStepName = step.StepName;
            if (step.Status == FlowStepRunStatus.Succeeded || step.Status == status && progress is null) return;
            var previous = graph.Transitions.Single(edge => edge.ToStep == activeStepName).FromStep;
            if (previous != graph.EntryStep && !run.Steps.Any(value => value.StepName == previous && value.Status == FlowStepRunStatus.Succeeded))
                throw new FlowValidationException("flow_authority_step_order", "The previous orchestration step must complete first.");
            var now = timeProvider.GetUtcNow();
            var next = graph.Transitions.Single(edge => edge.FromStep == activeStepName);
            var terminal = graph.Steps.Any(value => value.Name == next.ToStep && value is OutputFlowStepDefinition);
            var failed = status == FlowStepRunStatus.Failed;
            var completed = status == FlowStepRunStatus.Succeeded && terminal;
            var updated = run with
            {
                StartedAt = run.StartedAt ?? now,
                Status = failed ? FlowRunStatus.Failed : completed ? FlowRunStatus.Succeeded : FlowRunStatus.Running,
                CompletedAt = failed || completed ? now : null,
                Error = error,
                Output = completed ? output : null,
                OutputName = completed ? next.ToStep : null,
                OutputOutcome = completed ? FlowOutputOutcome.Success : failed ? FlowOutputOutcome.Error : null,
                Steps = run.Steps.Select(value => value.StepName == activeStepName
                    ? value with
                    {
                        Status = status,
                        StartedAt = value.StartedAt ?? now,
                        CompletedAt = status == FlowStepRunStatus.Running ? null : now,
                        Attempt = 1,
                        SelectedTransition = status == FlowStepRunStatus.Succeeded ? next.Id : null,
                        OperationProgress = progress ?? value.OperationProgress,
                        Error = error,
                        Output = output
                    }
                    : value.StepName == graph.EntryStep && value.Status == FlowStepRunStatus.NotStarted
                        ? value with
                        {
                            Status = FlowStepRunStatus.Succeeded,
                            StartedAt = now,
                            CompletedAt = now,
                            SelectedTransition = graph.Transitions.Single(edge => edge.FromStep == graph.EntryStep).Id
                        }
                        : completed && value.StepName == next.ToStep
                            ? value with { Status = FlowStepRunStatus.Succeeded, StartedAt = now, CompletedAt = now, Output = output }
                            : failed && value.Status == FlowStepRunStatus.NotStarted
                                ? value with { Status = FlowStepRunStatus.Skipped, CompletedAt = now } : value).ToArray()
            };
            if (updated.Status.IsTerminal())
                updated = updated with { TokenUsage = await tokenUsageConsolidator.FinalizeAsync(updated, token) };
            try { await repository.UpdateRunAsync(updated, stored.ETag, token); }
            catch (FlowConcurrencyException) when (retry < 20) { continue; }
            if (run.StartedAt is null)
                await EmitAsync(scope.ScopeRef, runId, FlowRunEventType.FlowRunStarted, null, null, token);
            var eventType = status switch
            {
                FlowStepRunStatus.Running when progress is not null => FlowRunEventType.StepProgressChanged,
                FlowStepRunStatus.Running => FlowRunEventType.StepRunStarted,
                FlowStepRunStatus.Failed => FlowRunEventType.StepRunFailed,
                _ => FlowRunEventType.StepRunCompleted
            };
            var payload = eventType == FlowRunEventType.StepProgressChanged ? JsonSerializer.SerializeToElement(progress)
                : error is not null ? JsonSerializer.SerializeToElement(error) : output;
            await EmitAsync(scope.ScopeRef, runId, eventType, activeStepName, payload, token);
            if (failed || completed)
                await EmitAsync(scope.ScopeRef, runId, failed ? FlowRunEventType.FlowRunFailed : FlowRunEventType.FlowRunCompleted, null, payload, token);
            return;
        }
    }
}
