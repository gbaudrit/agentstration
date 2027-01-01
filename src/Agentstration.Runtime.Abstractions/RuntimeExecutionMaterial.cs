using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Abstractions;

public static class RuntimeExecutionMaterialVersions
{
    public const string V1 = "1.0";
    public const string CoordinatedProcesses = "1.1";
    public const string DurableGraph = "1.2";
    public const string DeferredSequentialFlow = "1.5";
    public const string DeferredGraph = "1.9";
    public const string DeferredGraphOutputCorrection = "1.10";
    public const string CollectionSources = "1.6";

    public const string AgentConstraints = "1.7";
    public const string OutputContractConstraints = "1.8";

    public static bool IsDeferredGraph(string version) => version is DeferredGraph or DeferredGraphOutputCorrection;
    public static bool SupportsCollections(string version) => version is CollectionSources or AgentConstraints or OutputContractConstraints;
    public static bool SupportsAgentConstraints(string version) => version == AgentConstraints || SupportsOutputCorrection(version);
    public static bool SupportsOutputCorrection(string version) => version is OutputContractConstraints or DeferredGraphOutputCorrection;
    public static bool SupportsGraphRecovery(string version) => version == DurableGraph || IsDeferredGraph(version) || SupportsCollections(version);
}

public sealed record RuntimeToolExecutionPolicy(bool Deferred, TimeSpan AttemptTimeout, TimeSpan TotalTimeout)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public RetryPolicy? ModelCorrection { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public RetryPolicy? TechnicalRetry { get; init; }

    public static bool IsTransientToolFailure(string? code) =>
        code is "provider_unavailable" or "tool_unavailable" or "tool_definition_timed_out" or "deferred_tool_timed_out";
}

