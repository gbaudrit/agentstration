using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeWorkerOperationGateway
{
    public async Task<bool> IsWaitingForInputAsync(ResourceScopeRef scope, string runId, string stateId, CancellationToken cancellationToken)
    {
        var run = await flowRunRepository.GetRunExactAsync(scope, runId, cancellationToken);
        return run?.Value is { Status: FlowRunStatus.WaitingForInput, RuntimeState: { } state } && state.StateId == stateId;
    }

    public Task ValidateFlowCompletionPathAsync(RuntimeWorkerAssignment assignment, RuntimeRootFlowExecutionMaterial flow,
        IReadOnlyDictionary<string, RuntimeAssignmentExecutionEvent> completed, RuntimeAssignmentExecutionEvent? terminal,
        RuntimeFlowChildAdmission? admission, CancellationToken cancellationToken) =>
        ValidateFlowPathAsync(assignment, flow, completed, terminal, admission, null, cancellationToken);

    public Task ValidateGraphToolInputAsync(RuntimeWorkerAssignment assignment, RuntimeRootFlowExecutionMaterial flow, string step,
        JsonElement arguments, CancellationToken cancellationToken) =>
        ValidateFlowPathAsync(assignment, flow, assignment.CompletedFlowSteps(flow.RunId, []), null, null,
            (step, arguments), cancellationToken);

    private async Task ValidateFlowPathAsync(RuntimeWorkerAssignment assignment, RuntimeRootFlowExecutionMaterial flow,
        IReadOnlyDictionary<string, RuntimeAssignmentExecutionEvent> completed, RuntimeAssignmentExecutionEvent? terminal,
        RuntimeFlowChildAdmission? admission, (string Step, JsonElement Arguments)? tool, CancellationToken cancellationToken)
    {
        var version = flow.Definition.Deserialize<FlowVersion>(ProcessJson) ?? throw Incomplete();
        if (version.Graph is not { } graph)
        {
            if (admission is not null || tool is not null) throw Incomplete();
            // A dynamic orchestration may select a subset, but cannot attest a required
            // participant's work with an empty trace or a manager-only response.
            if (version.Definition is OrchestrationFlowDefinition
                { Pattern: GroupChatOrchestrationPattern or MagenticOrchestrationPattern } dynamicFlow
                && !dynamicFlow.Participants.Any(participant => completed.ContainsKey(participant.Id)))
                throw Incomplete();
            IEnumerable<string> expected = version.Definition switch
            {
                DirectFlowDefinition or RoutingFlowDefinition => ["Agent"],
                OrchestrationFlowDefinition { Pattern: SequentialOrchestrationPattern or ConcurrentOrchestrationPattern }
                    => flow.Agents.Select(agent => agent.ParticipantId),
                OrchestrationFlowDefinition { Pattern: HandoffOrchestrationPattern handoff } => [handoff.InitialParticipant],
                _ => []
            };
            foreach (var name in expected)
                if (!completed.ContainsKey(name)) throw Incomplete();
            return;
        }

        // Reconstruct the path from the authority's published graph. A worker cannot
        // omit a step by opening only the output or by selecting an unrelated edge.
        var steps = graph.Steps.ToDictionary(step => step.Name, StringComparer.Ordinal);
        var transitions = FlowProcessGraph.ExecutionTransitions(graph).ToLookup(edge => edge.FromStep, StringComparer.Ordinal);
        var outputs = graph.Steps.ToDictionary(step => step.Name, _ => (JsonElement?)null, StringComparer.Ordinal);
        JsonElement? previous = null;
        var parser = new FlowExpressionParser();
        var current = graph.EntryStep;
        long sequence = 0;
        while (steps.TryGetValue(current, out var step))
        {
            var context = new FlowExecutionContext(flow.Input, outputs, previous, new(flow.RunId,
                flow.RootFlowRunId ?? flow.RunId, flow.ParentFlowRunId, step.Name, flow.CorrelationId, step.DisplayName));
            if (admission?.Step == current)
            {
                await ValidateChildInputAsync(assignment, step, context, admission, cancellationToken);
                return;
            }
            if (tool is { } request && request.Step == current)
            {
                if (step is not ToolFlowStepDefinition
                    || !SameOutput(request.Arguments, await FlowTransformEvaluator.ToolArgumentsAsync(step, context, cancellationToken)))
                    throw Incomplete();
                return;
            }
            if (!completed.TryGetValue(current, out var completion) || completion.AttemptEventSequence <= sequence)
                throw Incomplete();
            sequence = completion.AttemptEventSequence;
            if (completion.Payload is not { ValueKind: JsonValueKind.Object } payload) throw Incomplete();
            if (!payload.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                throw Incomplete();
            var failed = string.Equals(status.GetString(), "failed", StringComparison.OrdinalIgnoreCase);
            if (!failed && !string.Equals(status.GetString(), "succeeded", StringComparison.OrdinalIgnoreCase)) throw Incomplete();
            if (step is OutputFlowStepDefinition output)
            {
                if (admission is not null || tool is not null || failed || output.Outcome == FlowOutputOutcome.Error) throw Incomplete();
                // The parent consumes RunCompleted.output and the named exit, not the
                // step payload. Bind both to the evaluated child output.
                if (flow.RunId != assignment.TargetRunId)
                {
                    var expected = output.OutputMapping is { } mapping
                        ? await FlowTransformEvaluator.ResolveJsonAsync(mapping, context, cancellationToken)
                        : previous ?? flow.Input;
                    if (!payload.TryGetProperty("output", out var stepOutput) || !SameOutput(stepOutput, expected)
                        || terminal?.Payload is not { ValueKind: JsonValueKind.Object } exit
                        || !exit.TryGetProperty("output", out var finalOutput) || !SameOutput(finalOutput, expected)
                        || ReadString(exit, "outputName") != (output.Outcome.HasValue ? output.Name : null))
                        throw Incomplete();
                }
                return;
            }

            if (!payload.TryGetProperty("selectedTransition", out var selected) || selected.ValueKind != JsonValueKind.String)
                throw Incomplete();
            var edge = transitions[current].SingleOrDefault(candidate => candidate.Id == selected.GetString()) ?? throw Incomplete();
            JsonElement? result = payload.TryGetProperty("output", out var value) ? value : null;
            string? expectedEvent = null;
            switch (step)
            {
                case InputFlowStepDefinition:
                    if (failed) throw Incomplete();
                    result = flow.Input;
                    expectedEvent = "completed";
                    break;
                case ConditionFlowStepDefinition condition:
                    if (failed) throw Incomplete();
                    var decision = await FlowConditionEvaluator.EvaluateAsync(condition, context, cancellationToken);
                    if (result?.ValueKind != (decision ? JsonValueKind.True : JsonValueKind.False)) throw Incomplete();
                    expectedEvent = decision ? "true" : "false";
                    break;
                case TransformFlowStepDefinition transform:
                    try
                    {
                        var transformed = await FlowTransformEvaluator.EvaluateAsync(transform, context, cancellationToken);
                        if (failed || !SameOutput(result, transformed)) throw Incomplete();
                        result = transformed;
                        expectedEvent = "completed";
                    }
                    catch (DataContractException error)
                    {
                        var diagnostic = JsonSerializer.SerializeToElement(new { error = error.Message });
                        if (!failed || !SameOutput(result, diagnostic)) throw Incomplete();
                        expectedEvent = "error";
                    }
                    break;
                case RouterFlowStepDefinition router:
                    var route = FlowRoutingRules.Select(router, flow.Input);
                    if (failed || route is null && router.Fallback is null) throw Incomplete();
                    result = JsonSerializer.SerializeToElement(new
                    {
                        selectedRoute = route?.Route ?? "fallback",
                        selectedAgent = route?.Agent.ResourceId ?? router.Fallback!.ResourceId
                    });
                    expectedEvent = route is null ? "fallback" : "selected";
                    break;
                case FlowCallStepDefinition or RepeatFlowStepDefinition:
                    expectedEvent = await VerifyChildrenAsync(assignment, step, context, outputs, completion, payload,
                        failed, result, cancellationToken);
                    break;
                case ToolFlowStepDefinition or ToolRouteFlowStepDefinition:
                    try
                    {
                        var arguments = await FlowTransformEvaluator.ToolArgumentsAsync(step, context, cancellationToken);
                        await VerifyOperationAsync(assignment, completion, "tool", null, arguments, result,
                            failed ? ReadString(payload, "errorCode") ?? throw Incomplete() : null, cancellationToken);
                    }
                    catch (DataContractException error)
                    {
                        VerifyMappingFailure(error, payload, failed, result);
                    }
                    expectedEvent = failed ? "error" : "success";
                    break;
                case AgentFlowStepDefinition:
                    if (!failed && assignment.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection
                        && assignment.GraphAdmission?.OutputCorrectionSteps.Contains(current, StringComparer.Ordinal) == true)
                        await ValidateAcceptedGraphAgentOutputAsync(assignment.ExecutionScopeRef, flow.RunId, current, result, cancellationToken);
                    expectedEvent = failed ? "error" : "success";
                    break;
            }
            if (expectedEvent is not null && !string.Equals(edge.Event, expectedEvent, StringComparison.OrdinalIgnoreCase))
                throw Incomplete();
            outputs[current] = previous = result;
            FlowTransitionDefinition? selectedEdge = null;
            foreach (var candidate in transitions[current].Where(candidate =>
                string.Equals(candidate.Event, edge.Event, StringComparison.OrdinalIgnoreCase)).OrderBy(candidate => candidate.Priority ?? int.MaxValue))
            {
                if (candidate.Condition is not null)
                {
                    var expression = parser.Parse(candidate.Condition).Expression ?? throw Incomplete();
                    if ((await parser.EvaluateAsync(expression, new(flow.Input, outputs, result), cancellationToken))?.ValueKind != JsonValueKind.True)
                        continue;
                }
                selectedEdge = candidate;
                break;
            }
            if (selectedEdge != edge) throw Incomplete();
            current = edge.ToStep;
        }
        throw Incomplete();
    }

    private async Task VerifyOperationAsync(RuntimeWorkerAssignment assignment, RuntimeAssignmentExecutionEvent completion,
        string purpose, int? iteration, JsonElement input, JsonElement? output, string? code, CancellationToken token)
    {
        if (completion.StepExecutionId is not { } id || output is null) throw Incomplete();
        var state = await executionStates.GetExactAsync(assignment.ExecutionScopeRef, completion.RunId,
            RuntimeFlowOperationReceipt.RuntimeType, RuntimeFlowOperationReceipt.Key(id, purpose, iteration), token);
        if (state?.Payload.Deserialize<RuntimeFlowOperationReceipt>() != RuntimeFlowOperationReceipt.Create(input, output, code))
            throw Incomplete();
    }

    private static void VerifyMappingFailure(DataContractException error, JsonElement payload, bool failed, JsonElement? output)
    {
        if (!failed || ReadString(payload, "errorCode") != error.Code
            || !SameOutput(output, JsonSerializer.SerializeToElement(new { error = error.Message })))
            throw Incomplete();
    }

    private static string? ReadString(JsonElement payload, string key) =>
        payload.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static bool SameOutput(JsonElement? reported, JsonElement? expected) =>
        reported is { } actual && (expected is { } value ? JsonElement.DeepEquals(actual, value) : actual.ValueKind == JsonValueKind.Null);

    private static RuntimeGovernedOperationException Incomplete() => new("required_tool_evidence_unavailable",
        "The completed steps do not establish a path through the published Flow to a successful output.");
}
