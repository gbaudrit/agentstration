using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Infrastructure.Runtime;

internal sealed class FlowRunReferencePresentation(RuntimeReferenceDelivery delivery,
    RuntimeReferenceRegistry registry, IFlowRunExecutionScope executionScopes,
    RuntimeOutputPipeline? outputPipeline = null, IFlowRepository? runs = null) : IFlowRunOutputPresentation
{
    public IReadOnlyList<string>? FullResponseProcessorIds => outputPipeline?.Plan(RuntimeAssignmentTargetKind.FlowRun);

    public async Task<FlowRun> PresentAsync(FlowRun run, FlowRunScope reader, CancellationToken cancellationToken)
    {
        var output = await RenderAsync(run, reader, run.Output, cancellationToken);
        var steps = run.Steps.ToArray();
        for (var index = 0; index < steps.Length; index++)
        {
            var step = steps[index];
            steps[index] = step with { Output = await RenderAsync(run, reader, step.Output, cancellationToken) };
        }
        return run with { Output = output, Steps = steps };
    }

    private async Task<JsonElement?> RenderAsync(FlowRun run, FlowRunScope reader, JsonElement? value, CancellationToken ct)
    {
        if (value is not { } payload) return null;
        var root = run.RootFlowRunId ?? run.Id;
        ValueTask AuthorizeAsync(CancellationToken token) => AuthorizeReferenceReadAsync(run, root, reader, token);
        return RuntimeFlowReferenceOutputContracts.HasOutputContract(run)
            ? await delivery.RenderContractAsync(payload, run.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun,
                root, run.Scope.PrincipalId, reader.PrincipalId, AuthorizeAsync, ct)
            : await delivery.RenderJsonAsync(payload, run.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun,
                root, run.Scope.PrincipalId, reader.PrincipalId, AuthorizeAsync, ct);
    }

    public async Task<IReadOnlyList<FlowRunEvent>> PresentEventsAsync(FlowRun run, FlowRunScope reader,
        IReadOnlyList<FlowRunEvent> events, long afterSequence, CancellationToken cancellationToken)
    {
        var root = run.RootFlowRunId ?? run.Id;
        var fullResponse = RuntimeFlowReferenceOutputContracts.RequiresBuffering(run);
        var active = new Dictionary<(Guid? Step, Guid Attempt), RuntimeReferenceOutputReader>();
        var output = new List<FlowRunEvent>();
        foreach (var item in events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var presented = item;
            if (fullResponse && item.RequiresResponsePresentation && item.Type == FlowRunEventType.StepOutputDelta)
            {
                presented = item with { Payload = null };
            }
            else if (fullResponse && item.Type == FlowRunEventType.FlowRunCompleted && item.Payload is { } final
                && item.Sequence > afterSequence)
            {
                presented = item with
                {
                    Payload = await RenderAsync(run, reader, final, cancellationToken)
                };
            }
            else if (item.ResponseTurnAttemptId is { } attempt)
            {
                var key = (item.StepExecutionId, attempt);
                if (item.Type == FlowRunEventType.StepOutputDelta)
                {
                    if (item.Payload is { ValueKind: JsonValueKind.Object } payload
                        && payload.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                    {
                        if (!active.TryGetValue(key, out var stream))
                        {
                            stream = delivery.Open(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun, root,
                                run.Scope.PrincipalId, reader.PrincipalId, token => AuthorizeReferenceReadAsync(run, root, reader, token));
                            active.Add(key, stream);
                        }
                        var text = await stream.ReadAsync(content.GetString()!, final: false, cancellationToken);
                        presented = item with { Payload = JsonSerializer.SerializeToElement(new { content = text }) };
                    }
                    else
                    {
                        presented = item with { Payload = null };
                    }
                }
                else if (item.Type == FlowRunEventType.ParticipantTurnCompleted && active.Remove(key, out var stream))
                {
                    var tail = await stream.ReadAsync("", final: true, cancellationToken);
                    if (tail.Length > 0) presented = item with { ResponseTail = tail };
                }
            }

            if (item.Sequence > afterSequence) output.Add(presented);
        }

        return output;
    }

    private async ValueTask AuthorizeReferenceReadAsync(FlowRun run, string root, FlowRunScope reader, CancellationToken token)
    {
        await executionScopes.ValidateReadAsync(reader, token);
        if (run.Status == FlowRunStatus.Cancelled)
            throw new RuntimeGovernedOperationException("reference_unavailable", "The reference is unavailable.");
        if (runs is null) return;
        var current = await runs.GetRunExactAsync(run.ExecutionScopeRef, root, token);
        if (current?.Value is not { } target || target.Status == FlowRunStatus.Cancelled || target.Scope.PrincipalId != reader.PrincipalId)
            throw new RuntimeGovernedOperationException("reference_unavailable", "The reference is unavailable.");
    }

    public Task DeleteAsync(FlowRun run, CancellationToken cancellationToken) =>
        run.RootFlowRunId is null || string.Equals(run.RootFlowRunId, run.Id, StringComparison.Ordinal)
            ? registry.DeleteAsync(run.ExecutionScopeRef, run.Id, cancellationToken)
            : Task.CompletedTask;
}
