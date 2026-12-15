using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeExecutionMaterialResolver
{
    internal static void RequireResumableContext(RuntimeWorkerAssignment assignment, FlowRun run)
    {
        // A preparation can suspend even without approval. MAF workflows and inline children
        // have no whole-assignment checkpoint at this boundary (ADR-0313).
        if (assignment.TransientPayloads || run.TransientPayloads || run.Id != assignment.TargetRunId
            || run.DefinitionSnapshot is { Graph: null, Definition: OrchestrationFlowDefinition }
            || run.DefinitionSnapshot.Graph?.Steps.Any(step => step.ArtifactOutput is { Clean: not FlowStepArtifactCleanupMode.Never }) == true)
            throw new RuntimeExecutionMaterialException("context_preparation_shape_unsupported",
                "This Flow cannot resume a context preparation without replaying work or losing staged artifacts.");
    }

    internal static JsonElement? CompletedGraphSteps(RuntimeWorkerAssignment assignment, FlowRun run)
    {
        if (run.DefinitionSnapshot.Graph is not { } graph) return null;
        if (assignment.DeferredBatch is not { PreparationKey: not null, Next: null } batch || run.Id != assignment.TargetRunId)
            return assignment.ExecutionMaterialVersion == RuntimeExecutionMaterialVersions.DurableGraph
                ? JsonSerializer.SerializeToElement(run.Steps.Where(step => step.Status == FlowStepRunStatus.Succeeded), JsonOptions) : null;

        // A context batch is tied to the original step execution. The Worker can reopen
        // that step with a new execution ID, but must first restore the entire path to it.
        var call = batch.Calls.FirstOrDefault();
        var suspended = assignment.StepExecutions.SingleOrDefault(step => step.Id == call?.StepExecutionId && step.FlowRunId == run.Id);
        if (suspended is null || call?.PreparationRunId != run.Id || suspended.FlowVersion != run.FlowVersion
            || suspended.FlowDefinitionHash != DefinitionHash(run)
            || !graph.Steps.OfType<AgentFlowStepDefinition>().Any(step => step.Name == suspended.StepDefinitionId))
            throw InvalidCheckpoint();

        var current = graph.EntryStep;
        var completed = new List<FlowStepRun>();
        var reachedSuspension = false;
        while (true)
        {
            reachedSuspension |= current == suspended.StepDefinitionId;
            var step = run.Steps.SingleOrDefault(item => item.StepName == current);
            // After a subsequent interruption, keep any progress made since preparation.
            if (step is not { Status: FlowStepRunStatus.Succeeded or FlowStepRunStatus.Failed }
                || graph.Steps.Any(item => item.Name == current && item is OutputFlowStepDefinition))
            {
                if (!reachedSuspension) throw InvalidCheckpoint();
                break;
            }
            if (completed.Count >= graph.Steps.Count) throw InvalidCheckpoint();
            var transition = graph.Transitions.SingleOrDefault(item => item.FromStep == current && item.Id == step.SelectedTransition)
                ?? throw InvalidCheckpoint();
            completed.Add(new()
            {
                StepName = step.StepName,
                StepType = step.StepType,
                Status = step.Status,
                Output = step.Output,
                Error = step.Error,
                SelectedTransition = step.SelectedTransition
            });
            current = transition.ToStep;
        }
        return JsonSerializer.SerializeToElement(completed, JsonOptions);

        static RuntimeExecutionMaterialException InvalidCheckpoint() =>
            new("flow_checkpoint_invalid", "The completed path to the suspended Agent is unavailable.");
    }

    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> ContextParticipants(FlowRun run,
        IReadOnlyList<RuntimeExecutionAgentMaterial> agents)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (run.DefinitionSnapshot.Graph is { } graph)
        {
            foreach (var step in graph.Steps.OfType<AgentFlowStepDefinition>())
            {
                var target = step.Agent.ResourceId.StartsWith("${", StringComparison.Ordinal)
                    ? RoutedTarget(run, graph, step.Agent.ResourceId) : step.Agent;
                if (target is null) continue;
                var matching = agents.Where(agent => agent.AgentName == target.ResourceId
                    && agent.AgentNamespace == (target.Namespace ?? run.FlowId.Namespace)
                    && (target.ScopeRef is null || agent.AgentScopeRef == target.ScopeRef)
                    && (target.Version is null || agent.Generation == target.Version)
                    && (target.ResourceUid is null || agent.AgentId == target.ResourceUid)
                    && (target.RevisionUid is null || agent.RevisionUid == target.RevisionUid)
                    && (target.DefinitionHash is null || agent.DefinitionHash == target.DefinitionHash)).ToArray();
                var selected = matching.SingleOrDefault(agent => agent.ParticipantId == step.Name)
                    ?? (matching.Length == 1 ? matching[0] : null);
                if (selected is not null) result[step.Name] = [selected.ParticipantId];
            }
        }
        else if (run.DefinitionSnapshot.Definition is RoutingFlowDefinition routing)
        {
            var target = FlowRoutingRules.Select(routing, run.Input);
            if (run.Steps.SingleOrDefault(step => step.StepName == "Router") is { Status: FlowStepRunStatus.Succeeded } router
                && router.SelectedTransition == target.Id)
            {
                var index = routing.Destinations.TakeWhile(destination => destination != target).Count();
                result["Agent"] = [$"Agent:{index}"];
            }
        }
        else
        {
            foreach (var agent in agents)
                result[agent.ParticipantId] = [agent.ParticipantId];
        }
        return result;
    }

    private static FlowResourceReference? RoutedTarget(FlowRun run, FlowGraphDefinition graph, string expression)
    {
        var router = graph.Steps.OfType<RouterFlowStepDefinition>()
            .SingleOrDefault(step => expression == "${steps." + step.Name + ".output.selectedAgent}");
        if (router is null || run.Steps.SingleOrDefault(step => step.StepName == router.Name)
            is not { Status: FlowStepRunStatus.Succeeded, Output: { ValueKind: JsonValueKind.Object } output })
            return null;

        // The persisted result comes from a Worker. Confirm it against the pinned router
        // and original input before allowing any operation on its chosen Agent.
        var choice = FlowRoutingRules.Select(router, run.Input);
        var target = choice?.Agent ?? router.Fallback;
        return target is not null
            && output.TryGetProperty("selectedAgent", out var selected) && selected.ValueKind == JsonValueKind.String
            && selected.GetString() == target.ResourceId
            && output.TryGetProperty("selectedRoute", out var route) && route.ValueKind == JsonValueKind.String
            && route.GetString() == (choice?.Route ?? "fallback")
            ? target : null;
    }
}
