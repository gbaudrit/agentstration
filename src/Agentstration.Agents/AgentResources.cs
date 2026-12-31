using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Agents;

public static class AgentResourceKinds
{
    public const string Agent = "Agent";
    public const string AgentRevision = "AgentRevision";
    public const string AgentDeployment = "AgentDeployment";
}

public sealed record AgentToolSetSelection
{
    public required ResourceReference ToolSet { get; init; }
    public required string Version { get; init; }
    public IReadOnlyList<string> Members { get; init; } = [];
}

public record AgentProperties
{
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public string Handler { get; init; } = "prompt-agent";
    public required string Instructions { get; init; }
    public required ResourceReference ModelProfile { get; init; }
    public ResourceReference RuntimeProfile { get; init; } = new("maf-builtin", @namespace: ResourceNamespace.Default);
    public IReadOnlyList<ResourceReference> Tools { get; init; } = [];
    public IReadOnlyList<RuntimeToolFieldPresentation> ToolPresentations { get; init; } = [];
    // An absent entry delegates to the Flow, false explicitly permits an optional call, and true requires it.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, bool>? ToolCallPolicies { get; init; }
    public IReadOnlyList<AgentToolSetSelection> ToolSets { get; init; } = [];
    public IReadOnlyList<string> Behaviors { get; init; } = [];
    public IReadOnlyList<string> Middleware { get; init; } = [];
    public IReadOnlyList<string> ContextProviders { get; init; } = [];
    public IReadOnlyList<RuntimeKnowledgeRequirement> Knowledge { get; init; } = [];
    public IReadOnlyList<AgentPrivateStoreRequirement> PrivateStores { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement> Settings { get; init; } = new Dictionary<string, JsonElement>();
    public JsonElement? InputSchema { get; init; }
    public SchemaBinding? InputSchemaBinding { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public DataContractDefinition? OutputContract { get; init; }
    public SchemaBinding? OutputSchemaBinding { get; init; }
}

public sealed record ResolvedAgentToolSetAssignment
{
    public required Guid ToolSetUid { get; init; }
    public required ResourceScopeRef ToolSetScopeRef { get; init; }
    public required string ToolSetName { get; init; }
    public required ResourceNamespace ToolSetNamespace { get; init; }
    public required long ToolSetGeneration { get; init; }
    public required string Version { get; init; }
    public required string DefinitionHash { get; init; }
    public required IReadOnlyList<string> Members { get; init; }
}

public sealed record ResolvedResourceDependency(
    Guid Uid,
    ResourceScopeRef ScopeRef,
    ResourceNamespace Namespace,
    string Kind,
    string Name,
    long Generation,
    string? Version = null);

public sealed record AgentResource : Resource
{
    public AgentProperties Definition { get; init; } = null!;
}

public sealed record AgentDeploymentSpec
{
    public required string Environment { get; init; }
    public required string RuntimeProfileName { get; init; }
    public ResourceNamespace RuntimeProfileNamespace { get; init; } = ResourceNamespace.Default;
    public required AgentHostingMode HostingMode { get; init; }
}

public sealed record ResolvedAgentSpec
{
    public required Guid AgentUid { get; init; }
    public required string AgentName { get; init; }
    public required long Generation { get; init; }
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public required string Instructions { get; init; }
    public required ResourceReference ModelProfileRef { get; init; }
    public required IReadOnlyList<ResourceReference> ToolRefs { get; init; }
}

public enum AgentHostingMode { InProcess, SharedHost, DedicatedProcess, DedicatedContainer, RemoteEndpoint, FoundryHosted }
public enum OperationalState { Starting, Ready, Degraded, Suspended, Stopped, Unavailable }
public enum DesiredAgentState { Running, Stopped }
public enum AgentIdentityType { None, SystemAssigned, UserAssigned, External }

public sealed record AgentRevision : Resource
{
    public ResourceNamespace AgentNamespace { get; init; } = ResourceNamespace.Default;
    public required Guid AgentUid { get; init; }
    public required string AgentName { get; init; }
    public required long AgentVersion { get; init; }
    public required ResolvedAgentDefinition Definition { get; init; }
    public required string DefinitionHash { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required ProvisioningState ProvisioningState { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ModelProfileAdoptionSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ToolSetAdoptionSource { get; init; }

    public static string NameFor(string agentName, long generation, Guid? agentUid = null)
    {
        var name = $"{agentName}--{generation:000000}";
        return agentUid is { } uid ? $"{name}--{uid:N}" : name;
    }
}

public sealed record ResolvedAgentDefinition
{
    public required Guid AgentId { get; init; }
    public required string AgentKey { get; init; }
    public required string DisplayName { get; init; }
    public required string Description { get; init; }
    public required long AgentVersion { get; init; }
    public required string EffectiveInstructions { get; init; }
    public required string ModelProfileName { get; init; }
    public ResourceNamespace? ModelProfileNamespace { get; init; }
    public ResolvedResourceDependency? ModelProfilePin { get; init; }
    public required string RuntimeProfileName { get; init; }
    public ResourceNamespace RuntimeProfileNamespace { get; init; } = ResourceNamespace.Default;
    public ResolvedResourceDependency? RuntimeProfilePin { get; init; }
    public required IReadOnlyCollection<string> EffectiveToolNames { get; init; }
    public IReadOnlyList<RuntimeToolFieldPresentation> ToolPresentations { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, bool>? ToolCallPolicies { get; init; }
    public IReadOnlyCollection<ResolvedResourceDependency> ToolPins { get; init; } = [];
    public IReadOnlyCollection<ResolvedAgentToolSetAssignment> ToolSetAssignments { get; init; } = [];
    public required IReadOnlyCollection<string> MiddlewareIds { get; init; }
    public required IReadOnlyCollection<string> ContextProviderIds { get; init; }
    public IReadOnlyList<RuntimeKnowledgeRequirement> Knowledge { get; init; } = [];
    public IReadOnlyList<AgentPrivateStoreRequirement> PrivateStores { get; init; } = [];
    public required IReadOnlyCollection<string> Capabilities { get; init; }
    public required string Handler { get; init; }
    public required string DefinitionHash { get; init; }
    public JsonElement? InputSchema { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public DataContractDefinition? OutputContract { get; init; }
    public IReadOnlyDictionary<string, SchemaBindingSnapshot> SchemaBindings { get; init; }
        = new Dictionary<string, SchemaBindingSnapshot>(StringComparer.Ordinal);
}

public sealed record AgentDeployment : Resource
{
    public Guid? AgentUid { get; init; }
    public Guid? RevisionUid { get; init; }
    public IReadOnlyList<AgentDeploymentConfiguration> Configurations { get; init; } = [];
    public ResourceNamespace AgentNamespace { get; init; } = ResourceNamespace.Default;
    public required string RevisionName { get; init; }
    public string? AgentName { get; init; }
    public string? ModelProfileName { get; init; }
    public ResourceNamespace? ModelProfileNamespace { get; init; }
    public required string Environment { get; init; }
    public required string RuntimeProfileName { get; init; }
    public ResourceNamespace RuntimeProfileNamespace { get; init; } = ResourceNamespace.Default;
    public required AgentHostingMode HostingMode { get; init; }
    public required DesiredAgentState DesiredState { get; init; }
    public required ProvisioningState ProvisioningState { get; init; }
    public required OperationalState OperationalState { get; init; }
    public string? ObservedRevisionName { get; init; }
    public IReadOnlyDictionary<string, int> TrafficWeights { get; init; } = new Dictionary<string, int>();
    public string? LastError { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>An immutable assignment value retained atomically with its owning deployment.</summary>
public sealed record AgentDeploymentConfiguration(Guid Id, Guid AgentUid, Guid RevisionUid,
    ResourceScopeRef RevisionOwner, ResourceNamespace RevisionNamespace, string RevisionName,
    long AgentVersion, string DefinitionHash, string Environment, AgentDeploymentTarget Target,
    DateTimeOffset RecordedAt);

/// <summary>A declared execution destination, not evidence of a running host or Worker.</summary>
public sealed record AgentDeploymentTarget(string Id, string Name, string Kind = "worker-pool", string Runtime = "awp-worker");
