using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Flows;

internal sealed class ProjectionFlowPayloadAccess(IResourceStore resources, IRequestContextScopeFactory requestScopes,
    IResourceAccessPolicyService access) : IFlowRunPayloadAccess
{
    public async Task<bool> CanReadAsync(ResourceAddress owner, FlowRunScope reader, CancellationToken cancellationToken)
    {
        if (owner.Kind != ProjectionKinds.Run) return false;
        // All coordinates come from the persisted Run and are constrained to the reader's execution scope.
        using var lookup = requestScopes.PushSystem();
        var projection = (await resources.GetExactAsync<KnowledgeProjectionResource>(
            new(reader.ScopeRef, owner.Namespace, owner.Kind, owner.Name), cancellationToken))?.Value;
        if (projection is null || projection.Inputs.Count == 0
            || (projection.LogicalScopeRef ?? projection.ScopeRef) != reader.AccessScopeRef
            || projection.Projection is not null && projection.CreatedBy != reader.PrincipalId)
            return false;

        foreach (var input in projection.Inputs)
        {
            var source = (await resources.GetExactAsync<DataSourceResource>(new(input.DataSourceScopeRef,
                input.DataSourceNamespace, DataSourceResourceKinds.DataSource, input.DataSourceName), cancellationToken))?.Value;
            if (source is not { Definition.Enabled: true } || source.Uid != input.DataSourceUid) return false;
            var decision = await access.EvaluateAsync(new(source.Uid, input.DataSourceScopeRef, source.Namespace,
                source.Kind, source.Generation), reader.AccessScopeRef, ResourceAccessAction.Use, cancellationToken);
            if (!decision.Allowed) return false;
            var acquired = (await resources.GetExactAsync<DataSourceAcquisitionResource>(new(reader.ScopeRef,
                input.DataSourceNamespace, DataSourceResourceKinds.DataSourceAcquisition, input.AcquisitionId), cancellationToken))?.Value;
            if (acquired is null || acquired.Uid != input.AcquisitionUid || acquired.DataSourceUid != input.DataSourceUid
                || (acquired.LogicalScopeRef ?? acquired.ScopeRef) != reader.AccessScopeRef)
                return false;
        }
        return true;
    }
}
