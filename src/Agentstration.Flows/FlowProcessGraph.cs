using System.Text.Json;

namespace Agentstration.Flows;

/// <summary>Derives execution exclusively from the accepted graph, never from worker-supplied definitions.</summary>
public static class FlowProcessGraph
{
    public const string ActivationInput = "input";
    public const string ProcessResultInput = "result";

    public static bool SupportsTargetInput(FlowStepDefinition target, string input) => input switch
    {
        ActivationInput => target is not InputFlowStepDefinition,
        ProcessResultInput => target.Region() is not null,
        _ => false
    };

    public static bool IsInRegion(FlowGraphDefinition graph, FlowStepDefinition owner, string stepName) =>
        owner.Region() is { } region
        && CollectProcessSteps(graph, owner.Name, ProcessEntries(graph, owner.Name, region.Key)).Contains(stepName);

    public static string ResolveTargetInput(FlowGraphDefinition graph, FlowTransitionDefinition transition) =>
        transition.TargetInput
        ?? ResolveTargetInput(transition, graph.Steps.FirstOrDefault(step => step.Name == transition.ToStep) is { } target
            && IsInRegion(graph, target, transition.FromStep));

    public static IEnumerable<FlowTransitionDefinition> ActivationInputs(FlowGraphDefinition graph, FlowStepDefinition target)
    {
        var region = target.Region();
        var body = region is null ? null : CollectProcessSteps(graph, target.Name, ProcessEntries(graph, target.Name, region.Key));
        return graph.Transitions.Where(edge => edge.ToStep == target.Name
            && ResolveTargetInput(edge, body?.Contains(edge.FromStep) == true) == ActivationInput);
    }

    private static string ResolveTargetInput(FlowTransitionDefinition transition, bool fromOwnRegion) =>
        transition.TargetInput ?? (fromOwnRegion ? ProcessResultInput : ActivationInput);

    public static FlowGraphDefinition Extract(FlowGraphDefinition graph, FlowStepDefinition owner, string inputName = "process_input", string resultName = "process_result")
    {
        var region = owner.Region() ?? throw new InvalidOperationException("The step does not expose a process region.");
        if (owner is ForeachArtifactsFlowStepDefinition) { inputName = FlowArtifactProcessingGraph.InputName; resultName = FlowArtifactProcessingGraph.ResultName; }
        var entries = ProcessEntries(graph, owner.Name, region.Key);
        if (entries.Length != 1 || entries[0].Condition is not null || entries[0].ToStep == owner.Name)
            throw new InvalidOperationException("Processing requires one unconditional process connection.");
        var names = CollectProcessSteps(graph, owner.Name, entries);
        foreach (var name in names)
        {
            var step = graph.Steps.SingleOrDefault(value => value.Name == name)
                ?? throw new InvalidOperationException("A processing connection references an unknown step.");
            if (step is InputFlowStepDefinition || (name == inputName || name == resultName))
                throw new InvalidOperationException("A processing region cannot contain the Flow input or reserved boundary names.");
            if (step is OutputFlowStepDefinition output && output.Outcome != FlowOutputOutcome.Error)
                throw new InvalidOperationException("Successful processing must return to its owning step.");
        }
        var returned = false;
        foreach (var edge in graph.Transitions.Where(edge => edge.ToStep == owner.Name))
        {
            var fromOwnRegion = names.Contains(edge.FromStep);
            var input = ResolveTargetInput(edge, fromOwnRegion);
            if (!SupportsTargetInput(owner, input) || (input == ProcessResultInput) != fromOwnRegion)
                throw new InvalidOperationException("Only a transition from the owning process region can enter its result input.");
            returned |= input == ProcessResultInput;
        }
        if (!returned) throw new InvalidOperationException("Processing requires a result connection to its owning step.");
        if (graph.Transitions.Any(edge => names.Contains(edge.ToStep) && !names.Contains(edge.FromStep)
            && !(edge.FromStep == owner.Name && edge.Event == region.Key)
            && graph.Steps.Single(value => value.Name == edge.ToStep) is not OutputFlowStepDefinition { Outcome: FlowOutputOutcome.Error }))
            throw new InvalidOperationException("Processing steps cannot be entered from outside their owning region.");
        return new()
        {
            EntryStep = inputName,
            Steps = [new InputFlowStepDefinition { Name = inputName, Schema = (owner as ForeachFlowStepDefinition)?.ItemSchema ?? JsonSerializer.SerializeToElement(new { type = new[] { "object", "array", "string", "number", "boolean", "null" } }) },
                .. graph.Steps.Where(step => names.Contains(step.Name)),
                new OutputFlowStepDefinition { Name = resultName, Outcome = FlowOutputOutcome.Success, Schema = (owner as ForeachFlowStepDefinition)?.ResultSchema,
                    OutputMapping = JsonSerializer.SerializeToElement("${transition.output}") }],
            Transitions = [new(owner is ForeachArtifactsFlowStepDefinition ? "artifact-processing-start" : "process-start", inputName, "completed", entries[0].ToStep),
                .. graph.Transitions.Where(edge => names.Contains(edge.FromStep)).Select(edge =>
                    edge.ToStep == owner.Name && ResolveTargetInput(edge, fromOwnRegion: true) == ProcessResultInput
                        ? edge with { ToStep = resultName, TargetInput = null } : edge)]
        };
    }

    public static IReadOnlyList<FlowTransitionDefinition> ExecutionTransitions(FlowGraphDefinition graph)
    {
        var regions = graph.Steps
            .Where(step => step.Region() is not null)
            .ToDictionary(step => step.Name, step => step.Region()!, StringComparer.Ordinal);
        var bodies = regions.ToDictionary(pair => pair.Key,
            pair => CollectProcessSteps(graph, pair.Key, ProcessEntries(graph, pair.Key, pair.Value.Key)), StringComparer.Ordinal);
        return graph.Transitions.Where(edge =>
            !(regions.TryGetValue(edge.FromStep, out var region) && edge.Event == region.Key)
            && ResolveTargetInput(edge, bodies.TryGetValue(edge.ToStep, out var body) && body.Contains(edge.FromStep)) == ActivationInput)
            .ToArray();
    }

    private static FlowTransitionDefinition[] ProcessEntries(FlowGraphDefinition graph, string owner, string region) =>
        graph.Transitions.Where(edge => edge.FromStep == owner && edge.Event == region).ToArray();

    private static HashSet<string> CollectProcessSteps(
        FlowGraphDefinition graph, string owner, IReadOnlyList<FlowTransitionDefinition> entries)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(entries.Select(edge => edge.ToStep));
        while (queue.TryDequeue(out var name))
        {
            if (name == owner || !names.Add(name)) continue;
            foreach (var edge in graph.Transitions.Where(edge => edge.FromStep == name))
                queue.Enqueue(edge.ToStep);
        }
        return names;
    }
}