public sealed record RuntimeExecutionToolMaterial(
    string Id,
    ResourceNamespace Namespace,
    string Name,
    string? Description,
    JsonElement InputSchema,
    JsonElement? OutputSchema,
    bool RequiresApproval,
    string? ProviderId,
    ResourceNamespace? ProviderNamespace,
    string? ExternalId)
{
    public ResourceScopeRef? ScopeRef { get; init; }
    public Guid? Uid { get; init; }
    public long? Generation { get; init; }
    public ResourceScopeRef? ProviderScopeRef { get; init; }
    public Guid? ProviderUid { get; init; }
    public long? ProviderGeneration { get; init; }
    public RuntimeToolExecutionPolicy? Execution { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public RuntimeBoundToolExposure? BoundExposure { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public RuntimeKnowledgeDataSource? KnowledgeDataSource { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool UsesDataSourceQueryCursor { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? CanonicalToolId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool RequiresBoundApproval => RequiresApproval && CanonicalToolId is not null;
}

public sealed record RuntimeExecutionAgentMaterial(
    string MaterialId,
    string ParticipantId,
    Guid AgentId,
    string AgentName,
    long Generation,
    string RevisionId,
    string DefinitionHash,
    string Handler,
    string DisplayName,
    string Description,
    string Instructions,
    string ModelProfileName,
    ResourceNamespace ModelProfileNamespace,
    IReadOnlyList<RuntimeExecutionToolMaterial> Tools)
{
    public ResourceNamespace AgentNamespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? AgentScopeRef { get; init; }
    public ResourceScopeRef? ModelProfileScopeRef { get; init; }
    public Guid RevisionUid { get; init; }
    public JsonElement? InputSchema { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public DataContractDefinition? OutputContract { get; init; }
    public IReadOnlyDictionary<string, bool>? ToolCallPolicies { get; init; }
    public string RuntimeProfileName { get; init; } = string.Empty;
    public ResourceNamespace RuntimeProfileNamespace { get; init; } = ResourceNamespace.Default;
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyDictionary<string, string>? RoutedStepInstructions { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public RuntimeModelOutputContract? ModelOutputContract { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyDictionary<string, RuntimeModelOutputContract>? RoutedModelOutputContracts { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public SchemaContractEvidence? PublishedInputSchema { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public SchemaContractEvidence? PublishedOutputSchema { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool IsOrchestrationParticipant { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool HasInformationBindings { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<RuntimeContextPreparationMaterial> ContextPreparations { get; init; } = [];

    public ResolvedDataContract? ResolveModelOutput(string? stepName)
    {
        var resolved = ModelOutputContract;
        if (RoutedModelOutputContracts is { } routed && (stepName is null || !routed.TryGetValue(stepName, out resolved)))
            throw new RuntimeGovernedOperationException("execution_coordinate_invalid", "The model call has no resolved Agent step contract context.");
        if (resolved?.Failure is { } failure)
            throw new RuntimeGovernedOperationException(failure.Code ?? "data_contract_unresolved", "The Agent output contract could not be resolved.")
            { ContractFailure = failure };
        return resolved?.Contract;
    }
}

public sealed record RuntimeModelOutputContract(ResolvedDataContract? Contract, DataContractFailure? Failure = null);

public sealed record RuntimeContextPreparationMaterial(string Name, string Digest, RuntimeExecutionToolMaterial Tool,
    JsonElement Arguments, string OutputPointer, int MaximumBytes)
{
    [System.Text.Json.Serialization.JsonIgnore] public string? ProducerDigest { get; init; }
}

public abstract record RuntimeExecutionMaterial(
    string MaterialId,
    string SchemaVersion,
    string Digest,
    RuntimeAssignmentTargetKind TargetKind,
    WorkspaceId WorkspaceId,
    Guid TenantId,
    Guid PrincipalId,
    string RunId)
{
    [System.Text.Json.Serialization.JsonIgnore] public ExecutionOriginEvidence? VerifiedOrigin { get; init; }
    public ResourceScopeRef ScopeRef { get; init; } = WorkspaceId.Value == Guid.Empty
        ? ResourceScopeRef.Instance
        : ResourceScopeRef.Workspace(WorkspaceId.Value);
    public ResourceScopeRef? LogicalScopeRef { get; init; }
}

public sealed record RuntimeDirectAgentExecutionMaterial(
    string MaterialId,
    string SchemaVersion,
    string Digest,
    WorkspaceId WorkspaceId,
    Guid TenantId,
    Guid PrincipalId,
    string RunId,
    RuntimeRunInput Input,
    RuntimeExecutionOptions Execution,
    RuntimeExecutionAgentMaterial Agent)
    : RuntimeExecutionMaterial(MaterialId, SchemaVersion, Digest, RuntimeAssignmentTargetKind.RuntimeRun, WorkspaceId, TenantId, PrincipalId, RunId)
{
    public DateTimeOffset? RunDeadline { get; init; }
    public IReadOnlyList<string> DeferredToolIds { get; init; } = [];
    public RuntimeDeferredToolResume? DeferredResume { get; init; }
}

public sealed record RuntimeRootFlowExecutionMaterial(
    string MaterialId,
    string SchemaVersion,
    string Digest,
    WorkspaceId WorkspaceId,
    Guid TenantId,
    Guid PrincipalId,
    string RunId,
    string FlowId,
    string FlowNamespace,
    string FlowVersion,
    string FlowDefinitionHash,
    JsonElement Input,
    JsonElement Definition,
    IReadOnlyList<RuntimeExecutionAgentMaterial> Agents,
    RuntimeFlowResumeMaterial? Resume = null,
    string? RootFlowRunId = null,
    string? ParentFlowRunId = null,
    string? CorrelationId = null,
    TimeSpan OrchestrationTimeout = default)
    : RuntimeExecutionMaterial(MaterialId, SchemaVersion, Digest, RuntimeAssignmentTargetKind.FlowRun, WorkspaceId, TenantId, PrincipalId, RunId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? CompletedGraphSteps { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ContextParticipants { get; init; }
        = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, string> UpstreamAgentInstructions { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);
    [JsonIgnore] public bool RequiresGraphEvidence { get; init; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> StepRequiredToolCalls { get; init; }
        = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
    public string? FlowScopeRef { get; init; }
    public RuntimeDeferredToolResume? DeferredResume { get; init; }
    public string? ActiveGraphStep { get; init; }
    public DateTimeOffset? DeferredWorkflowDeadline { get; init; }
    public DateTimeOffset? RunDeadline { get; init; }
    public bool? PersistToolArguments { get; init; }
    public bool? PersistToolResponses { get; init; }
    public bool PersistModelPrompt { get; init; }
    public bool HasSecretInputs { get; init; }
    public InvocationDataContracts? ContractContext { get; init; }
    public JsonElement? ProcessOrigin { get; init; }
}

public sealed record RuntimeFlowResumeMaterial(
    string RuntimeType,
    string StateId,
    string InputRequestId,
    string RuntimeRequestId,
    string Prompt,
    string InputType,
    IReadOnlyList<string> Options,
    string? Source,
    JsonElement Response,
    DateTimeOffset RespondedAt,
    string PrincipalId);

public sealed record RuntimeFlowStepMaterial(
    string FlowRunId,
    string FlowVersion,
    string FlowDefinitionHash,
    string StepDefinitionId,
    string StepName,
    string StepType,
    int DefinitionPosition);

public interface IRuntimeExecutionMaterialResolver
{
    Task<IReadOnlyList<RuntimeToolReference>> ResolveDeferredToolsAsync(ResolvedRuntimeAgent agent, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RuntimeToolReference>>([]);

    Task<RuntimeExecutionMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken);

    /// <summary>Revalidate the assigned Run's protected origin and current authority for a checkpoint or Artifact.</summary>
    Task ValidateAccessAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken) =>
        ResolveAsync(assignment, cancellationToken);

    Task<RuntimeRootFlowExecutionMaterial> ResolveFlowRunAsync(
        RuntimeWorkerAssignment assignment,
        string flowRunId,
        CancellationToken cancellationToken) =>
        Task.FromException<RuntimeRootFlowExecutionMaterial>(new RuntimeExecutionMaterialException(
            "flow_material_unsupported", "The execution material resolver does not support child Flows."));
    Task<RuntimeFlowStepMaterial> ResolveStepAsync(
        RuntimeWorkerAssignment assignment,
        string flowRunId,
        string flowVersion,
        string flowDefinitionHash,
        string stepDefinitionId,
        CancellationToken cancellationToken);
}

public sealed class RuntimeExecutionMaterialException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
