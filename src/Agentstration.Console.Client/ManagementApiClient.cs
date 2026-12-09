using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Agents.Contracts;
using Agentstration.Api.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Models;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Triggers;
using Agentstration.Web.Components.Models;
using Agentstration.Work;
using Agentstration.Work.Contracts;

namespace Agentstration.Web.Console;

public sealed class ManagementApiClient(HttpClient httpClient) : IManagementApiClient, IAgentRunnerManagementClient
{
    public async Task<AgentSummaryPage> GetAgentsPageAsync(int skip, int take, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(take, 100);
        var agentsTask = ApiResponse.ReadAsync<PagedResponse<AgentResource>>(httpClient, $"api/agents?allNamespaces=true&skip={skip}&top={take}", cancellationToken);
        var deploymentsTask = ApiResponse.ReadAsync<PagedResponse<AgentDeployment>>(httpClient, "api/deployments?top=1000", cancellationToken);
        await Task.WhenAll(agentsTask, deploymentsTask);
        var page = await agentsTask;
        var deployments = await deploymentsTask;
        return new(ToSummaries(page.Value, deployments.Value, observedOnly: true), !string.IsNullOrWhiteSpace(page.NextLink), string.IsNullOrWhiteSpace(deployments.NextLink));
    }

    public async Task<IReadOnlyList<AgentSummary>> GetAgentsAsync(CancellationToken cancellationToken)
    {
        var agentsTask = ApiResponse.ReadAsync<PagedResponse<AgentResource>>(httpClient, "api/agents?allNamespaces=true&top=1000", cancellationToken);
        var deploymentsTask = ApiResponse.ReadAsync<PagedResponse<AgentDeployment>>(httpClient, "api/deployments?top=1000", cancellationToken);
        await Task.WhenAll(agentsTask, deploymentsTask);
        return ToSummaries((await agentsTask).Value, (await deploymentsTask).Value);
    }

    public async Task<IReadOnlyList<AgentSummary>> GetAgentsAsync(ResourceScopeRef contextScope, CancellationToken cancellationToken)
    {
        var page = await ApiResponse.ReadAsync<PagedResponse<AgentResource>>(
            httpClient,
            $"api/agents?allNamespaces=true&top=1000&scopeRef={Uri.EscapeDataString(contextScope.Value)}",
            contextScope,
            cancellationToken);
        return ToSummaries(page.Value, []);
    }

