using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Flows;

public sealed class FlowDiscoveryPolicy(IResourceAccessPolicyService accessPolicies) : IFlowDiscoveryPolicy
{
    public async Task<bool> CanDiscoverAsync(FlowResource flow, ResourceScopeRef consumerScopeRef,
        CancellationToken cancellationToken) =>
        (await accessPolicies.EvaluateAsync(
            new ResourceAccessIdentity(flow.Uid, flow.ScopeRef, flow.Id.Namespace, FlowResourceKinds.Flow,
                Version: flow.Version),
            consumerScopeRef,
            ResourceAccessAction.Discover,
            cancellationToken)).Allowed;
}

public sealed class FlowUsePolicy(IResourceAccessPolicyService accessPolicies, IResourceOperationalStateStore states, ResourceOperationalStateResolver? operational = null) : IFlowUsePolicy
{
    public async Task<bool> IsEnabledAsync(FlowResource flow, CancellationToken token) =>
        operational is not null ? await operational.IsEnabledAsync(new(flow.Uid, flow.ScopeRef, flow.Id.Namespace, FlowResourceKinds.Flow), flow.Enabled, token)
        : (await states.GetAsync(new(flow.Uid, flow.ScopeRef, flow.Id.Namespace, FlowResourceKinds.Flow), token))?.Enabled ?? flow.Enabled;

    public async Task ValidateAsync(FlowResource flow, string version, ResourceScopeRef consumer, CancellationToken cancellationToken)
    {
        if (!(await accessPolicies.EvaluateAsync(new(flow.Uid, flow.ScopeRef, flow.Id.Namespace, FlowResourceKinds.Flow), consumer, ResourceAccessAction.Use, cancellationToken)).Allowed)
            throw new FlowValidationException("flow_composition_access_denied", "The exact published Flow does not authorize this consumer.");
        if (!await IsEnabledAsync(flow, cancellationToken))
            throw new FlowValidationException("flow_disabled", "The Flow is administratively disabled.");
    }
}
