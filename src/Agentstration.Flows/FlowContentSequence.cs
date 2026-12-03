using System.Text.Json;

namespace Agentstration.Flows;

/// <summary>The bounded linear content subset that can reuse the function-only preview engine.</summary>
public static class FlowContentSequence
{
    public static IReadOnlyList<FlowCompositionCall>? Calls(FlowGraphDefinition graph)
    {
        if (graph.Steps.Count > 35 || graph.EntryStep is not { } entry
            || graph.Steps.Any(step => step is not (InputFlowStepDefinition or OutputFlowStepDefinition or TransformFlowStepDefinition))) return null;
        var calls = new List<FlowCompositionCall>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var name = entry;
        while (visited.Add(name))
        {
            var node = graph.Steps.SingleOrDefault(step => step.Name == name);
            if (node is OutputFlowStepDefinition { Outcome: FlowOutputOutcome.Success } terminal)
                return Identity(terminal.OutputMapping) && calls.Count > 0 && graph.Transitions.Count == visited.Count - 1
                    && graph.Steps.All(step => visited.Contains(step.Name) || step is OutputFlowStepDefinition { Outcome: FlowOutputOutcome.Error }) ? calls : null;
            if (node is TransformFlowStepDefinition { Mode: "Content", Function: not null } function && Identity(function.Mapping))
                calls.Add(new()
                {
                    Function = function.Function,
                    Parameters = function.FunctionParameters ?? JsonSerializer.SerializeToElement(new { }),
                    FunctionSchemaSnapshots = function.FunctionSchemaSnapshots,
                    DerivedItemSchemaParentHash = function.DerivedItemSchemaParentHash,
                    DerivedProjectionInputHash = function.DerivedProjectionInputHash
                });
            else if (node is not InputFlowStepDefinition || name != entry) return null;
            var edges = graph.Transitions.Where(edge => edge.FromStep == name).ToArray();
            if (edges.Length != 1 || edges[0].Event is not ("completed" or "success")) return null;
            name = edges[0].ToStep;
        }
        return null;
    }

    private static bool Identity(JsonElement? mapping) => mapping is null || mapping.Value.ValueKind == JsonValueKind.String
        && mapping.Value.GetString() == "${transition.output}";
}
