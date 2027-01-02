using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Abstractions;

[JsonPolymorphic]
[JsonDerivedType(typeof(RuntimeGovernedModelText), "text")]
[JsonDerivedType(typeof(RuntimeGovernedModelReasoning), "reasoning")]
[JsonDerivedType(typeof(RuntimeGovernedModelToolCall), "toolCall")]
[JsonDerivedType(typeof(RuntimeGovernedModelToolResult), "toolResult")]
public abstract record RuntimeGovernedModelContent;
public sealed record RuntimeGovernedModelText(string Text) : RuntimeGovernedModelContent;
public sealed record RuntimeGovernedModelReasoning(string? Text, string? ProtectedData) : RuntimeGovernedModelContent
{
    public override string ToString() => nameof(RuntimeGovernedModelReasoning);
}
public sealed record RuntimeGovernedModelToolCall(string CallId, string Name, JsonElement Arguments) : RuntimeGovernedModelContent;
public sealed record RuntimeGovernedModelToolResult(string CallId, JsonElement Result) : RuntimeGovernedModelContent;
public sealed record RuntimeGovernedModelMessage(RuntimeMessageRole Role, IReadOnlyList<RuntimeGovernedModelContent> Contents);
public sealed record RuntimeGovernedModelTool(string Name, string? Description, JsonElement Parameters);

public sealed record RuntimeGovernedModelRequest(
    RuntimeExecutionAgentMaterial Agent,
    IReadOnlyList<RuntimeGovernedModelMessage> Messages,
    IReadOnlyList<RuntimeGovernedModelTool> Tools,
    RuntimeExecutionOptions Options,
    Guid TenantId,
    WorkspaceId WorkspaceId,
    Guid PrincipalId)
{
    public ExecutionDelegationEvidence? Delegation { get; init; }
    public IReadOnlyList<string> PreparedContext { get; init; } = [];
    public DateTimeOffset? ReferenceTimeUtc { get; init; }
    public RuntimeAssignmentId? AssignmentId { get; init; }
    public string? RunId { get; init; }
    public string? StepName { get; init; }
    public string? UpstreamAgentInstructions { get; init; }
    public Guid? TurnId { get; init; }
    public Guid? TurnAttemptId { get; init; }
    public Guid? StepExecutionId { get; init; }
    public bool AllowToolInputCapture { get; init; }
    public bool SuppressToolsDuringOutputCorrection { get; init; }
    public bool IsOutputCorrection { get; init; }
    public ResourceScopeRef ExecutionScopeRef { get; init; } = WorkspaceId.Value != Guid.Empty
        ? ResourceScopeRef.Workspace(WorkspaceId.Value)
        : TenantId != Guid.Empty
            ? ResourceScopeRef.Tenant(TenantId)
            : ResourceScopeRef.Instance;
}

public sealed record RuntimeInferenceMetrics(
    long? CachedInputTokens,
    long? EvaluatedInputTokens,
    long? InputEvaluationNanoseconds,
    long? GenerationNanoseconds,
    long? ModelLoadNanoseconds,
    long? TotalNanoseconds,
    long? FirstUsefulContentNanoseconds);

public sealed record RuntimeModelCall(
    Guid Id, string AgentName, Guid? TurnId, DateTimeOffset StartedAt, bool Succeeded,
    bool RequestedTools, bool ReceivedToolResults, AgentExecutionUsage Usage,
    string? Provider = null, string? Model = null)
{
    public Guid? TurnAttemptId { get; init; }
    public Guid? StepExecutionId { get; init; }
    public string? ParticipantId { get; init; }
    public Guid? AgentRevisionUid { get; init; }
    public string? ModelProfile { get; init; }
    public ModelOutputSelection? OutputFormat { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsOutputCorrection { get; init; }
    public RuntimeInferenceMetrics? InferenceMetrics { get; init; }
    public bool HasToolInput { get; init; }
    public bool HasPrompt { get; init; }
    public IReadOnlyList<Guid> RequestedToolCallIds { get; init; } = [];
    public IReadOnlyList<Guid> ReceivedToolCallIds { get; init; } = [];
}

public sealed record ModelOutputSelection(string Format, string? Reason = null,
    string? ContractOrigin = null, string? ContractDigest = null, string? MediaType = null, bool Strict = false);

public static class RuntimeToolCallIdentity
{
    public static Guid FromModelCallId(string value)
    {
        if (Guid.TryParse(value, out var parsed) && parsed != Guid.Empty) return parsed;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(value), hash);
        return new Guid(hash[..16]);
    }
}

