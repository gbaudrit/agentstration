using System.Text.Json;
using Agentstration.Flows;
using Microsoft.AspNetCore.Components.Web;

namespace Agentstration.Web.FlowDesigner.Components;

public partial class FlowDesigner
{
    private sealed record PortInspection(string Step, string Port, string State, string Details)
    {
        public Agentstration.Schemas.Contracts.SchemaBindingSnapshot? Content { get; init; }
    }
    private PortInspection? portInspection;
    private static readonly JsonSerializerOptions PortJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private string DescribePort(string name, string port)
    {
        var step = Editor.State.Resource?.Definition.Steps.FirstOrDefault(value => value.Name == name);
        var schema = step is TransformFlowStepDefinition { Mode: "Content" } transform && ContentContractFor(transform.Name) is { } content
            ? Agentstration.Functions.Contracts.FunctionContentContractView.Schema(port == "input" ? content.Input : content.Output)
            : PortSchema(step, port);
        var (label, _) = PortSource(step, port, schema);
        var summary = schema?.GetRawText() ?? T("PortContractUnresolved");
        if (summary.Length > 320) summary = summary[..320] + "…";
        return T("PortContractSummary", port, label, summary);
    }
    private (string Label, FlowToolReference? Tool) PortSource(FlowStepDefinition? step, string port, JsonElement? schema)
    {
        if (step is AgentFlowStepDefinition agent && port == "success")
        {
            var output = AgentOutputPreview(agent);
            return (output.Mode is { } mode ? T($"DataContractMode.{mode}") : output.Source, output.Tool);
        }
        var definition = step is ForeachArtifactsFlowStepDefinition artifact && port == "result" ? artifact.OutputContract : null;
        var state = definition?.Mode.ToString() ?? (schema is null ? "Absent" : "Fixed");
        return (T($"DataContractMode.{state}"), null);
    }
    private JsonElement? PortSchema(FlowStepDefinition? step, string port)
    {
        if (step is ForeachFlowStepDefinition iteration)
            return port switch
            {
                "input" => JsonSerializer.SerializeToElement(new { type = "array", items = iteration.ItemSchema ?? JsonSerializer.Deserialize<JsonElement>("{}") }),
                "process" => iteration.ItemSchema,
                "result" => iteration.ResultSchema,
                "completed" => JsonSerializer.SerializeToElement(new { type = "array", items = iteration.ResultSchema ?? JsonSerializer.Deserialize<JsonElement>("{}") }),
                _ => null
            };
        if (step is ForeachArtifactsFlowStepDefinition artifact)
            return port switch
            {
                "input" => ArtifactTransformContracts.Input,
                "completed" => ArtifactTransformContracts.Manifest,
                "process" => MappedSchema(artifact.ProcessingInputMapping, ArtifactTransformContracts.ProcessingInput),
                "result" => artifact.OutputContract?.Schema,
                _ => null
            };
        if (port is "error" or "failed" || Editor.State.Diagram.Nodes.FirstOrDefault(node => node.Name == step?.Name)?.OutputOutcomes.GetValueOrDefault(port) == FlowOutputOutcome.Error) return null;
        return port == "input" ? step switch
        {
            InputFlowStepDefinition => EffectiveInputSchema,
            TransformFlowStepDefinition { Mode: "Content" } transform => ContentContractFor(transform.Name)?.Input?.Content,
            TransformFlowStepDefinition transform => transform.FunctionInputSchema,
            ForeachArtifactsFlowStepDefinition => ArtifactTransformContracts.Input,
            AgentFlowStepDefinition agent => agent.Agent.InputSchema ?? (ReadOnly ? null : ResolveAgent(agent.Agent)?.InputSchema),
            ToolFlowStepDefinition tool => EffectiveToolInput(tool).Schema,
            FlowCallStepDefinition call => call.Flow.InputSchema ?? FlowVersion(call)?.InputSchema,
            OutputFlowStepDefinition output => output.Schema,
            _ => null
        } : ResolveStepOutputSchema(step);
    }
    private async Task InspectPortAsync(string name, string port)
    {
        var step = Editor.State.Resource?.Definition.Steps.FirstOrDefault(value => value.Name == name);
        if (step is null) return;
        // Fetch exact nested version for this inspection without changing selection or the graph.
        JsonElement? schema;
        if (step is FlowCallStepDefinition call && !(ReadOnly && (port == "input" ? call.Flow.InputSchema is not null : call.Flow.OutputSchema is not null)))
        {
            var versions = await Resources.GetFlowVersionsAsync(ResolveFlowScope(call.Flow), call.Flow.Namespace ?? Namespace, call.Flow.ResourceId, cancellation.Token);
            var version = ResolveFlowVersion(call, versions);
            var named = version?.NamedOutputs.FirstOrDefault(output => output.Name == port);
            schema = port == "input" ? version?.InputSchema : named is not null ? named.Schema : port is "completed" or "success" or "output" ? version?.OutputSchema : null;
        }
        else schema = PortSchema(step, port);
        if (step is TransformFlowStepDefinition { Mode: "Content" } contentStep && ContentContractFor(contentStep.Name) is { } contract)
        {
            portInspection = new(name, port, T("DataContractMode.Fixed"), string.Empty)
            { Content = port == "input" ? contract.Input : contract.Output };
            await InvokeAsync(StateHasChanged);
            return;
        }
        var artifact = step as ForeachArtifactsFlowStepDefinition;
        var (label, inheritedTool) = PortSource(step, port, schema);
        portInspection = new(name, port, label, JsonSerializer.Serialize(new
        {
            source = Editor.State.PublishedVersion is not null ? "published-definition" : "draft-definition",
            reference = inheritedTool is not null ? JsonSerializer.SerializeToElement(inheritedTool) : step switch
            {
                AgentFlowStepDefinition agent => JsonSerializer.SerializeToElement(agent.Agent),
                ToolFlowStepDefinition tool => JsonSerializer.SerializeToElement(tool.Tool),
                FlowCallStepDefinition flow => JsonSerializer.SerializeToElement(flow.Flow),
                _ => (JsonElement?)null
            },
            envelopeSchema = schema,
            artifactDataContract = artifact is not null && port != "input" ? artifact.OutputContract : null,
            artifactContent = artifact is null ? null : port is "input" or "process" ? T("ArtifactInputContentContract") : T("ArtifactOutputContentContract"),
            mediaType = artifact is not null && port is "result" or "completed" ? artifact.OutputMediaType : null,
            maximumArtifacts = artifact?.MaximumArtifacts,
            maximumContentBytes = artifact?.MaximumContentBytes,
            maximumOutputBytes = artifact?.MaximumOutputBytes,
            mapping = step switch
            {
                AgentFlowStepDefinition agent => agent.InputMapping,
                ToolFlowStepDefinition tool => tool.ArgumentsMapping,
                FlowCallStepDefinition flow => flow.InputMapping,
                TransformFlowStepDefinition transform => transform.Mapping,
                ForeachArtifactsFlowStepDefinition transform => port == "input" ? transform.ArtifactsMapping : port == "process" ? transform.ProcessingInputMapping : transform.ResultMapping,
                OutputFlowStepDefinition output => output.OutputMapping,
                _ => null
            },
            origin = inheritedTool?.ResourceId ?? step switch
            {
                AgentFlowStepDefinition agent => agent.Agent.ResourceId,
                ToolFlowStepDefinition tool => tool.Tool.ResourceId,
                FlowCallStepDefinition flow => flow.Flow.ResourceId,
                _ => step.Name
            }
        }, PortJson));
        await InvokeAsync(StateHasChanged);
    }
    private void ClosePortInspection() => portInspection = null;
    private void PortInspectionKeyDown(KeyboardEventArgs args) { if (args.Key == "Escape") ClosePortInspection(); }
}
