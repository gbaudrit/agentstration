using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Core;
using Agentstration.Schemas;

namespace Agentstration.Infrastructure.Runtime;

internal sealed class RuntimeFlowReferenceOutputContracts(IFlowRepository flows) : IRuntimeFlowReferenceOutputContracts
{
    public async Task<RuntimeFlowOutputPlan?> ResolveAsync(ResourceScopeRef scope, string runId, string? outputName,
        CancellationToken cancellationToken)
    {
        var stored = await flows.GetRunExactAsync(scope, runId, cancellationToken);
        // An input suspension ends the current attempt without a terminal result.
        if (stored?.Value is not { } run || run.Status == FlowRunStatus.WaitingForInput) return null;
        if (run.ContractContext?.ExpectedOutput is { } declared)
            return new(declared, run.FullResponseProcessorIds);
        var graph = run.DefinitionSnapshot.Graph;
        if (graph is null) return new(null, run.FullResponseProcessorIds);
        var outputs = graph.Steps.OfType<OutputFlowStepDefinition>()
            .Where(output => output.Outcome != FlowOutputOutcome.Error && (outputName is null || output.Name == outputName))
            .ToArray();
        var schema = outputs.Length == 1 ? graph.ResolveOutputSchema(outputs[0], out _) : graph.OutputSchema;
        return new(DataContracts.Declared(schema, "flow/output"), run.FullResponseProcessorIds);
    }

    public static bool RequiresBuffering(FlowRun run) =>
        run.FullResponseProcessorIds is { Count: > 0 } || HasOutputContract(run);

    public static bool HasOutputContract(FlowRun run) =>
        run.ContractContext?.ExpectedOutput is { Schema: not null }
        || run.ContractContext?.ExpectedOutput?.MediaType is { } mediaType && DataContracts.IsJsonMediaType(mediaType)
        || run.DefinitionSnapshot.Graph is { } graph && (graph.OutputSchema is not null
            || graph.GetOutputs().Any(output => output.Schema is not null && output.Outcome != FlowOutputOutcome.Error));
}
