using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Web.Hosting;

public sealed class BootstrapWorkspaceDestinationService(
    ICurrentRequestContext current,
    IPlatformAuthorizationService platformAuthorization,
    IAuthorizationService authorization,
    IIdentityStore identities,
    IRequestContextScopeFactory scopes,
    IResourceStore resources) : IBootstrapWorkspaceDestinationService
{
    private const int CandidatesPerKind = 20;

    public async Task<BootstrapWorkspaceDestination> PreviewAsync(
        BootstrapWorkspaceDestinationRequest request, CancellationToken cancellationToken)
    {
        var caller = current.Current;
        if (caller.Restriction is not null
            || !await platformAuthorization.IsPlatformAdministratorAsync(caller.PrincipalId, cancellationToken))
            throw new AuthorizationDeniedException(AuthorizationPermissions.WorkspacesWrite);

        var tenant = await identities.GetTenantAsync(request.TenantId, cancellationToken);
        if (tenant is not { Kind: TenantKind.Standard, Status: TenantStatus.Active }
            || OperationalTopologyIdentities.IsReservedTenantName(tenant.Name))
            throw new BootstrapWorkspaceDestinationException(BootstrapWorkspaceDestinationError.InvalidTenant);

        var target = new RequestContext(caller.PrincipalId, tenant.Id, Guid.Empty);
        await authorization.EnsurePermissionAsync(target, AuthorizationPermissions.WorkspacesWrite, cancellationToken);
        await authorization.EnsurePermissionAsync(target, AuthorizationPermissions.ResourcesRead, cancellationToken);

        var name = Normalize(request.Name, WorkspaceCreationValidation.NormalizeName, BootstrapWorkspaceDestinationError.InvalidName);
        var displayName = Normalize(request.DisplayName, WorkspaceCreationValidation.NormalizeDisplayName,
            BootstrapWorkspaceDestinationError.InvalidDisplayName);
        if (await identities.FindWorkspaceByNameAsync(tenant.Id, name, cancellationToken) is not null)
            throw new BootstrapWorkspaceDestinationException(BootstrapWorkspaceDestinationError.NameConflict);

        // A future Workspace has no ACL coordinate. Read candidates visible from the chosen
        // Tenant and defer Workspace-specific visibility and binding checks until the ID exists.
        using var tenantContext = scopes.PushTenant(caller.PrincipalId, tenant.Id);
        var owner = ResourceScopeRef.Tenant(tenant.Id);
        var candidates = new List<BootstrapInheritedResource>(3 * CandidatesPerKind);
        await AddCandidatesAsync<ModelProviderResource>(ModelResourceKinds.ModelProvider, value => value.Definition.DisplayName);
        await AddCandidatesAsync<RuntimeProfileResource>(RuntimeProfileResourceKinds.RuntimeProfile, value => value.Definition.DisplayName);
        await AddCandidatesAsync<ConnectedServiceResource>(ConnectedServiceResourceKinds.ConnectedService, value => value.Definition.DisplayName);
        return new(tenant.Id, tenant.DisplayName, new(tenant.Name, name), displayName, candidates);

        async Task AddCandidatesAsync<T>(string kind, Func<T, string> label) where T : Resource
        {
            var items = await resources.ListVisibleAsync<T>(owner, kind, 0, CandidatesPerKind, cancellationToken);
            foreach (var item in items)
            {
                var resource = item.Value;
                if (resource.ScopeRef is { } scope && (scope == owner || scope == ResourceScopeRef.Instance))
                    candidates.Add(new(kind, resource.Namespace.Value, resource.Name, label(resource), scope.Kind));
            }
        }
    }

    private static string Normalize(string value, Func<string, string> normalize, BootstrapWorkspaceDestinationError error)
    {
        try { return normalize(value); }
        catch (ArgumentException) { throw new BootstrapWorkspaceDestinationException(error); }
    }
}
