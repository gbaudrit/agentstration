using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class RuntimeRunOperationalScopeTests
{
    [TestMethod]
    [DataRow(ResourceScopeKind.Instance, ControlPlaneAccessMode.Instance)]
    [DataRow(ResourceScopeKind.Tenant, ControlPlaneAccessMode.TenantAdministration)]
    [DataRow(ResourceScopeKind.Workspace, ControlPlaneAccessMode.Workspace)]
    public void EnterUsesTheStoredWorkspaceAndLogicalAuthorizationScope(ResourceScopeKind kind, ControlPlaneAccessMode expected)
    {
        var requests = new CurrentRequestContext();
        var execution = new WorkspaceRuntimeRunExecutionScope(Mock.Of<IIdentityStore>(),
            Mock.Of<IAuthorizationService>(), Mock.Of<IPlatformAuthorizationService>(), requests);
        var tenant = Guid.NewGuid();
        var workspace = new WorkspaceId(Guid.NewGuid());
        var principal = Guid.NewGuid();
        var scope = RuntimeRunScope.Workspace(tenant, workspace, principal) with
        {
            LogicalScopeRef = kind switch
            {
                ResourceScopeKind.Instance => ResourceScopeRef.Instance,
                ResourceScopeKind.Tenant => ResourceScopeRef.Tenant(tenant),
                _ => null
            }
        };
        var workerContext = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var outer = requests.Push(workerContext);

        using (execution.Enter(scope))
        {
            Assert.AreEqual(expected, requests.AccessMode);
            Assert.AreEqual(new RequestContext(principal, tenant, workspace.Value), requests.Current);
        }

        Assert.AreEqual(ControlPlaneAccessMode.Workspace, requests.AccessMode);
        Assert.AreEqual(workerContext, requests.Current);
    }
}