    private static IReadOnlyList<AgentSummary> ToSummaries(
        IReadOnlyList<AgentResource> agents,
        IReadOnlyList<AgentDeployment> deployments, bool observedOnly = false) =>
        agents.Select(agent =>
        {
            var modelProfile = agent.Definition.ModelProfile.Resolve(agent.Namespace, ModelResourceKinds.ModelProfile);
            var deployment = FindCurrentDeployment(agent, deployments, observedOnly);
            return new AgentSummary(agent.Metadata.Name, agent.Definition.DisplayName, agent.Definition.Handler, agent.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), agent.Status.ProvisioningState.ToString(), agent.Definition.Tools.Select(tool => tool.Name).ToArray(), observedOnly && deployment is null ? "Unknown" : DeploymentStatus(deployment), deployment?.UpdatedAt ?? DateTimeOffset.MinValue, modelProfile.Name)
            {
                Namespace = agent.Namespace,
                IsManaged = agent.Governance.IsManaged,
                ScopeRef = agent.ScopeRef,
                ModelProfileNamespace = modelProfile.Namespace,
                ModelProfileScopeRef = agent.Definition.ModelProfile.ScopeRef,
                DeploymentId = deployment?.Metadata.Name,
                ToolCallPolicies = agent.Definition.ToolCallPolicies,
                ToolSets = agent.Definition.ToolSets,
                DirectToolIds = agent.Definition.Tools.Select(tool => Agentstration.Tools.ToolResourceIdentity.CatalogId(
                    tool.Namespace ?? agent.Namespace, tool.Name)).ToArray(),
                OutputContract = agent.Definition.OutputContract,
                InputSchema = agent.Definition.InputSchema?.Clone(),
                OutputSchema = (agent.Definition.OutputSchema ?? (agent.Definition.OutputContract is { Mode: Agentstration.Schemas.DataContractMode.Fixed } ? agent.Definition.OutputContract.Schema : null))?.Clone(),
                InputSchemaReference = agent.Definition.InputSchemaBinding?.Reference
            };
        }).ToArray();

    private static AgentDeployment? FindCurrentDeployment(AgentResource agent, IReadOnlyList<AgentDeployment> deployments, bool requireExactOwner = false)
    {
        var canonicalName = $"{agent.Metadata.Name}--g{agent.Generation:000000}";
        return deployments
            .Where(deployment =>
                (!requireExactOwner || deployment.ScopeRef == agent.ScopeRef)
                && deployment.AgentNamespace == agent.Namespace
                && string.Equals(deployment.AgentName, agent.Metadata.Name, StringComparison.Ordinal))
            .OrderByDescending(deployment => string.Equals(deployment.Metadata.Name, canonicalName, StringComparison.Ordinal))
            .ThenByDescending(deployment => deployment.DesiredState == DesiredAgentState.Running)
            .ThenByDescending(deployment => deployment.UpdatedAt)
            .FirstOrDefault();
    }

    private static string DeploymentStatus(AgentDeployment? deployment) => deployment switch
    {
        null => "Not deployed",
        { DesiredState: DesiredAgentState.Stopped } => "Stopped",
        _ => deployment.OperationalState.ToString()
    };

    public async Task<IReadOnlyList<DeploymentSummary>> GetDeploymentsAsync(CancellationToken cancellationToken)
    {
        var page = await ApiResponse.ReadAsync<PagedResponse<AgentDeployment>>(httpClient, "api/deployments?top=1000", cancellationToken);
        return page.Value.Select(deployment => new DeploymentSummary(
            deployment.Metadata.Name,
            deployment.AgentName ?? "—",
            deployment.Namespace.Value,
            deployment.OperationalState.ToString(),
            deployment.DesiredState.ToString(),
            deployment.HostingMode.ToString(),
            deployment.Environment,
            deployment.RuntimeProfileName,
            deployment.RevisionName,
            deployment.ObservedRevisionName,
            deployment.UpdatedAt,
            deployment.LastError)).ToArray();
    }

    public async Task<IReadOnlyList<TriggerResource>> GetTriggersAsync(CancellationToken cancellationToken) =>
        await ApiResponse.ReadAsync<TriggerResource[]>(httpClient, "api/triggers", cancellationToken);

    public async Task<ResourceSnapshot<AgentResource>> GetAgentAsync(string name, CancellationToken cancellationToken)
        => await GetAgentAsync(ResourceNamespace.Default, name, cancellationToken);

    public async Task<ResourceSnapshot<AgentResource>> GetAgentAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken)
    {
        var path = AgentPath(@namespace, name);
        using var response = await httpClient.GetAsync(path, cancellationToken);
        return await ReadResourceAsync<AgentResource>(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<AgentResource>> GetAgentAsync(ResourceNamespace @namespace, string name, ResourceScopeRef scopeRef, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(AgentPath(@namespace, name, scopeRef), cancellationToken);
        return await ReadResourceAsync<AgentResource>(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<AgentRevision>> GetAgentRevisionAsync(
        ResourceNamespace @namespace,
        string agentName,
        string revisionName,
        CancellationToken cancellationToken)
    {
        var path = @namespace.IsDefault
            ? $"api/agents/{Uri.EscapeDataString(agentName)}/revisions/{Uri.EscapeDataString(revisionName)}"
            : $"api/namespaces/{Uri.EscapeDataString(@namespace.Value)}/agents/{Uri.EscapeDataString(agentName)}/revisions/{Uri.EscapeDataString(revisionName)}";
        using var response = await httpClient.GetAsync(path, cancellationToken);
        return await ReadResourceAsync<AgentRevision>(response, cancellationToken);
    }

    public async Task<ResourceSnapshot<AgentResource>> PutAgentAsync(AgentResourceRequest request, string? etag, bool createOnly, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Put, AgentPath(request.Metadata.Namespace, request.Metadata.Name))
        {
            Content = JsonContent.Create(request)
        };
        if (createOnly) message.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        else if (!string.IsNullOrWhiteSpace(etag)) message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadResourceAsync<AgentResource>(response, cancellationToken);
    }

    public async Task DeleteAgentAsync(string name, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Delete, AgentPath(name));
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task DeleteAgentAsync(ResourceNamespace @namespace, string name, ResourceScopeRef scopeRef, string etag, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Delete, AgentPath(@namespace, name, scopeRef));
        message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await httpClient.SendAsync(message, cancellationToken);
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<ManagementSummary> GetSummaryAsync(CancellationToken cancellationToken)
    {
        var agentsTask = GetAgentsAsync(cancellationToken);
        var agents = await agentsTask;
        return new(0, agents.Count, agents.Sum(item => int.TryParse(item.Version, out var version) ? version : 0), 0, "Managed");
    }

    private static string AgentPath(string name) => AgentPath(ResourceNamespace.Default, name);

    private static string AgentPath(ResourceNamespace @namespace, string name) => @namespace.IsDefault
        ? $"api/agents/{Uri.EscapeDataString(name)}"
        : $"api/namespaces/{Uri.EscapeDataString(@namespace.Value)}/agents/{Uri.EscapeDataString(name)}";

    private static string AgentPath(ResourceNamespace @namespace, string name, ResourceScopeRef scopeRef) =>
        $"{AgentPath(@namespace, name)}?scopeRef={Uri.EscapeDataString(scopeRef.Value)}";

    private static async Task<ResourceSnapshot<T>> ReadResourceAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await ApiResponse.EnsureSuccessAsync(response, cancellationToken);
        var value = await response.Content.ReadFromJsonAsync<T>(cancellationToken)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty response.", Guid.NewGuid().ToString("N"));
        var etag = response.Headers.ETag?.ToString();
        if (string.IsNullOrWhiteSpace(etag))
            throw new AgentstrationApiException("Agentstration API did not return the resource ETag.", Guid.NewGuid().ToString("N"));
        return new ResourceSnapshot<T>(value, etag);
    }
}

