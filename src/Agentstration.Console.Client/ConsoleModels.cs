using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Models;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Web.Components.Models;
using Agentstration.Work;

namespace Agentstration.Web.Console;

public sealed record AgentSummary(string Id, string Name, string Type, string Version, string Status, IReadOnlyList<string> Capabilities, string Runtime, DateTimeOffset LastActivity, string ModelProfile = "Not configured")
{
    public bool IsManaged { get; init; }
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ScopeRef { get; init; }
    public ResourceNamespace ModelProfileNamespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ModelProfileScopeRef { get; init; }
    public string? DeploymentId { get; init; }
    public Agentstration.Schemas.DataContractDefinition? OutputContract { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public JsonElement? InputSchema { get; init; }
    public SchemaVersionReference? InputSchemaReference { get; init; }
    public IReadOnlyCollection<string> DirectToolIds { get; init; } = [];
    public IReadOnlyList<Agentstration.Agents.AgentToolSetSelection> ToolSets { get; init; } = [];
    public IReadOnlyDictionary<string, bool>? ToolCallPolicies { get; init; }
    public ResourceAddress ModelProfileAddress => ResourceAddress.Create(ModelProfileNamespace, ModelResourceKinds.ModelProfile, ModelProfile);
    public string? DeploymentUrl => DeploymentId is null ? null : ConsoleResourceUrls.Deployment(Namespace, DeploymentId);
    public string DetailsUrl => ConsoleResourceUrls.Agent(Namespace, Id, ScopeRef);
}
public sealed record AgentSummaryPage(IReadOnlyList<AgentSummary> Items, bool HasMore, bool DeploymentWindowComplete);
public sealed record ResourceSnapshot<T>(T Value, string ETag);
public sealed record DeploymentSummary(
    string Id,
    string Agent,
    string Namespace,
    string Status,
    string DesiredState,
    string HostingMode,
    string Environment,
    string RuntimeProfile,
    string Revision,
    string? ObservedRevision,
    DateTimeOffset UpdatedAt,
    string? Error = null);
public sealed record WorkSummary(Guid Id, string Title, string Type, string Status, string Priority, string Owner, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed record FlowSummary(string Id, string Name, string Kind, string Version, string Status, int Steps, int ActiveExecutions, DateTimeOffset UpdatedAt)
{
    public string? PublishedVersion { get; init; }
    public bool IsManaged { get; init; }
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ScopeRef { get; init; }
    public string? ActiveVersion { get; init; }
    public ResourceMetadata Metadata { get; init; } = new();
    public string MetadataETag { get; init; } = string.Empty;
    public string DetailsUrl => ConsoleResourceUrls.Flow(new FlowId(Id, Namespace), ScopeRef);
}

public sealed record FlowSummaryPage(IReadOnlyList<FlowSummary> Items, bool HasMore);

public static class ConsoleResourceUrls
{
    public static string WithOwnerScope(string url, ResourceScopeRef? scopeRef)
    {
        if (scopeRef is not { } owner) return url;
        var question = url.IndexOf('?');
        var query = question < 0 ? new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>()
            : Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(url[question..].Split('#')[0]);
        var additions = new Dictionary<string, string?>();
        if (!query.ContainsKey("scopeRef")) additions["scopeRef"] = owner.Value;
        if (!query.ContainsKey("context")) additions["context"] = owner.Value;
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(url, additions);
    }

    public static string Resource(string collection, string name, ResourceNamespace @namespace, ResourceScopeRef? scopeRef, ResourceScopeRef? contextScopeRef = null)
    {
        var path = $"{collection}/{Uri.EscapeDataString(name)}?namespace={Uri.EscapeDataString(@namespace.Value)}";
        return scopeRef is { } owner
            ? $"{path}&scopeRef={Uri.EscapeDataString(owner.Value)}&context={Uri.EscapeDataString((contextScopeRef ?? owner).Value)}"
            : path;
    }

    public static string Agent(
        ResourceNamespace @namespace,
        string name,
        ResourceScopeRef? scopeRef = null,
        ResourceScopeRef? contextScopeRef = null,
        string? returnUrl = null)
    {
        var path = @namespace.IsDefault
            ? $"/agents/{Uri.EscapeDataString(name)}"
            : $"/namespaces/{Uri.EscapeDataString(@namespace.Value)}/agents/{Uri.EscapeDataString(name)}";
        var query = new List<string>();
        if (scopeRef is not null) query.Add($"scopeRef={Uri.EscapeDataString(scopeRef.Value.Value)}");
        if (contextScopeRef is not null) query.Add($"context={Uri.EscapeDataString(contextScopeRef.Value.Value)}");
        if (!string.IsNullOrWhiteSpace(returnUrl)) query.Add($"returnUrl={Uri.EscapeDataString(returnUrl)}");
        return query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
    }

    public static string? LocalReturnUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value, UriKind.Relative, out _)
            || !value.StartsWith('/')
            || value.StartsWith("//", StringComparison.Ordinal)
            || value.Contains('\\'))
            return null;
        return value;
    }

    public static string Deployment(ResourceNamespace @namespace, string name) =>
        $"/deployments#deployment-{Uri.EscapeDataString(@namespace.Value)}-{Uri.EscapeDataString(name)}";

    public static string Flow(FlowId id, ResourceScopeRef? scopeRef = null)
    {
        var path = id.Namespace.IsDefault
            ? $"/flows/{Uri.EscapeDataString(id.Value)}"
            : $"/namespaces/{Uri.EscapeDataString(id.Namespace.Value)}/flows/{Uri.EscapeDataString(id.Value)}";
        return scopeRef is null ? path : $"{path}?scopeRef={Uri.EscapeDataString(scopeRef.Value.Value)}";
    }

    public static string Entry(EntryId id) => id.Namespace.IsDefault
        ? $"/entries/{Uri.EscapeDataString(id.Value)}"
        : $"/namespaces/{Uri.EscapeDataString(id.Namespace.Value)}/entries/{Uri.EscapeDataString(id.Value)}";

    public static string ModelProfile(ResourceAddress address, ResourceScopeRef? scopeRef = null)
    {
        var path = $"/modelprofiles/{Uri.EscapeDataString(address.Name)}";
        var query = new List<string>();
        if (!address.Namespace.IsDefault) query.Add($"namespace={Uri.EscapeDataString(address.Namespace.Value)}");
        if (scopeRef is not null) query.Add($"scopeRef={Uri.EscapeDataString(scopeRef.Value.Value)}");
        return query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
    }

    public static string Model(ResourceAddress address, ResourceScopeRef? contextScopeRef = null)
    {
        var path = $"/models/{Uri.EscapeDataString(address.Name)}";
        var query = new List<string>();
        if (!address.Namespace.IsDefault) query.Add($"namespace={Uri.EscapeDataString(address.Namespace.Value)}");
        // A static/prerendered link must not depend on the shell's location
        // handler being attached before the user follows it.
        if (contextScopeRef is not null) query.Add($"context={Uri.EscapeDataString(contextScopeRef.Value.Value)}");
        return query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
    }

    public static string RuntimeProfile(ResourceAddress address)
    {
        var path = $"/runtimeprofiles/{Uri.EscapeDataString(address.Name)}";
        return $"{path}?namespace={Uri.EscapeDataString(address.Namespace.Value)}";
    }
}
public sealed record ExecutionSummary(string Id, string Agent, string? Flow, Guid? WorkItemId, string Status, DateTimeOffset StartedAt, TimeSpan? Duration, string? Result, string? Error)
{
    public long? TotalTokens { get; init; }
    public string? Version { get; init; }
    public ResourceScopeRef? ExecutionScopeRef { get; init; }
}
public sealed record ManagementSummary(int Agents, int Configurations, int Revisions, int Policies, string DesiredState);
public sealed record PlatformSnapshot
{
    public required string Status { get; init; }
    public int DefinedAgents { get; init; }
    public int DefinedFlows { get; init; }
    public int ConfiguredExtensions { get; init; }
    public int ReadyDeployments { get; init; }
    public int DesiredDeployments { get; init; }
    public int RunningRuntimeRuns { get; init; }
    public int RunningTasks { get; init; }
    public int ActionRequiredTasks { get; init; }
    public int FailedTasks { get; init; }
    public int CompletedTasksLast24Hours { get; init; }
    public int EnabledFlows { get; init; }
    public int RunningFlowRuns { get; init; }
    public int WaitingForInputFlowRuns { get; init; }
    public int EnabledTriggers { get; init; }
    public int FailedTriggers { get; init; }
    public int ReadyModelProviders { get; init; }
    public int UnavailableModelProviders { get; init; }
    public int AttentionCount { get; init; }
    public IReadOnlyList<ComponentHealth> AttentionItems { get; init; } = [];
    public IReadOnlyList<ComponentHealth> Sources { get; init; } = [];
}
public sealed record DashboardMetric(
    string Value,
    string? Detail,
    UiStatus Status,
    string? DetailResourceKey = null,
    IReadOnlyList<object>? DetailArguments = null);
public sealed record PlatformDashboardLoad(
    Task<DashboardMetric> DefinedAgents,
    Task<DashboardMetric> DefinedFlows,
    Task<DashboardMetric> ConfiguredExtensions,
    Task<DashboardMetric> ReadyDeployments,
    Task<DashboardMetric> RuntimeRuns,
    Task<DashboardMetric> RunningTasks,
    Task<DashboardMetric> NeedsAttention,
    Task<DashboardMetric> FlowRuns,
    Task<DashboardMetric> EnabledTriggers,
    Task<DashboardMetric> ModelProviders,
    Task<PlatformSnapshot> Snapshot);
public sealed record ComponentHealth(string Name, string Status, string Detail, UiStatus Severity, string? Url = null);
