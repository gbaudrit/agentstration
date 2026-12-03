using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Flows.Application;

/// <summary>Resolves authored content functions using the same sequence analysis as Source shortcuts.</summary>
public sealed class FlowContentContractService(FlowService flows, ISchemaBindingResolver schemas)
{
    public async Task<FlowContentAnalysis> AnalyzeAsync(FlowContentAnalysisRequest request, CancellationToken ct)
    {
        var graph = request.Graph;
        if (graph.Steps.Count > 128 || graph.Transitions.Count > 256
            || JsonSerializer.SerializeToUtf8Bytes(graph).Length > 1024 * 1024)
            throw new FlowValidationException("flow_content_analysis_limit", "The content graph exceeds the bounded analysis profile.");
        if (graph.Steps.Select(step => step.Name).Distinct(StringComparer.Ordinal).Count() != graph.Steps.Count)
            throw new FlowValidationException("flow_step_duplicate", "Content nodes require distinct names.");
        var nodes = graph.Steps.ToDictionary(step => step.Name, StringComparer.Ordinal);
        var output = new Dictionary<string, SchemaBindingSnapshot?>(StringComparer.Ordinal);
        var normalized = new Dictionary<string, FlowStepDefinition>(StringComparer.Ordinal);
        var functions = new Dictionary<string, SequenceStepContract>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var analyzer = new SourceSequenceAnalyzer(flows, schemas);
        foreach (var node in graph.Steps) await ResolveAsync(node.Name, 0);
        var steps = graph.Steps.Select(step => normalized.GetValueOrDefault(step.Name, step)).ToArray();
        var success = steps.OfType<OutputFlowStepDefinition>().Where(step => step.Outcome == FlowOutputOutcome.Success).ToArray();
        return new(graph with
        {
            Steps = steps,
            OutputSchema = success.Length == 1 && graph.Steps.OfType<TransformFlowStepDefinition>().Any(step => step.Mode == "Content")
                ? success[0].Schema : graph.OutputSchema
        }, functions)
        {
            Outputs = steps.OfType<OutputFlowStepDefinition>().Where(step => output.GetValueOrDefault(step.Name) is not null)
                .ToDictionary(step => step.Name, step => output[step.Name]!, StringComparer.Ordinal)
        };

        async Task<SchemaBindingSnapshot?> ResolveAsync(string name, int depth)
        {
            ct.ThrowIfCancellationRequested();
            if (output.TryGetValue(name, out var known)) return known;
            if (depth > 64 || !nodes.TryGetValue(name, out var node) || !visiting.Add(name)) return null;
            SchemaBindingSnapshot? result = null;
            try
            {
                if (node is InputFlowStepDefinition input)
                    result = await DeclaredAsync(input.SchemaBinding ?? graph.InputSchemaBinding, input.Schema ?? graph.ResolveInputSchema(), "$.steps[" + name + "].schema");
                else
                {
                    var incoming = new List<SchemaBindingSnapshot?>();
                    foreach (var edge in graph.Transitions.Where(edge => edge.ToStep == name))
                    {
                        // Error and processing-return ports are not interchangeable with successful content.
                        incoming.Add(edge.Event is "error" or "failed" or "timedOut" ? null : await ResolveAsync(edge.FromStep, depth + 1));
                    }
                    var previous = incoming.Count > 0 && incoming.All(item => item is not null)
                        && incoming.Skip(1).All(item => Agentstration.Functions.Contracts.FunctionDigests.Compute(incoming[0]!)
                            == Agentstration.Functions.Contracts.FunctionDigests.Compute(item!)) ? incoming[0] : null;
                    if (node is TransformFlowStepDefinition { Mode: "Content", Function: not null } transform)
                    {
                        var parameters = transform.FunctionParameters ?? JsonSerializer.SerializeToElement(new { });
                        if (parameters.ValueKind != JsonValueKind.Object)
                            throw new FlowValidationException("flow_composition_parameters_invalid", "Function configuration must be an object.");
                        if (transform.FunctionSchemas is { Count: > 0 })
                        {
                            var values = parameters.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
                            foreach (var binding in transform.FunctionSchemas)
                            {
                                if (values.ContainsKey(binding.Key))
                                    throw new FlowValidationException("function_schema_configuration_invalid", "Declare each content binding once.");
                                values[binding.Key] = JsonSerializer.SerializeToElement(binding.Value, JsonSerializerOptions.Web);
                            }
                            parameters = JsonSerializer.SerializeToElement(values);
                        }
                        if (transform.Mapping is { ValueKind: JsonValueKind.String } rootMapping && rootMapping.GetString() == "${input}")
                            previous = graph.EntryStep is { } entry && nodes.GetValueOrDefault(entry) is InputFlowStepDefinition
                                ? await ResolveAsync(entry, depth + 1) : null;
                        var identity = transform.Mapping is null || transform.Mapping.Value.ValueKind == JsonValueKind.String
                            && transform.Mapping.Value.GetString() is "${transition.output}" or "${input}";
                        var analysis = await analyzer.AnalyzeAsync(new(request.Consumer, request.Namespace,
                            [new() { Function = transform.Function, Parameters = parameters,
                                DerivedItemSchemaParentHash = transform.DerivedItemSchemaParentHash,
                                DerivedProjectionInputHash = transform.DerivedProjectionInputHash }], identity ? previous : null), ct);
                        var contract = analysis.Steps[0];
                        var call = analysis.Calls[0];
                        if (!identity || previous is null)
                            contract = contract with { Compatibility = SequenceCompatibility.Undetermined, Diagnostic = "flow_content_input_undetermined" };
                        functions[name] = contract;
                        result = contract.Output;
                        normalized[name] = transform with
                        {
                            Function = call.Function,
                            FunctionParameters = call.Parameters,
                            FunctionSchemas = null,
                            FunctionSchemaSnapshots = call.FunctionSchemaSnapshots,
                            DerivedItemSchemaParentHash = call.DerivedItemSchemaParentHash,
                            DerivedProjectionInputHash = call.DerivedProjectionInputHash,
                            SchemaBinding = null,
                            Schema = result?.Content
                        };
                    }
                    else if (node is OutputFlowStepDefinition terminal && graph.Steps.OfType<TransformFlowStepDefinition>().Any(step => step.Mode == "Content")
                        && (terminal.OutputMapping is null || terminal.OutputMapping.Value.ValueKind == JsonValueKind.String
                            && terminal.OutputMapping.Value.GetString() == "${transition.output}"))
                    {
                        result = previous;
                        normalized[name] = terminal with { Schema = result?.Content, SchemaBinding = null };
                    }
                    else result = node switch
                    {
                        TransformFlowStepDefinition legacyTransform => await DeclaredAsync(legacyTransform.SchemaBinding, legacyTransform.Schema, "$.steps[" + name + "].schema"),
                        FlowCallStepDefinition call when call.Flow.OutputSchema is { } declared => SourceSequenceService.Inline(declared, "flow:" + name),
                        ToolFlowStepDefinition tool when tool.Tool.OutputSchema is { } declared => SourceSequenceService.Inline(declared, "tool:" + name),
                        AgentFlowStepDefinition agent when agent.Agent.OutputSchema is { } declared => SourceSequenceService.Inline(declared, "agent:" + name),
                        _ => null
                    };
                }
                output[name] = result;
                return result;
            }
            finally { visiting.Remove(name); }
        }

        async Task<SchemaBindingSnapshot?> DeclaredAsync(SchemaBinding? binding, JsonElement? legacy, string path) => binding is not null
            ? await schemas.ResolveAsync(path, binding, new(request.Consumer, request.Namespace, SchemaFormatIds.JsonSchema), ct)
            : legacy is { } value ? SourceSequenceService.Inline(value, path) : null;
    }
}
