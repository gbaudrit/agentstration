using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Agents;

public sealed class AgentCatalogService(
    AgentManagementService agents,
    IResourceScopeOperations scopes,
    ICurrentRequestContext requestContext,
    IScopedAuthorizationService authorization)
{
    public static ScopedPermissionDefinition ListPermission { get; } = new(
        "agents/list", [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace],
        AuthorizationPermissions.ResourcesRead);

    public async Task<IReadOnlyList<StoredResource<AgentResource>>> ListAsync(
        ResourceNamespace? @namespace,
        ResourceScopeRef? scope,
        int skip,
        int take,
        CancellationToken cancellationToken)
    {
        if (requestContext.ActorPrincipalId is null)
            throw new AuthorizationDeniedException(ListPermission.Name);
        await authorization.EnsureAsync(ListPermission.Name, scope ?? scopes.DefaultScopeRef(AgentResourceKinds.Agent), cancellationToken);
        if (scope is { } target)
            return await agents.ListVisibleAgentsAsync(target, skip, take, cancellationToken);
        return @namespace is { } name
            ? await agents.ListAgentsAsync(name, skip, take, cancellationToken)
            : await agents.ListAllAgentsAsync(skip, take, cancellationToken);
    }
}
