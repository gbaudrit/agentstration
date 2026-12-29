using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Infrastructure.Runtime;

internal sealed class FlowRunReferencePresentation(RuntimeReferenceDelivery delivery,
    RuntimeReferenceRegistry registry, IFlowRunExecutionScope executionScopes) : IFlowRunOutputPresentation
{
    public async Task<FlowRun> PresentAsync(FlowRun run, FlowRunScope reader, CancellationToken cancellationToken)
    {
        var root = run.RootFlowRunId ?? run.Id;
        var output = await RenderAsync(run.Output);
        var steps = run.Steps.ToArray();
        for (var index = 0; index < steps.Length; index++)
        {
            var step = steps[index];
            steps[index] = step with { Output = await RenderAsync(step.Output) };
        }
        return run with { Output = output, Steps = steps };

        async Task<JsonElement?> RenderAsync(JsonElement? value)
        {
            if (value is not { } payload) return null;
            return await delivery.RenderJsonAsync(payload, run.ExecutionScopeRef, RuntimeAssignmentTargetKind.FlowRun,
                root, run.Scope.PrincipalId, reader.PrincipalId,
                token => executionScopes.ValidateReadAsync(reader, token), cancellationToken);
        }
    }

    public Task DeleteAsync(FlowRun run, CancellationToken cancellationToken) =>
        run.RootFlowRunId is null || string.Equals(run.RootFlowRunId, run.Id, StringComparison.Ordinal)
            ? registry.DeleteAsync(run.ExecutionScopeRef, run.Id, cancellationToken)
            : Task.CompletedTask;
}
