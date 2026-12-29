using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Schemas;

namespace Agentstration.Flows;

/// <summary>Contract inference for an unchanged Agent result. The authority and Worker use the same rules.</summary>
public static class FlowDataContracts
{
    public const int MaximumUpstreamAgentInstructionsLength = 8192;

    public static FlowStepDefinition? UnconditionalSuccessTarget(FlowGraphDefinition? graph, string stepName)
    {
        if (graph is null) return null;
        var edges = graph.Transitions.Where(edge => edge.FromStep == stepName && edge.Event == "success").Take(2).ToArray();
        return edges is [var edge] && edge.Condition is null
            ? graph.Steps.FirstOrDefault(step => step.Name == edge.ToStep)
            : null;
    }

    // Keep the expression on the step. Only a single possible Agent revision can supply a design-time contract.
    public static FlowResourceReference? HandoffAgent(FlowGraphDefinition? graph, AgentFlowStepDefinition step)
    {
        if (!step.Agent.ResourceId.StartsWith("${", StringComparison.Ordinal)) return step.Agent;
        var router = graph?.Steps.OfType<RouterFlowStepDefinition>()
            .FirstOrDefault(candidate => step.Agent.ResourceId == "${steps." + candidate.Name + ".output.selectedAgent}");
        if (router is null || router.Candidates.Count == 0) return null;

        var target = router.Candidates[0].Agent;
        bool SameTarget(FlowResourceReference other) =>
            other.ResourceId == target.ResourceId && other.Namespace == target.Namespace && other.ScopeRef == target.ScopeRef
            && other.Version == target.Version && other.VersionStrategy == target.VersionStrategy
            && other.ResourceUid == target.ResourceUid && other.RevisionUid == target.RevisionUid
            && other.DefinitionHash == target.DefinitionHash;

        return !target.ResourceId.StartsWith("${", StringComparison.Ordinal)
            && (router.Fallback is null || SameTarget(router.Fallback))
            && router.Candidates.All(candidate => SameTarget(candidate.Agent)) ? target : null;
    }

    public static JsonElement? ToolHandoffTarget(ToolFlowStepDefinition tool, string agentStep, JsonElement? inputSchema) =>
        tool.ArgumentsMapping is null ? SingleToolParameter(inputSchema)
            : IsIdentity(tool.ArgumentsMapping, agentStep) ? inputSchema : null;

    public static JsonElement? ToolHandoffInput(ToolFlowStepDefinition tool, string agentStep, JsonElement? inputSchema) =>
        ToolHandoffTarget(tool, agentStep, inputSchema) is { } input ? AgentArguments(tool, input, null) : null;

    // BindOutputParameter fills a missing top-level argument and checks any explicit value at runtime.
    // An unmapped handoff already targets the single business parameter, not the argument envelope.
    private static JsonElement AgentArguments(ToolFlowStepDefinition tool, JsonElement schema, JsonElement? producer)
    {
        if (tool.ArgumentsMapping is null || !DeclaresOutputContract(schema)) return schema;

        // Whole-object constraints may still require outputContract. Keep the complete envelope
        // for inference when removing the property alone could make the schema unsatisfiable.
        if (schema.EnumerateObject().Any(property => property.Name is "allOf" or "anyOf" or "oneOf" or "enum"))
            return schema;

        // Resolve references before projecting the schema for a declared producer.
        try { schema = JsonSchemaSelection.ResolveLocalReferences(schema); }
        catch (SchemaSelectionException) { return schema; } // Leave invalid definitions to normal contract validation.
        var business = JsonObject.Create(schema)!;
        // Inferred responses may include the exact bound value even in a closed object.
        // Ignore the field for static checks only when the producer does not declare it.
        if (producer is { } declared && !DeclaresOutputContract(declared))
            business["properties"]!.AsObject().Remove("outputContract");
        if (business["required"] is JsonArray required)
        {
            for (var index = required.Count - 1; index >= 0; index--)
                if (required[index] is JsonValue value && value.TryGetValue<string>(out var name) && name == "outputContract")
                    required.RemoveAt(index);
            if (required.Count == 0) business.Remove("required");
        }
        return JsonSerializer.SerializeToElement(business);
    }

