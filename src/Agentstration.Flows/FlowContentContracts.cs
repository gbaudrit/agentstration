using Agentstration.Resources;

namespace Agentstration.Flows;

public sealed record FlowContentAnalysisRequest(ResourceScopeRef Consumer, ResourceNamespace Namespace, FlowGraphDefinition Graph);
public sealed record FlowContentAnalysis(FlowGraphDefinition Graph, IReadOnlyDictionary<string, SequenceStepContract> Functions)
{
    public IReadOnlyDictionary<string, Agentstration.Schemas.Contracts.SchemaBindingSnapshot> Outputs { get; init; } = new Dictionary<string, Agentstration.Schemas.Contracts.SchemaBindingSnapshot>();
}
