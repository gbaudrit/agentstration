using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Flows;

internal sealed class ProjectionFlowPayloadAccess(IResourceStore resources, IRequestContextScopeFactory requestScopes,
    IResourceAccessPolicyService access) : IFlowRunPayloadAccess
{
    public async Task<bool> CanReadAsync(ResourceAddress owner, string flowRunId, FlowRunScope reader, CancellationToken cancellationToken)
    {
        if (owner.Kind != ProjectionKinds.Run) return false;
        // All coordinates come from the persisted Run and are constrained to the reader's execution scope.
        using var lookup = requestScopes.PushSystem();
        var projection = (await resources.GetExactAsync<KnowledgeProjectionResource>(
            new(reader.ScopeRef, owner.Namespace, owner.Kind, owner.Name), cancellationToken))?.Value;
        if (projection is null
            || (projection.LogicalScopeRef ?? projection.ScopeRef) != reader.AccessScopeRef
            || (projection.Projection is not null || projection.StructuredOutput is not null) && projection.CreatedBy != reader.PrincipalId)
            return false;
        if (await KnowledgeProjectionService.ReadOutputLifecycleAsync(resources, projection, cancellationToken) is not null)
            return false;

        IReadOnlyList<ProjectionInputAccessEvidence> evidence;
        if (flowRunId == projection.ProjectionFlowRunId)
            evidence = projection.Inputs.Select(ProjectionInputAccessEvidence.From).ToArray();
        else if (flowRunId == projection.OrchestrationFlowRunId)
            evidence = [.. projection.Inputs.Select(ProjectionInputAccessEvidence.From), .. (projection.TransformationInputAccess?.Values ?? [])];
        else if (projection.TransformationInputAccess?.TryGetValue(flowRunId, out var transformation) == true)
            evidence = [transformation];
        else if (projection.Inputs.SingleOrDefault(input => input.TransformationFlowRunId == flowRunId) is { } retained)
            evidence = [ProjectionInputAccessEvidence.From(retained)];
        else return false;

        if (evidence.Count == 0) return false;
        foreach (var input in evidence.Distinct())
        {
            var source = (await resources.GetExactAsync<DataSourceResource>(input.Source, cancellationToken))?.Value;
            if (source is not { Definition.Enabled: true } || source.Uid != input.SourceUid) return false;
            var decision = await access.EvaluateAsync(new(source.Uid, input.Source.ScopeRef, source.Namespace,
                source.Kind, source.Generation), reader.AccessScopeRef, ResourceAccessAction.Use, cancellationToken);
            if (!decision.Allowed) return false;
            var acquired = (await resources.GetExactAsync<DataSourceAcquisitionResource>(new(reader.ScopeRef,
                input.Source.Namespace, DataSourceResourceKinds.DataSourceAcquisition, input.AcquisitionId), cancellationToken))?.Value;
            if (acquired is null || acquired.Uid != input.AcquisitionUid || acquired.DataSourceUid != input.SourceUid
                || (acquired.LogicalScopeRef ?? acquired.ScopeRef) != reader.AccessScopeRef)
                return false;
        }
        return true;
    }
}
