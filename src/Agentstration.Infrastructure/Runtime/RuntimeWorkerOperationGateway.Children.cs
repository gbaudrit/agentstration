using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeWorkerOperationGateway
{
    private async Task ValidateChildInputAsync(RuntimeWorkerAssignment assignment, FlowStepDefinition step,
        FlowExecutionContext context, RuntimeFlowChildAdmission admission, CancellationToken token)
    {
        JsonElement expected;
        switch (step)
        {
            case FlowCallStepDefinition when admission is { Purpose: "flowCall", Iteration: null }:
            case RepeatFlowStepDefinition when admission is { Purpose: "repeat", Iteration: 1 }:
                expected = await FlowTransformEvaluator.ChildInputAsync(step, context, token);
                break;
            case RepeatFlowStepDefinition repeat when admission is { Purpose: "repeat", Iteration: > 1 }
                && admission.Iteration <= repeat.MaximumIterations:
                // Read just the preceding iteration here. Completion checks the full ordered chain.
                var (parent, attempt) = await ParentAsync(assignment, context.Execution!.FlowRunId, step.Name, token);
                var previous = await ReadChildAsync(assignment, parent, step.Name, repeat.Flow, attempt,
                    admission.Iteration - 1, token);
                if (previous.Status != FlowRunStatus.Succeeded) throw Incomplete();
                var outputs = new Dictionary<string, JsonElement?>(context.StepOutputs, StringComparer.Ordinal);
                expected = await NextInputAsync(repeat, context, outputs, previous.Output, token) ?? throw Incomplete();
                break;
            default:
                throw Incomplete();
        }
        if (!JsonElement.DeepEquals(expected, admission.Input)) throw Incomplete();
    }

    private async Task<string> VerifyChildrenAsync(RuntimeWorkerAssignment assignment, FlowStepDefinition step,
        FlowExecutionContext context, Dictionary<string, JsonElement?> outputs, RuntimeAssignmentExecutionEvent completion,
        JsonElement payload, bool failed, JsonElement? result, CancellationToken token)
    {
        var repeat = step as RepeatFlowStepDefinition;
        var target = repeat?.Flow ?? ((FlowCallStepDefinition)step).Flow;
        var (parent, attempt) = await ParentAsync(assignment, completion.RunId, step.Name, token);
        var storage = ReadString(payload, "artifactStorageFlowRunId");
        var ids = payload.TryGetProperty("childFlowRunIds", out var children) && children.ValueKind == JsonValueKind.Array
            ? children.EnumerateArray().Select(id => id.ValueKind == JsonValueKind.String ? id.GetString() : throw Incomplete())
                .Where(id => id != storage).ToArray()
            : [];
        JsonElement input;
        try { input = await FlowTransformEvaluator.ChildInputAsync(step, context, token); }
        catch (DataContractException error)
        {
            if (ids.Length != 0) throw Incomplete();
            VerifyMappingFailure(error, payload, failed, result);
            return "failed";
        }

        var count = 1;
        if (repeat is not null && (!payload.TryGetProperty("repeatIteration", out var number)
            || number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out count)
            || count < 1 || count > repeat.MaximumIterations)) throw Incomplete();
        if (ids.Length > count || ids.Length < count - 1 || !failed && ids.Length != count) throw Incomplete();

        for (var index = 1; index <= count; index++)
        {
            int? iteration = repeat is null ? null : index;
            if (index > ids.Length)
            {
                // A rejected admission has no child. Only a scoped server receipt
                // for this exact input can justify taking the failure transition.
                if (assignment.ChildFlowRunIds.Contains(FlowRunService.ChildFlowRunId(parent, step.Name, attempt, iteration)))
                    throw Incomplete();
                await VerifyOperationAsync(assignment, completion, repeat is null ? "flowCall" : "repeat",
                    iteration, input, result, ReadString(payload, "errorCode") ?? throw Incomplete(), token);
                return "failed";
            }
            var child = await ReadChildAsync(assignment, parent, step.Name, target, attempt, iteration, token);
            var adapted = FlowRunService.AdaptChildInput(parent, child.DefinitionSnapshot, step.Name, input, flowContentOptions);
            if (ids[index - 1] != child.Id || !JsonElement.DeepEquals(child.Input, adapted)) throw Incomplete();
            var childFailed = child.Status != FlowRunStatus.Succeeded;
            if (repeat is not null && !childFailed)
            {
                JsonElement? next;
                try { next = await NextInputAsync(repeat, context, outputs, child.Output, token); }
                catch (DataContractException error) when (index == count && index < repeat.MaximumIterations)
                {
                    VerifyMappingFailure(error, payload, failed, result);
                    return "failed";
                }
                if (next is { } nextInput)
                {
                    if (index == count) throw Incomplete();
                    input = nextInput;
                    continue;
                }
            }
            if (index != count || failed != childFailed || !SameOutput(result, child.Output)) throw Incomplete();
            if (repeat is not null) return childFailed ? child.OutputName ?? "failed" : "completed";
            return child.OutputName ?? (child.Status == FlowRunStatus.TimedOut ? "timedOut" : failed ? "failed" : "completed");
        }
        throw Incomplete();
    }

    private static async Task<JsonElement?> NextInputAsync(RepeatFlowStepDefinition repeat, FlowExecutionContext context,
        Dictionary<string, JsonElement?> outputs, JsonElement? output, CancellationToken token)
    {
        var value = output ?? JsonSerializer.SerializeToElement<object?>(null);
        outputs[repeat.Name] = value;
        var current = context with { StepOutputs = outputs, TransitionOutput = value, CurrentStepOutput = value };
        var parser = new FlowExpressionParser();
        var condition = parser.Parse(repeat.Until).Expression ?? throw Incomplete();
        var until = await parser.EvaluateAsync(condition, current, token);
        if (until?.ValueKind == JsonValueKind.True) return null;
        if (until?.ValueKind != JsonValueKind.False) throw Incomplete();
        return repeat.NextInputMapping is { } mapping
            ? await FlowTransformEvaluator.ResolveJsonAsync(mapping, current, token) : value;
    }

    private async Task<(FlowRun Parent, int Attempt)> ParentAsync(RuntimeWorkerAssignment assignment,
        string runId, string stepName, CancellationToken token)
    {
        var parent = (await flowRunRepository.GetRunExactAsync(assignment.ExecutionScopeRef, runId, token))?.Value
            ?? throw Incomplete();
        var step = parent.Steps.SingleOrDefault(value => value.StepName == stepName) ?? throw Incomplete();
        return (parent, Math.Max(1, step.Attempt));
    }

    private async Task<FlowRun> ReadChildAsync(RuntimeWorkerAssignment assignment, FlowRun parent, string name,
        FlowCallReference target, int attempt, int? iteration, CancellationToken token)
    {
        var id = FlowRunService.ChildFlowRunId(parent, name, attempt, iteration);
        if (!assignment.ChildFlowRunIds.Contains(id)) throw Incomplete();
        var child = (await flowRunRepository.GetRunExactAsync(assignment.ExecutionScopeRef, id, token))?.Value
            ?? throw Incomplete();
        if (!FlowRunRelationships.IsAttachedChild(parent, name, child)
            || child.FlowId != target.Resolve(parent.FlowId.Namespace)
            || target.VersionStrategy == FlowCallVersionStrategy.Exact && child.FlowVersion != target.Version
            || !child.Status.IsTerminal()) throw Incomplete();
        return child;
    }
}
