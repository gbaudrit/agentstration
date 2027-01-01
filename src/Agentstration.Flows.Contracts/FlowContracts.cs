using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Flows.Contracts;

public sealed record CreateFlowRequest(string Name, string? Description, string Version, bool Enabled, FlowDefinition Definition, IReadOnlyDictionary<string, string>? Configuration = null)
{
    public ResourceMetadata? Metadata { get; init; }
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ScopeRef { get; init; }
    public string? DisplayName { get; init; }
}
public sealed record UpdateFlowRequest(string? Description, string Version, bool Enabled, FlowDefinition Definition, IReadOnlyDictionary<string, string>? Configuration = null)
{
    public string? ExpectedMetadataETag { get; init; }
    public string? DisplayName { get; init; }
}
public sealed record CreateFlowVersionRequest(string Version, bool Activate = true);
public sealed record FlowResponse(string Id, string Name, string? Description, string Version, bool Enabled, string? ActiveVersion, FlowDefinition Definition, IReadOnlyDictionary<string, string> Configuration, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, FlowGraphDefinition? Graph = null)
{
    public ResourceMetadata Metadata { get; init; } = new();
    public string MetadataETag { get; init; } = string.Empty;
    public Guid? Uid { get; init; }
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ScopeRef { get; init; }
    public string? DisplayName { get; init; }
    public ResourceGovernance Governance { get; init; } = ResourceGovernance.User;
}
public sealed record FlowSummaryResponse(string Id, string Name, string? Description, FlowKind FlowKind, string Version, bool Enabled, string? ActiveVersion, DateTimeOffset UpdatedAt)
{
    public ResourceMetadata Metadata { get; init; } = new();
    public string MetadataETag { get; init; } = string.Empty;
    public string? PublishedVersion { get; init; }
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ScopeRef { get; init; }
    public string? DisplayName { get; init; }
    public ResourceGovernance Governance { get; init; } = ResourceGovernance.User;
}
public sealed record FlowVersionResponse(string FlowId, string Version, string? Description, FlowDefinition Definition, IReadOnlyDictionary<string, string> Configuration, DateTimeOffset PublishedAt, FlowGraphDefinition? Graph = null, string? DefinitionHash = null, string? ReleaseNotes = null, IReadOnlyDictionary<string, SchemaBindingSnapshot>? SchemaBindings = null)
{
    public ResourceMetadata Metadata { get; init; } = new();
    public string MetadataETag { get; init; } = string.Empty;
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ScopeRef { get; init; }
    public ResourceGovernance Governance { get; init; } = ResourceGovernance.User;
}
public sealed record FlowPageResponse(IReadOnlyList<FlowSummaryResponse> Value, string? NextLink);
public sealed record CreateFlowRunRequest(JsonElement Input, string? Version = null, string? DeploymentResourceId = "local", FlowRunTrigger Trigger = FlowRunTrigger.Manual, string? CorrelationId = null, IReadOnlyDictionary<string, JsonElement>? Options = null)
{
    public ResourceScopeRef? DefinitionScopeRef { get; init; }
    public ResourceScopeRef? ExecutionScopeRef { get; init; }
    public bool? PersistToolArguments { get; init; }
    public bool? PersistToolResponses { get; init; }
    public bool PersistModelPrompt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PersistModelInputBeforeReplacement { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ModelInputOverrides? ModelInputOverrides { get; init; }
}
public sealed record FlowRunPageResponse(IReadOnlyList<FlowRun> Value, string? NextLink);
public sealed record FlowRunCausalityPageResponse(
    FlowRunCausalityOrigin Origin,
    IReadOnlyList<FlowRunCausalityNode> Value,
    int TotalCount,
    string? NextLink);
public sealed record SubmitInputResponseRequest(JsonElement Value);
public sealed record CreateFlowDraftRequest(string Name, string DisplayName, string? Description = null, IReadOnlyDictionary<string, string>? Configuration = null, string Template = "AgentRouting")
{
    public ResourceMetadata? Metadata { get; init; }
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ScopeRef { get; init; }
    public FlowTransformationTemplate? Transformation { get; init; }
}
public sealed record UpdateFlowDraftRequest(string DisplayName, string? Description, IReadOnlyDictionary<string, string>? Configuration, FlowGraphDefinition Definition, string UpdatedBy = "local-user")
{
    public string? ExpectedMetadataETag { get; init; }
}
public sealed record PublishFlowDraftRequest(string Version, string? ReleaseNotes = null, bool Activate = true);
public sealed record FlowDraftResponse(FlowDraft Value, string ETag)
{
    public ResourceMetadata Metadata { get; init; } = new();
    public string MetadataETag { get; init; } = string.Empty;
}
public sealed record FlowValidationResponse(bool IsValid, IReadOnlyList<FlowValidationIssue> Issues);
public sealed record FlowSourceResponse(string Source, string Format, long Revision);
public sealed record ReplaceFlowSourceRequest(string Source, string Format = "yaml", string UpdatedBy = "local-user");
