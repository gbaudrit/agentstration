using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Core;

namespace Agentstration.Infrastructure.Runtime;

internal sealed class RuntimeFlowReferenceReadAuthorization(IFlowRepository flows, IFlowRunExecutionScope executionScopes,
    FlowRunService flowService) : IRuntimeFlowReferenceReadAuthorization
{
    public async Task<Func<IDisposable>?> AuthorizeAsync(ResourceScopeRef scope, string runId, Guid recipient, CancellationToken cancellationToken)
    {
        var candidate = await flows.GetRunExactAsync(scope, runId, cancellationToken);
        if (candidate?.Value is not { } flow || flow.ExecutionScopeRef != scope
            || flow.Scope.PrincipalId != recipient || flow.Status == FlowRunStatus.Cancelled)
            return null;
        var reader = flow.Scope with { Delegation = flow.VerifiedOrigin?.Delegation };
        try
        {
            await executionScopes.ValidateReadAsync(reader, cancellationToken);
            return await flowService.CanPresentPayloadAsync(flow, reader, cancellationToken)
                ? () => executionScopes.Enter(reader) : null;
        }
        catch (FlowValidationException)
        {
            return null;
        }
    }
}
