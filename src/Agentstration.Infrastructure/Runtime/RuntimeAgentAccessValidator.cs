using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

public sealed class RuntimeAgentAccessValidator(
    IResourceAccessPolicyService accessPolicies, IResourceOperationalStateStore states, ResourceOperationalStateResolver? operational = null)
    : IRuntimeAgentAccessValidator
{
    public async Task ValidateUseAsync(
        ResolvedRuntimeAgent agent,
        ResourceScopeRef consumerScopeRef,
        CancellationToken cancellationToken)
    {
        if (agent.AgentScopeRef is not { } ownerScopeRef)
            throw NotFound(agent);
        if (ownerScopeRef != consumerScopeRef)
        {
            var decision = await accessPolicies.EvaluateAsync(
                new ResourceAccessIdentity(agent.AgentId, ownerScopeRef, agent.AgentNamespace, "Agent", agent.Generation),
                consumerScopeRef, ResourceAccessAction.Use, cancellationToken);
            if (!decision.Allowed) throw NotFound(agent);
        }
        if (operational is not null
            ? !await operational.IsEnabledAsync(new(agent.AgentId, ownerScopeRef, agent.AgentNamespace, "Agent"), true, cancellationToken)
            : (await states.GetAsync(new(agent.AgentId, ownerScopeRef, agent.AgentNamespace, "Agent"), cancellationToken))?.Enabled == false)
            throw new RuntimeAgentResolutionException("agent_disabled", "The Agent is administratively disabled.");
    }

    private static RuntimeAgentResolutionException NotFound(ResolvedRuntimeAgent agent) =>
        new("agent_not_found", $"Agent '{agent.AgentNamespace}/{agent.AgentName}' was not found.");
}
