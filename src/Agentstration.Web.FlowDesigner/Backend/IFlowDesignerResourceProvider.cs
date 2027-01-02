using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Web.FlowDesigner.Backend;

public sealed record FlowDesignerFunction(string DisplayName, Agentstration.Functions.Contracts.ResolvedTransformationFunction Function)
{
    public string? Description { get; init; }
    public bool IsBuiltIn { get; init; }
}

public sealed record FlowDesignerAgent(string Name, string DisplayName, ResourceScopeRef ScopeRef)
{
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public Agentstration.Schemas.DataContractDefinition? OutputContract { get; init; }
    public IReadOnlyCollection<string> AuthorizedToolIds { get; init; } = [];
    public IReadOnlyDictionary<string, bool>? ToolCallPolicies { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public JsonElement? InputSchema { get; init; }
    public SchemaVersionReference? InputSchemaReference { get; init; }
}
public sealed record FlowDesignerFlow(string Name, string DisplayName, ResourceNamespace Namespace, ResourceScopeRef ScopeRef, string? ActiveVersion);
public sealed record FlowDesignerOutput(string Name, string? DisplayName, FlowOutputOutcome Outcome, JsonElement? Schema);
public sealed record FlowDesignerFlowVersion(string Version, JsonElement? InputSchema, JsonElement? OutputSchema, IReadOnlyList<FlowDesignerOutput>? Outputs = null, SchemaVersionReference? InputSchemaReference = null)
{
    public IReadOnlyList<FlowDesignerOutput> NamedOutputs { get; init; } = Outputs ?? [];
    public bool Selectable { get; init; } = true;
}
public sealed record FlowDesignerTool(
    string Name,
    string DisplayName,
    ResourceNamespace Namespace,
    JsonElement InputSchema,
    JsonElement? OutputSchema,
    bool Enabled,
    bool Available,
    bool RequiresApproval,
    ResourceScopeRef ScopeRef)
{
    public SchemaVersionReference? InputSchemaReference { get; init; }
    public string? UpstreamAgentInstructions { get; init; }
}
public sealed record FlowDesignerSchemaVersion(
    string Name,
    string DisplayName,
    ResourceNamespace Namespace,
    ResourceScopeRef ScopeRef,
    string Version,
    string Format,
    string? Dialect,
    JsonElement Content);

public interface IFlowDesignerResourceProvider
{
    Task<IReadOnlyList<FlowAgentConstraintTool>> GetAgentConstraintToolsAsync(FlowResourceReference agent, ResourceNamespace ns, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FlowAgentConstraintTool>>([]);

    Task<IReadOnlyList<FlowCollectionSourceChoice>> GetCollectionSourcesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FlowCollectionSourceChoice>>([]);

    Task<FlowContentAnalysis?> AnalyzeContentContractsAsync(FlowContentAnalysisRequest request, CancellationToken ct) => Task.FromResult<FlowContentAnalysis?>(null);

    Task<IReadOnlyList<FlowDesignerFunction>> GetFunctionsAsync(ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<FlowDesignerFunction>>([]);
    Task<IReadOnlyList<FlowDesignerAgent>> GetAgentsAsync(ResourceScopeRef contextScope, CancellationToken cancellationToken);
    Task<IReadOnlyList<FlowDesignerFlow>> GetFlowsAsync(ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<FlowDesignerFlow>>([]);
    Task<IReadOnlyList<FlowDesignerFlowVersion>> GetFlowVersionsAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<FlowDesignerFlowVersion>>([]);
    Task<IReadOnlyList<FlowDesignerFlowVersion>> GetFlowVersionHistoryAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, CancellationToken cancellationToken) =>
        GetFlowVersionsAsync(scopeRef, @namespace, name, cancellationToken);
    Task<FlowDesignerFlowVersion?> GetExactFlowVersionAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace, string name, string version, CancellationToken cancellationToken) =>
        Task.FromResult<FlowDesignerFlowVersion?>(null);
    Task<IReadOnlyList<FlowDesignerTool>> GetToolsAsync(ResourceScopeRef contextScope, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<FlowDesignerTool>>([]);
    Task<IReadOnlyList<FlowDesignerSchemaVersion>> GetSchemaVersionsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<FlowDesignerSchemaVersion>>([]);
    Task<FlowDesignerSchemaVersion?> GetExactSchemaVersionAsync(SchemaVersionReference reference, CancellationToken cancellationToken) =>
        Task.FromResult<FlowDesignerSchemaVersion?>(null);
    Task<SchemaFormatValidationResult> ValidateSchemaDefinitionAsync(
        ValidateSchemaDefinitionRequest request,
        CancellationToken cancellationToken) => Task.FromResult(SchemaFormatValidationResult.Valid);
    Task<SchemaFormatValidationResult> ValidateSchemaInstanceAsync(
        ValidateSchemaInstanceRequest request,
        CancellationToken cancellationToken) => Task.FromResult(SchemaFormatValidationResult.Valid);
}