public sealed record RuntimeGovernedModelResponse(
    IReadOnlyList<RuntimeGovernedModelContent> Contents,
    string? ModelId,
    string? FinishReason,
    int? InputTokens,
    int? OutputTokens,
    string? ProviderType = null,
    int? TotalTokens = null)
{
    public RuntimeInferenceMetrics? InferenceMetrics { get; init; }
}

public sealed record RuntimeGovernedModelUpdate(
    IReadOnlyList<RuntimeGovernedModelContent> Contents,
    string? ModelId,
    string? FinishReason,
    int? InputTokens,
    int? OutputTokens,
    string? ProviderType = null,
    int? TotalTokens = null)
{
    public RuntimeInferenceMetrics? InferenceMetrics { get; init; }
}

public sealed record RuntimeGovernedToolRequest(
    RuntimeExecutionAgentMaterial Agent,
    RuntimeExecutionToolMaterial Tool,
    Guid ToolCallId,
    Guid TurnId,
    Guid TurnAttemptId,
    Guid? StepExecutionId,
    Guid TenantId,
    WorkspaceId WorkspaceId,
    Guid PrincipalId,
    string RunId,
    JsonElement? Arguments,
    bool? PersistArguments)
{
    [System.Text.Json.Serialization.JsonIgnore] public ExecutionOriginEvidence? VerifiedOrigin { get; init; }
    public ExecutionDelegationEvidence? Delegation { get; init; }
    public RuntimeContextPreparationMaterial? ContextPreparation { get; init; }
    public Guid? InvocationRequestId { get; init; }
    public Guid? DeferredInvocationId { get; init; }
    public Guid? ModelToolCallId { get; init; }
    public ToolInvocationOwner? InvocationOwner { get; init; }
    public DateTimeOffset? RunDeadline { get; init; }
    public string? StepName { get; init; }
    public bool? PersistResponse { get; init; }
    public bool HasSecretInputs { get; init; }
    public bool TransientPayloads { get; init; }
    public ResourceScopeRef ExecutionScopeRef { get; init; } = WorkspaceId.Value != Guid.Empty
        ? ResourceScopeRef.Workspace(WorkspaceId.Value)
        : TenantId != Guid.Empty
            ? ResourceScopeRef.Tenant(TenantId)
            : ResourceScopeRef.Instance;
    public ResourceScopeRef? LogicalScopeRef { get; init; }
}

public sealed record RuntimeGovernedArtifact(
    Guid ArtifactId,
    string Name,
    string ContentType,
    long Length,
    byte[] Content);

public sealed record RuntimeFlowChildAdmission(string Step, string Purpose, int? Iteration, JsonElement Input);

// Evidence is scoped to the authority-issued step execution. Never retain the
// Tool payload or the admission diagnostic in a second execution journal.
public sealed record RuntimeFlowOperationReceipt(string InputDigest, string OutputDigest, string? ErrorCode)
{
    public const string RuntimeType = "awp-flow-operation";
    public static string Key(Guid executionId, string purpose, int? iteration) => $"{executionId:N}/{purpose}/{iteration}";

    public static string ChildFailureMessage(string step, string runId, string diagnostic) =>
        $"Child Flow call at step '{step}' of run '{runId}' failed: {diagnostic}";

    public static RuntimeFlowOperationReceipt Create(JsonElement input, JsonElement? output, string? errorCode = null) =>
        new(Digest(input), Digest(output), errorCode);

