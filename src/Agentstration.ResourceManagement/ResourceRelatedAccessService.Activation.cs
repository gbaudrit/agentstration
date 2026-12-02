using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;

namespace Agentstration.ResourceManagement;

public sealed partial class ResourceRelatedAccessService
{
    public async Task<ResourceActivationResponse> GetActivationAsync(Guid uid, CancellationToken token)
    {
        var (graph, document) = await ReadActivatableAsync(uid, token);
        var identity = ResourceAccessGraph.Identity(document.Identity);
        var consumer = operations.DefaultScopeRef(identity.Kind);
        return await operations.WriteAsync(identity.Kind, consumer, "resources/read", async ct =>
        {
            if (!(await policies.EvaluateAsync(identity, consumer, ResourceAccessAction.Discover, ct)).Allowed)
                throw Invalid("resource_not_found", "The exact resource was not found.");
            return new ResourceActivationResponse(identity, graph.Describe(uid).Enabled!.Value, document.OperationalETag);
        }, token);
    }

    public async Task<ResourceActivationResponse> SetActivationAsync(Guid uid, ResourceActivationRequest request,
        string? ifMatch, CancellationToken token)
    {
        var (_, document) = await ReadActivatableAsync(uid, token);
        if (request.Resource is null || uid != request.Resource.Uid || !ResourceAccessGraph.Matches(request.Resource, document.Identity))
            throw Invalid("resource_identity_stale", "The reviewed activation identity no longer matches the saved resource.");
        var identity = ResourceAccessGraph.Identity(document.Identity);
        return await operations.WriteAsync(identity.Kind, identity.OwnerScopeRef, "resources/write", async ct =>
        {
            var state = await states.PutAsync(identity, request.Enabled, ifMatch, ct);
            if (audit is not null) await audit.WriteAsync(new(SecurityAuditActions.ResourceOperationalStateSet,
                TenantId: identity.OwnerScopeRef.Kind == ResourceScopeKind.Tenant ? identity.OwnerScopeRef.TargetId : null,
                WorkspaceId: identity.OwnerScopeRef.Kind == ResourceScopeKind.Workspace ? identity.OwnerScopeRef.TargetId : null), ct);
            return new ResourceActivationResponse(identity, state.Enabled, state.ETag);
        }, token);
    }

    private async Task<(ResourceAccessGraph Graph, ResourceAccessDocument Document)> ReadActivatableAsync(Guid uid, CancellationToken token)
    {
        if (identities is not IResourceAccessGraphReader reader || await reader.GetAccessGraphAsync(uid, token) is not { } graph
            || !graph.Documents.TryGetValue(uid, out var document))
            throw Invalid("resource_not_found", "The exact resource was not found.");
        var relationships = graph.Describe(uid);
        if (!relationships.Valid || relationships.Enabled is null)
            throw Invalid("resource_activation_unavailable", "This resource does not support operational activation.");
        return (graph, document);
    }
}
