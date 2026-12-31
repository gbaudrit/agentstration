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

    private RuntimeDeferredToolResume? GraphResume(RuntimeWorkerAssignment assignment, FlowRun run)
    {
        if (assignment.DeferredBatch is not { Next: null, PreparationKey: null } batch) return null;
        var active = ActiveGraphStep(run);
        if (!assignment.StepExecutions.Any(step => step.Id == batch.Calls[0].StepExecutionId && step.StepDefinitionId == active))
            return null; // The selected transition has already consumed this batch.
        return ReadDeferredToolResume(assignment);
    }

    private static string ActiveGraphStep(FlowRun run, List<FlowStepRun>? path = null)
    {
        var graph = run.DefinitionSnapshot.Graph!;
        var current = graph.EntryStep;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (seen.Add(current))
        {
            var step = run.Steps.SingleOrDefault(value => value.StepName == current);
            if (step is null) break;
            if (step.Status is not (FlowStepRunStatus.Succeeded or FlowStepRunStatus.Failed)
                || graph.Steps.Any(value => value.Name == current && value is OutputFlowStepDefinition))
            {
                if (run.Steps.Any(item => !seen.Contains(item.StepName)
                    && item.Status is FlowStepRunStatus.Succeeded or FlowStepRunStatus.Failed or FlowStepRunStatus.Running)) break;
                return current;
            }
            var edge = graph.Transitions.SingleOrDefault(value => value.FromStep == current && value.Id == step.SelectedTransition);
            if (edge is null) break;
            path?.Add(ResumeStep(step));
            current = edge.ToStep;
        }
        throw new RuntimeExecutionMaterialException("flow_checkpoint_invalid", "The graph has no valid continuation.");
    }

    private static FlowStepRun ResumeStep(FlowStepRun step) => new()
    {
        StepName = step.StepName,
        StepType = step.StepType,
        Status = step.Status,
        Output = step.Output,
        Error = step.Error,
        SelectedTransition = step.SelectedTransition
    };

    internal static JsonElement? CompletedGraphSteps(RuntimeWorkerAssignment assignment, FlowRun run)
    {
        if (run.DefinitionSnapshot.Graph is not { } graph) return null;
        if (RuntimeExecutionMaterialVersions.IsDeferredGraph(assignment.ExecutionMaterialVersion))
        {
            var path = new List<FlowStepRun>();
            var currentStep = ActiveGraphStep(run, path);
            if (assignment.DeferredBatch is { Next: null } ready)
            {
                var executing = assignment.StepExecutions.SingleOrDefault(step => step.Id == ready.Calls[0].StepExecutionId);
                if (executing is null || executing.FlowRunId != run.Id || executing.FlowVersion != run.FlowVersion
                    || executing.FlowDefinitionHash != DefinitionHash(run)
                    || ready.Calls.Any(call => call.StepExecutionId != executing.Id
                        || call.PreparationRunId is { } preparation && preparation != run.Id)
                    || executing.StepDefinitionId != currentStep && !path.Any(value => value.StepName == executing.StepDefinitionId))
                    throw InvalidCheckpoint();
            }
            return JsonSerializer.SerializeToElement(path, JsonOptions);
        }
        if (assignment.DeferredBatch is not { PreparationKey: not null, Next: null } batch || run.Id != assignment.TargetRunId)
            return RuntimeExecutionMaterialVersions.SupportsGraphRecovery(assignment.ExecutionMaterialVersion)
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
            completed.Add(ResumeStep(step));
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
            var (target, participant) = FlowRoutingRules.SelectParticipant(routing, run.Input);
            if (run.Steps.SingleOrDefault(step => step.StepName == "Router") is { Status: FlowStepRunStatus.Succeeded } router
                && router.SelectedTransition == target.Id)
                result["Agent"] = [participant];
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