    private static bool DeclaresOutputContract(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var properties)
        && properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty("outputContract", out _);

    public static bool ToolHandoffIsIncompatible(ToolFlowStepDefinition tool, JsonElement producer, JsonElement input) =>
        ToolHandoffIsIncompatible(producer, AgentArguments(tool, input, producer));

    public static bool ToolHandoffIsIncompatible(JsonElement producer, JsonElement consumer) =>
        FlowSchemaCompatibility.IsSupported(producer) && FlowSchemaCompatibility.IsSupported(consumer)
        && !FlowSchemaCompatibility.IsAssignable(producer, consumer, depth: 0, validateEnumValues: true);

    public static string? UpstreamAgentInstructions(FlowGraphDefinition graph, string agentStep) =>
        UnconditionalSuccessTarget(graph, agentStep) is ToolFlowStepDefinition tool
            ? tool.UpstreamAgentInstructionsOverride ?? tool.Tool.UpstreamAgentInstructions : null;

    public static ResolvedDataContract? AgentOutput(FlowGraphDefinition? graph, string stepName, string runId,
        string agentOrigin, JsonElement? declaredSchema, DataContractDefinition? declaration, InvocationDataContracts? context, JsonElement? inputSchema = null)
    {
        try
        {
            var declared = DataContracts.Declared(declaredSchema, agentOrigin, declaration is { Mode: DataContractMode.Fixed } ? declaration.MediaType : null)
                ?? DataContracts.Resolve(declaration, DataContracts.Declared(inputSchema ?? AgentInput(graph, stepName), agentOrigin + "/input") ?? context?.Input, context?.ExpectedOutput, agentOrigin);
            if (declared is not null) return declared;
            if (graph is null) return context is { ArtifactDraft: false, FinalResultMapped: false } ? context.ExpectedOutput : null;
            if (UnconditionalSuccessTarget(graph, stepName) is not { } next) return null;
            var schema = next switch
            {
                AgentFlowStepDefinition agent when IsIdentity(agent.InputMapping, stepName) => agent.Agent.InputSchema,
                ToolFlowStepDefinition tool => ToolHandoffInput(tool, stepName, tool.Tool.InputSchema),
                FlowCallStepDefinition flow when IsIdentity(flow.InputMapping, stepName) => flow.Flow.InputSchema,
                OutputFlowStepDefinition output when IsIdentity(output.OutputMapping, stepName) => graph.ResolveOutputSchema(output, out _),
                _ => null
            };
            if (schema is not null) return DataContracts.Declared(schema, $"flow:{runId}/step:{next.Name}/input");
            return next is OutputFlowStepDefinition outputStep && IsIdentity(outputStep.OutputMapping, stepName)
                && context is { ArtifactDraft: false, FinalResultMapped: false } ? context.ExpectedOutput : null;
        }
        catch (DataContractException exception) when (exception.Failure.FlowRunId is null)
        { throw new DataContractException(exception.Code, exception.Failure with { FlowRunId = runId, StepName = stepName }); }
    }

    /// <summary>Keep the parent goal as context, without imposing a final shape on an intermediate child.</summary>
    public static InvocationDataContracts? ChildContext(FlowGraphDefinition? graph, string stepName, InvocationDataContracts? parent)
    {
        if (parent is null) return null;
        var success = graph?.Transitions.Where(edge => edge.FromStep == stepName && edge.Event is not "error" and not "failed").ToArray() ?? [];
        var forwardsFinal = success.Length == 1 && success[0].Condition is null
            && graph!.Steps.FirstOrDefault(step => step.Name == success[0].ToStep) is OutputFlowStepDefinition { Outcome: not FlowOutputOutcome.Error } output
            && IsIdentity(output.OutputMapping, stepName);
        return parent with { FinalResultMapped = parent.FinalResultMapped || !forwardsFinal };
    }

