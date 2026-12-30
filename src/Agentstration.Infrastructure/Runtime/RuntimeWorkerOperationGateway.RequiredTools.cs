using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeWorkerOperationGateway
{
    public async Task ValidateFlowCompletionPathAsync(RuntimeRootFlowExecutionMaterial flow,
        IReadOnlyDictionary<string, RuntimeAssignmentExecutionEvent> completed, CancellationToken cancellationToken)
    {
        var version = flow.Definition.Deserialize<FlowVersion>(ProcessJson) ?? throw Incomplete();
        if (version.Graph is not { } graph)
        {
            // Dynamic orchestrations may choose a subset of participants.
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
        var outputs = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        JsonElement? previous = null;
        var parser = new FlowExpressionParser();
        var current = graph.EntryStep;
        long sequence = 0;
        while (steps.TryGetValue(current, out var step) && completed.TryGetValue(current, out var completion)
            && completion.AttemptEventSequence > sequence)
        {
            sequence = completion.AttemptEventSequence;
            if (completion.Payload is not { ValueKind: JsonValueKind.Object } payload) throw Incomplete();
            var failed = payload.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
                && string.Equals(status.GetString(), "failed", StringComparison.OrdinalIgnoreCase);
            if (step is OutputFlowStepDefinition output)
            {
                if (failed || output.Outcome == FlowOutputOutcome.Error) throw Incomplete();
                return;
            }

            if (!payload.TryGetProperty("selectedTransition", out var selected) || selected.ValueKind != JsonValueKind.String)
                throw Incomplete();
            var edge = transitions[current].SingleOrDefault(candidate => candidate.Id == selected.GetString()) ?? throw Incomplete();
            JsonElement? result = payload.TryGetProperty("output", out var value) ? value : null;
            if (step is InputFlowStepDefinition) result = flow.Input;
            if (step is ConditionFlowStepDefinition condition && !failed)
            {
                var context = new FlowExecutionContext(flow.Input, outputs, previous, new(flow.RunId,
                    flow.RootFlowRunId ?? flow.RunId, flow.ParentFlowRunId, step.Name, flow.CorrelationId, step.DisplayName));
                var decision = await FlowConditionEvaluator.EvaluateAsync(condition, context, cancellationToken);
                if (result?.ValueKind != (decision ? JsonValueKind.True : JsonValueKind.False)) throw Incomplete();
            }
            var expectedEvent = step switch
            {
                ConditionFlowStepDefinition when !failed => result?.ValueKind == JsonValueKind.True ? "true" : "false",
                RouterFlowStepDefinition router when !failed => FlowRoutingRules.Select(router, flow.Input) is null ? "fallback" : "selected",
                AgentFlowStepDefinition or ToolFlowStepDefinition or ToolRouteFlowStepDefinition => failed ? "error" : "success",
                InputFlowStepDefinition or TransformFlowStepDefinition when !failed => "completed",
                _ => null
            };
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

        static RuntimeGovernedOperationException Incomplete() => new("required_tool_evidence_unavailable",
            "The completed steps do not establish a path through the published Flow to a successful output.");
    }
}
