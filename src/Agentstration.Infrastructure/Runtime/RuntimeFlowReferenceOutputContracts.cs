using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Core;
using Agentstration.Schemas;

namespace Agentstration.Infrastructure.Runtime;

internal sealed class RuntimeFlowReferenceOutputContracts(IFlowRepository flows) : IRuntimeFlowReferenceOutputContracts
{
    public async Task<ResolvedDataContract?> ResolveAsync(ResourceScopeRef scope, string runId, string? outputName,
        CancellationToken cancellationToken)
    {
        var stored = await flows.GetRunExactAsync(scope, runId, cancellationToken);
        if (stored?.Value is not { } run) return null;
        if (run.ContractContext?.ExpectedOutput is { } declared) return declared;
        var graph = run.DefinitionSnapshot.Graph;
        if (graph is null) return null;
        var outputs = graph.Steps.OfType<OutputFlowStepDefinition>()
            .Where(output => output.Outcome != FlowOutputOutcome.Error && (outputName is null || output.Name == outputName))
            .ToArray();
        var schema = outputs.Length == 1 ? graph.ResolveOutputSchema(outputs[0], out _) : graph.OutputSchema;
        return DataContracts.Declared(schema, "flow/output");
    }

    public static bool RequiresBuffering(FlowRun run) =>
        run.ContractContext?.ExpectedOutput is { Schema: not null }
        || run.ContractContext?.ExpectedOutput?.MediaType is { } mediaType && DataContracts.IsJsonMediaType(mediaType)
        || run.DefinitionSnapshot.Graph is { } graph && (graph.OutputSchema is not null
            || graph.GetOutputs().Any(output => output.Schema is not null && output.Outcome != FlowOutputOutcome.Error));
}
