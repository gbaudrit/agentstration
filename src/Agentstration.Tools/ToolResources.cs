using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.Tools;

public sealed record ToolTypeReference(string Extension, string Id);

public enum ToolProviderType { Aep, Mcp }
public enum McpToolProviderTransport { Stdio, StreamableHttp }

public sealed record AepToolProviderConfiguration
{
    public required ResourceReference Extension { get; init; }
}

public sealed record McpToolProviderConfiguration
{
    public bool Internal { get; init; }
    public McpToolProviderTransport Transport { get; init; } = McpToolProviderTransport.Stdio;
    public Uri? Endpoint { get; init; }
    public string? Command { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string? WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, string> EnvironmentReferences { get; init; } = new Dictionary<string, string>();
}

public sealed record ToolProviderDiscoveryState
{
    public DateTimeOffset? LastDiscoveryAt { get; init; }
    public string Status { get; init; } = "notDiscovered";
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public int ToolCount { get; init; }
    public IReadOnlyDictionary<string, bool> Capabilities { get; init; } = new Dictionary<string, bool>();
    public IReadOnlyDictionary<string, string> ServerMetadata { get; init; } = new Dictionary<string, string>();
}

public sealed record ToolProviderProperties
{
    public required string DisplayName { get; init; }
    public required ToolProviderType ProviderType { get; init; }
    public bool Enabled { get; init; } = true;
    public AepToolProviderConfiguration? Aep { get; init; }
    public McpToolProviderConfiguration? Mcp { get; init; }
    public ToolProviderDiscoveryState Discovery { get; init; } = new();
}

public sealed record ToolProviderResource : Resource
{
    public ToolProviderProperties Definition { get; init; } = null!;
}

public sealed record ToolDiscoveryState
{
    public bool Discovered { get; init; } = true;
    public bool Available { get; init; }
    public required DateTimeOffset FirstSeenAt { get; init; }
    public required DateTimeOffset LastSeenAt { get; init; }
}

public sealed record ToolSchema
{
    public required JsonElement Input { get; init; }
    public JsonElement? Output { get; init; }
}

public sealed record ToolResourceProperties
{
    public string? Version { get; init; }
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public ToolTypeReference? ToolType { get; init; }
    public bool Enabled { get; init; } = true;
    public bool RequiresApproval { get; init; }
    public IReadOnlyDictionary<string, JsonElement> Metadata { get; init; } = new Dictionary<string, JsonElement>();
    public ResourceReference? Provider { get; init; }
    public string? ExternalId { get; init; }
    public ToolDiscoveryState? Discovery { get; init; }
    public ToolSchema? Schema { get; init; }
    public ToolExecutionPolicy Execution { get; init; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpstreamAgentInstructions { get; init; }
}

public sealed record ToolResource : Resource
{
    public ToolResourceProperties Definition { get; init; } = null!;

    [JsonIgnore]
    public bool SupportsActivation => !Governance.IsManaged
        || Governance.ManagedBy?.Kind == ResourceManagementAuthorityKind.ExtensionInstallation
        && Definition.Discovery?.Discovered == true
        && Definition.Provider is { Name: not AgentstrationToolProvider.Name } provider
        && (provider.ScopeRef ?? ScopeRef) == ScopeRef
        && (provider.Namespace ?? Namespace) == Namespace
        && !string.IsNullOrWhiteSpace(Definition.ExternalId);
}

public sealed record ToolCategoryProperties
{
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<ResourceReference> Tools { get; init; } = [];
}

public sealed record ToolCategoryResource : Resource
{
    public ToolCategoryProperties Definition { get; init; } = null!;
}

public sealed record ToolCategoryMember(
    ResourceReference Reference,
    ToolResource? Tool,
    string State);

public static class ToolResourceIdentity
{
    public static string CatalogId(ResourceNamespace @namespace, string name) =>
        @namespace.IsDefault ? name : $"{@namespace.Value}/{name}";

    public static (ResourceNamespace Namespace, string Name) ParseCatalogId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var separator = value.IndexOf('/');
        return separator < 0
            ? (ResourceNamespace.Default, value)
            : (ResourceNamespace.Parse(value[..separator]), value[(separator + 1)..]);
    }
}

public static class ToolExecutionHookHandlers
{
    public const string Deny = "deny";
}

public sealed record ToolExecutionHookSelector
{
    public IReadOnlyList<string> Tools { get; init; } = [];
    public IReadOnlyList<string> Providers { get; init; } = [];
    public IReadOnlyList<string> Agents { get; init; } = [];
}

public sealed record ToolExecutionHookProperties
{
    public required string DisplayName { get; init; }
    public bool Enabled { get; init; } = true;
    public int Order { get; init; }
    public required string Handler { get; init; }
    public ToolExecutionHookSelector Selector { get; init; } = new();
    public IReadOnlyDictionary<string, JsonElement> Configuration { get; init; } = new Dictionary<string, JsonElement>();
}

public sealed record ToolExecutionHookResource : Resource
{
    public ToolExecutionHookProperties Definition { get; init; } = null!;
}

public sealed record DiscoveredToolDescriptor(
    string ExternalId,
    string DisplayName,
    string? Description,
    JsonElement InputSchema,
    JsonElement? OutputSchema,
    IReadOnlyDictionary<string, JsonElement> Metadata);

public sealed record ToolProviderDiscoveryResult(
    IReadOnlyCollection<DiscoveredToolDescriptor> Tools,
    IReadOnlyDictionary<string, bool> Capabilities,
    IReadOnlyDictionary<string, string> ServerMetadata);

public interface IToolProviderDiscovery
{
    bool Supports(ToolProviderType providerType);
    Task<ToolProviderDiscoveryResult> DiscoverAsync(ToolProviderResource provider, CancellationToken cancellationToken);
}

public sealed record AepToolDiscoveryInstallation(ScopedResourceAddress Registration,
    Guid RegistrationUid, long RegistrationGeneration, string RegistrationETag, string ExtensionId, string ExtensionVersion);

public sealed record ExactAepToolDiscovery(DiscoveredToolDescriptor Descriptor, string MappingDigest)
{
    public bool RequiresStoreProfile { get; init; }
}

/// <summary>Reads one authenticated contribution and its mapped MCP Tool without invoking it.</summary>
public interface IExactAepToolDiscovery
{
    Task<ExactAepToolDiscovery> DiscoverToolAsync(ToolProviderResource provider, AepToolDiscoveryInstallation installation,
        string contributionId, CancellationToken cancellationToken);
}