    private static string Digest(JsonElement? value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}

public sealed record RuntimeGovernedFlowToolRoute(
    string ToolSetName,
    ResourceNamespace ToolSetNamespace,
    string ToolSetVersion,
    string Capability,
    string Route);

public sealed record RuntimeGovernedFlowToolResult(
    JsonElement? Output,
    string ToolName,
    ResourceNamespace ToolNamespace,
    Guid ToolUid,
    long ToolGeneration,
    string ProviderName,
    ResourceNamespace ProviderNamespace,
    string ProviderType,
    string ExternalToolId,
    RuntimeGovernedFlowToolRoute? Route);

public sealed record RuntimeGovernedFlowArtifact(
    string ArtifactId,
    string FileName,
    string MediaType,
    string Kind = "staged",
    string? StorageFlowRunId = null,
    string? LocalArtifactId = null);

public sealed record RuntimeGovernedChildFlow(
    string RunId,
    string Status,
    JsonElement? Output,
    RuntimeRootFlowExecutionMaterial? Material = null)
{
    public string? FlowId { get; init; }
    public string? FlowNamespace { get; init; }
    public string? FlowVersion { get; init; }
    public string? OutputName { get; init; }
    public string? Outcome { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ErrorDetails { get; init; }
    public JsonElement? ErrorOrigin { get; init; }
}

public sealed record RuntimeProcessUnit(string Key, int Ordinal, string? Descriptor = null, int? TotalUnits = null);

public sealed class RuntimeGovernedOperationException(string code, string message, Exception? innerException = null)
    : Exception(message, innerException), IPublicToolDiagnostic
{
    public string Code { get; } = code;
    public bool IsPublicDiagnostic { get; init; }
    public string? RequiredToolId { get; init; }
    public DataContractFailure? ContractFailure { get; init; }
}

public sealed record RequiredToolCorrection(string Prompt, DateTimeOffset AvailableAt);

public sealed record FlowAgentConstraintReview(bool Accepted, string? Correction, string? ErrorCode, string? Candidate, JsonElement? Session)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DataContractFailure? ContractFailure { get; init; }
}

public interface IRuntimeWorkerOperationGateway
{
    Task<FlowAgentConstraintReview?> ReviewAgentConstraintsAsync(ResourceScopeRef scope, string runId, string step, Guid reviewId,
        string? candidate, JsonElement? session, CancellationToken ct) =>
        throw new RuntimeGovernedOperationException("agent_constraint_unavailable", "Agent constraints are unavailable.");

    Task ValidateAcceptedGraphAgentOutputAsync(ResourceScopeRef scope, string runId, string step, JsonElement? output,
        CancellationToken cancellationToken) =>
        throw new RuntimeGovernedOperationException("agent_constraint_unavailable", "Agent constraints are unavailable.");

    Task ValidateGraphToolInputAsync(RuntimeWorkerAssignment assignment, RuntimeRootFlowExecutionMaterial flow, string step,
        JsonElement arguments, CancellationToken cancellationToken) =>
        throw new RuntimeGovernedOperationException("required_tool_evidence_unavailable",
            "The path to the Graph Tool could not be verified.");

    Task<bool> IsWaitingForInputAsync(ResourceScopeRef scope, string runId, string stateId, CancellationToken cancellationToken)
        => Task.FromResult(false);

    Task ValidateFlowCompletionPathAsync(RuntimeWorkerAssignment assignment, RuntimeRootFlowExecutionMaterial flow,
        IReadOnlyDictionary<string, RuntimeAssignmentExecutionEvent> completed, RuntimeAssignmentExecutionEvent? terminal,
        RuntimeFlowChildAdmission? admission, CancellationToken cancellationToken) =>
        throw new RuntimeGovernedOperationException("required_tool_evidence_unavailable",
            "The completed path through the Flow could not be verified.");

    Task ValidateRequiredToolCallsAsync(ResourceScopeRef scopeRef, string runId, Guid? stepExecutionId,
        string? stepName, string agentRevisionId, IReadOnlyCollection<Guid> turnAttempts,
        IReadOnlyList<string> toolIds, CancellationToken cancellationToken) =>
        Task.FromException(new RuntimeGovernedOperationException("required_tool_evidence_unavailable",
            "Required Tool calls could not be verified."));

