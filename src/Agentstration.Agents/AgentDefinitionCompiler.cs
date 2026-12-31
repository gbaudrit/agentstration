using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Models;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Agents;

public interface IAgentDefinitionCompiler
{
    ResolvedAgentDefinition Compile(
        AgentResource agent,
        AgentDeploymentSpec deployment,
        IReadOnlyCollection<ResourceReference>? toolSetTools = null,
        IReadOnlyCollection<ResolvedAgentToolSetAssignment>? toolSetAssignments = null,
        IReadOnlyCollection<ResolvedResourceDependency>? toolPins = null,
        ResolvedResourceDependency? modelProfilePin = null,
        ResolvedResourceDependency? runtimeProfilePin = null);
}

public sealed class AgentDefinitionValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class AgentDefinitionCompiler : IAgentDefinitionCompiler
{
    public static IReadOnlyList<string> SupportedHandlers { get; } = Array.AsReadOnly(
        new[] { "prompt-agent", "router-agent", "remote-agent", "custom-agent" });

    public ResolvedAgentDefinition Compile(
        AgentResource resource,
        AgentDeploymentSpec deployment,
        IReadOnlyCollection<ResourceReference>? toolSetTools = null,
        IReadOnlyCollection<ResolvedAgentToolSetAssignment>? toolSetAssignments = null,
        IReadOnlyCollection<ResolvedResourceDependency>? toolPins = null,
        ResolvedResourceDependency? modelProfilePin = null,
        ResolvedResourceDependency? runtimeProfilePin = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(deployment);
        var agent = resource.Definition;
        if (!SupportedHandlers.Contains(agent.Handler, StringComparer.Ordinal))
            throw new AgentDefinitionValidationException("handler_not_supported", $"Handler '{agent.Handler}' is not supported.");

        var instructions = NormalizeInstructions(agent.Instructions);
        var tools = agent.Tools.Concat(toolSetTools ?? [])
            .Select(reference => reference.Resolve(resource.Namespace, ToolResourceKinds.Tool))
            .Select(address => ToolResourceIdentity.CatalogId(address.Namespace, address.Name))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var middleware = agent.Middleware.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var contextProviders = agent.ContextProviders.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var capabilities = agent.Behaviors.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var modelProfile = agent.ModelProfile.Resolve(resource.Namespace, ModelResourceKinds.ModelProfile);
        var canonical = new
        {
            resource.Uid,
            resource.Metadata.Name,
            agent.DisplayName,
            agent.Description,
            AgentVersion = resource.Generation,
            agent.Handler,
            Instructions = instructions,
            ModelProfile = modelProfile,
            ModelProfilePin = modelProfilePin,
            deployment.RuntimeProfileName,
            deployment.RuntimeProfileNamespace,
            RuntimeProfilePin = runtimeProfilePin,
            deployment.HostingMode,
            Tools = tools,
            ToolPins = toolPins ?? [],
            ToolSetAssignments = toolSetAssignments ?? [],
            Middleware = middleware,
            ContextProviders = contextProviders,
            Capabilities = capabilities,
            Settings = agent.Settings.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
            agent.InputSchema,
            agent.OutputSchema
        };
        ValidateToolCallPolicies(agent.ToolCallPolicies, tools);
        var canonicalBytes = JsonSerializer.SerializeToUtf8Bytes(canonical);
        if (agent.ToolCallPolicies is { Count: > 0 } policies)
            canonicalBytes = [.. canonicalBytes, .. JsonSerializer.SerializeToUtf8Bytes(policies.OrderBy(pair => pair.Key, StringComparer.Ordinal))];
        if (agent.OutputContract is not null) canonicalBytes = [.. canonicalBytes, .. JsonSerializer.SerializeToUtf8Bytes(agent.OutputContract)];
        if (agent.Knowledge.Count > 0) canonicalBytes = [.. canonicalBytes, .. JsonSerializer.SerializeToUtf8Bytes(agent.Knowledge)];
        if (agent.PrivateStores.Count > 0) canonicalBytes = [.. canonicalBytes, .. JsonSerializer.SerializeToUtf8Bytes(agent.PrivateStores)];
        var presentations = agent.ToolPresentations.OrderBy(item => item.ToolId, StringComparer.Ordinal)
            .ThenBy(item => item.Path, StringComparer.Ordinal).ToArray();
        if (presentations.Length > 0) canonicalBytes = [.. canonicalBytes, .. JsonSerializer.SerializeToUtf8Bytes(presentations)];
        var hash = Convert.ToHexString(SHA256.HashData(canonicalBytes)).ToLowerInvariant();

        return new ResolvedAgentDefinition
        {
            AgentId = resource.Uid,
            AgentKey = resource.Metadata.Name,
            DisplayName = agent.DisplayName,
            Description = agent.Description ?? string.Empty,
            AgentVersion = resource.Generation,
            EffectiveInstructions = instructions,
            ModelProfileName = modelProfile.Name,
            ModelProfileNamespace = modelProfile.Namespace,
            ModelProfilePin = modelProfilePin,
            RuntimeProfileName = deployment.RuntimeProfileName,
            RuntimeProfileNamespace = deployment.RuntimeProfileNamespace,
            RuntimeProfilePin = runtimeProfilePin,
            EffectiveToolNames = tools,
            ToolPresentations = presentations,
            ToolCallPolicies = agent.ToolCallPolicies is { Count: > 0 } configured
                ? new SortedDictionary<string, bool>(configured.ToDictionary(), StringComparer.Ordinal) : null,
            ToolPins = toolPins ?? [],
            ToolSetAssignments = toolSetAssignments ?? [],
            MiddlewareIds = middleware,
            ContextProviderIds = contextProviders,
            Knowledge = agent.Knowledge.ToArray(),
            PrivateStores = agent.PrivateStores.ToArray(),
            Capabilities = capabilities,
            Handler = agent.Handler,
            DefinitionHash = hash,
            InputSchema = agent.InputSchema?.Clone(),
            OutputSchema = (agent.OutputSchema ?? (agent.OutputContract is { Mode: Agentstration.Schemas.DataContractMode.Fixed } ? agent.OutputContract.Schema : null))?.Clone(),
            OutputContract = agent.OutputContract
        };
    }

    internal static void ValidateToolCallPolicies(IReadOnlyDictionary<string, bool>? policies, IEnumerable<string> toolIds)
    {
        if (policies is not { Count: > 0 }) return;
        var authorized = toolIds.ToHashSet(StringComparer.Ordinal);
        foreach (var id in policies.Keys)
            if (!authorized.Contains(id))
                throw new AgentDefinitionValidationException("agent_tool_call_unauthorized", $"Tool '{id}' is not authorized by this Agent.");
    }

    private static string NormalizeInstructions(string instructions) =>
        instructions.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
}