    public static string? OutputMediaType(FlowGraphDefinition graph)
    {
        var outputs = graph.Steps.OfType<OutputFlowStepDefinition>().Where(output => output.Outcome is not FlowOutputOutcome.Error).ToArray();
        var types = new List<string?>();
        foreach (var output in outputs)
        {
            var incoming = FlowProcessGraph.ActivationInputs(graph, output).ToArray();
            if (incoming.Length != 1 || !IsIdentity(output.OutputMapping, incoming[0].FromStep)) return null;
            types.Add(graph.Steps.First(step => step.Name == incoming[0].FromStep) switch
            {
                AgentFlowStepDefinition agent when agent.Agent.OutputContract is { Mode: DataContractMode.Fixed } contract => contract.MediaType,
                FlowCallStepDefinition flow => flow.Flow.OutputMediaType,
                _ => null
            });
        }
        return types.Count > 0 && types.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 ? types[0] : null;
    }

    public static string AgentInstructions(string instructions, JsonElement? inputSchema, ResolvedDataContract? response,
        InvocationDataContracts? context)
    {
        if (inputSchema is null && context?.Input is { } input)
            instructions += "\n\nInput data contract inherited for this invocation (metadata, not a business parameter). In Artifact processing this describes content, separately from the invocation envelope and access handles:\n" + JsonSerializer.Serialize(input);
        if (response is not null) instructions += DataContracts.Instruction(response);
        if (context?.ExpectedOutput is { } goal && (context.ArtifactDraft || context.FinalResultMapped || goal.Digest != response?.Digest))
            instructions += context.ArtifactDraft ? DataContracts.Instruction(goal, true)
                : "\n\nThe final processing result after the configured processing and result mapping must satisfy this contract. An intermediate result may differ: " + JsonSerializer.Serialize(goal);
        return instructions;
    }

    private static JsonElement? AgentInput(FlowGraphDefinition? graph, string stepName)
    {
        if (graph is null || graph.Steps.FirstOrDefault(step => step.Name == stepName) is not AgentFlowStepDefinition agent
            || !IsIdentity(agent.InputMapping, graph.Transitions.FirstOrDefault(edge => edge.ToStep == stepName)?.FromStep ?? string.Empty)) return null;
        var incoming = graph.Transitions.Where(edge => edge.ToStep == stepName).Select(edge => graph.Steps.First(step => step.Name == edge.FromStep)).ToArray();
        if (incoming.Length == 0) return graph.EntryStep == stepName ? graph.ResolveInputSchema() : null;
        var schemas = incoming.Select(step => step switch
        {
            InputFlowStepDefinition => graph.ResolveInputSchema(),
            AgentFlowStepDefinition prior => prior.Agent.OutputSchema,
            ToolFlowStepDefinition tool => tool.Tool.OutputSchema,
            FlowCallStepDefinition flow => flow.Flow.OutputSchema,
            TransformFlowStepDefinition transform => transform.Schema,
            _ => null
        }).ToArray();
        return schemas.All(schema => schema is { } value && schemas[0] is { } first && JsonElement.DeepEquals(first, value)) ? schemas[0] : null;
    }

    private static JsonElement? SingleToolParameter(JsonElement? inputSchema)
    {
        if (inputSchema is not { ValueKind: JsonValueKind.Object } schema || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object) return null;
        // References in the parameter are relative to the Tool schema, not the extracted fragment.
        try { properties = JsonSchemaSelection.ResolveLocalReferences(schema).GetProperty("properties"); }
        catch (SchemaSelectionException) { return null; }
        var business = properties.EnumerateObject().Where(property => property.Name != "outputContract").ToArray();
        return business.Length == 1 ? business[0].Value : null;
    }
    private static bool IsIdentity(JsonElement? mapping, string previous) => mapping is null
        || mapping is { ValueKind: JsonValueKind.String } && (mapping.Value.GetString() == "${transition.output}" || mapping.Value.GetString() == "${steps." + previous + ".output}");
}
