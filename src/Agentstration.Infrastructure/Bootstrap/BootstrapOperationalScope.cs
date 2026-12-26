using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Infrastructure.Bootstrap;

internal static class BootstrapOperationalScope
{
    internal static async Task<RequestContext> ResolveAsync(BootstrapResourceOperationContext operation, Guid actor,
        IOperationalTopologyProvisioner topology, CancellationToken ct)
    {
        var workspace = operation.ProfileScope == BootstrapProfileScope.Instance
            ? await topology.GetInstanceOperationsWorkspaceAsync(ct)
            : operation.ProfileScope == BootstrapProfileScope.Tenant
                ? await topology.GetTenantOperationsWorkspaceAsync(operation.Target!.TenantId!.Value, ct) : null;
        return new(actor, workspace?.TenantId ?? operation.Target!.TenantId!.Value,
            workspace?.Id ?? operation.Target!.WorkspaceId!.Value);
    }

    internal static IDisposable Push(IRequestContextScopeFactory scopes, BootstrapProfileScope scope, RequestContext context) =>
        scope switch
        {
            BootstrapProfileScope.Instance => scopes.PushInstance(context),
            BootstrapProfileScope.Tenant => scopes.PushTenantAdministration(context),
            _ => scopes.Push(context)
        };
}