    Task<JsonElement> ProcessArtifactAsync(ResourceScopeRef executionScopeRef, WorkspaceId workspaceId,
        string flowRunId, string stepDefinitionId, int index, string action, JsonElement arguments,
        CancellationToken cancellationToken) => Task.FromException<JsonElement>(
            new RuntimeGovernedOperationException("artifact_processing_unavailable", "Artifact processing is unavailable."));
    Task<RuntimeGovernedModelResponse> InvokeModelAsync(RuntimeGovernedModelRequest request, CancellationToken cancellationToken);
    IAsyncEnumerable<RuntimeGovernedModelUpdate> StreamModelAsync(
        RuntimeGovernedModelRequest request,
        CancellationToken cancellationToken);
    void ValidateDeferredToolArguments(RuntimeExecutionToolMaterial tool, JsonElement arguments, bool redactPath = false) =>
        throw new RuntimeGovernedOperationException("deferred_tool_unavailable", "Deferred Tool validation is unavailable.");
    ValueTask<bool> CanReplayDeferredToolAsync(RuntimeExecutionMaterial material,
        RuntimeExecutionToolMaterial tool, JsonElement arguments, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);
    Task<JsonElement?> InvokeToolAsync(RuntimeGovernedToolRequest request, CancellationToken cancellationToken);
    Task<RuntimeGovernedFlowToolResult> DispatchGraphToolAsync(RuntimeRootFlowExecutionMaterial flow,
        RuntimeGraphToolPin pin, ToolInvocationOwner owner, JsonElement arguments, CancellationToken cancellationToken) =>
        throw new RuntimeExecutionMaterialException("deferred_flow_step_unsupported", "Durable Graph dispatch is unavailable.");
    Task<RuntimeGovernedFlowToolResult> InvokeFlowToolAsync(
        ResourceScopeRef executionScopeRef,
        WorkspaceId workspaceId,
        string flowRunId,
        string stepDefinitionId,
        JsonElement arguments,
        CancellationToken cancellationToken);
    Task<RuntimeGovernedFlowArtifact> CaptureFlowArtifactAsync(
        ResourceScopeRef executionScopeRef,
        WorkspaceId workspaceId,
        string flowRunId,
        string stepDefinitionId,
        string? fileName,
        string mediaType,
        JsonElement content,
        IReadOnlyDictionary<string, string> provenance,
        CancellationToken cancellationToken);
    Task CleanupFlowArtifactAsync(
        ResourceScopeRef executionScopeRef,
        WorkspaceId workspaceId,
        string flowRunId,
        string stepDefinitionId,
        RuntimeGovernedFlowArtifact artifact,
        CancellationToken cancellationToken);
    Task<RuntimeGovernedArtifact> StoreArtifactAsync(WorkspaceId workspaceId, RuntimeAssignmentId assignmentId,
        string name, string contentType, byte[] content, CancellationToken cancellationToken);
    Task<RuntimeGovernedArtifact?> GetArtifactAsync(WorkspaceId workspaceId, RuntimeAssignmentId assignmentId,
        Guid artifactId, CancellationToken cancellationToken);
    Task<RuntimeFlowCollectionPage> ReadCollectionPageAsync(ResourceScopeRef scope, WorkspaceId workspaceId,
        string ownerRunId, string stepName, int pageIndex, JsonElement arguments, CancellationToken token) =>
        throw new RuntimeGovernedOperationException("foreach_source_unavailable", "This authority cannot admit collection pages.");

    Task CloseProcessAsync(ResourceScopeRef scope, string ownerRunId, string stepName, CancellationToken token) =>
        Task.FromException(new RuntimeGovernedOperationException("process_unavailable", "Process admission is unavailable."));
    Task<RuntimeGovernedChildFlow> AdmitProcessUnitAsync(ResourceScopeRef scope, WorkspaceId workspaceId,
        string parentRunId, string stepName, Guid stepExecutionId, JsonElement input, string purpose,
        int? iteration, RuntimeProcessUnit? unit, CancellationToken token) =>
        CreateOrGetChildFlowAsync(scope, workspaceId, parentRunId, stepName, input, purpose, iteration, token);
    Task<RuntimeGovernedChildFlow> CreateOrGetChildFlowAsync(ResourceScopeRef executionScopeRef,
        WorkspaceId workspaceId, string parentRunId,
        string stepDefinitionId, JsonElement input, string purpose, int? iteration,
        CancellationToken cancellationToken);
}

public sealed record RuntimeFlowCollectionPage(int FirstOrdinal, IReadOnlyList<JsonElement> Items, bool IsLast);
