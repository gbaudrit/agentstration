using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Flows;

public sealed record RuntimeExecutionBinding
{
    public required string ParticipantId { get; init; }
    public required ResourceNamespace AgentNamespace { get; init; }
    public ResourceScopeRef? AgentScopeRef { get; init; }
    public Guid AgentUid { get; init; }
    public required string AgentResourceId { get; init; }
    public required long AgentGeneration { get; init; }
    public required string DeploymentId { get; init; }
    public required string RevisionId { get; init; }
    public Guid RevisionUid { get; init; }
    public string? DefinitionHash { get; init; }
    public required string RuntimeProfileName { get; init; }
    public ResourceNamespace RuntimeProfileNamespace { get; init; } = ResourceNamespace.Default;
    public required string ModelProfileName { get; init; }
}

public sealed record DurableRuntimeStateReference(
    string RuntimeType,
    string StateId,
    DateTimeOffset CreatedAt);

public sealed record InputResponse(
    DateTimeOffset ReceivedAt,
    JsonElement Value,
    string PrincipalId);

public sealed record InputRequest
{
    public bool TransientPayloads { get; init; }
    public string? TransientPayloadTicket { get; init; }
    public required ResourceScopeRef ScopeRef { get; init; }
    [JsonIgnore]
    public WorkspaceId WorkspaceId => ScopeRef.Kind == ResourceScopeKind.Workspace
        ? new WorkspaceId(ScopeRef.TargetId!.Value)
        : default;
    public required string Id { get; init; }
    public required string RunId { get; init; }
    public string? Source { get; init; }
    public required string RuntimeRequestId { get; init; }
    public required string Prompt { get; init; }
    public InputRequestType Type { get; init; } = InputRequestType.Text;
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public InputRequestStatus Status { get; init; } = InputRequestStatus.Pending;
    public IReadOnlyList<string> Options { get; init; } = [];
    public JsonElement? Schema { get; init; }
    public InputResponse? Response { get; init; }
}

public sealed record FlowTargetReference(
    FlowTargetKind Kind,
    string Id,
    string? Version = null,
    ResourceNamespace? Namespace = null,
    ResourceScopeRef? ScopeRef = null,
    Guid? ResourceUid = null,
    Guid? RevisionUid = null,
    string? DefinitionHash = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? InputSchema { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? OutputSchema { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DataContractDefinition? OutputContract { get; init; }
    // Resolution metadata for pinning graph steps. Direct targets already pin the Agent revision.
    [JsonIgnore] public IReadOnlyCollection<string>? AuthorizedToolIds { get; init; }
    [JsonIgnore] public IReadOnlyDictionary<string, bool>? ToolCallPolicies { get; init; }
    public ResourceAddress Resolve(ResourceNamespace ownerNamespace) =>
        ResourceAddress.Create(Namespace ?? ownerNamespace, Kind == FlowTargetKind.Agent ? "Agent" : "Flow", Id);
}
