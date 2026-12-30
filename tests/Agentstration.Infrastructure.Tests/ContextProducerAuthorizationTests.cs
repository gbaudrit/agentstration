using Agentstration.Infrastructure.Knowledge;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class ContextProducerAuthorizationTests
{
    [TestMethod]
    [DataRow("DataSource")]
    [DataRow("Projection")]
    public async Task RetainedContextRequiresTheOriginalProducerAndCurrentGrant(string kind)
    {
        var consumer = ResourceScopeRef.Workspace(Guid.NewGuid());
        var address = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default, kind, "inventory");
        var source = new StoreProducerReference(address, Guid.NewGuid(), 1);
        var input = new StoreProducerBindingInput(source, new(Guid.NewGuid()), new(TimeSpan.FromMinutes(2), true));
        var binding = new StoreProducerBinding(Guid.NewGuid(), input);
        var digest = ContextProducerAuthorization.Digest([binding]);
        var identities = new Mock<IResourceIdentityCatalog>();
        identities.Setup(item => item.GetIdentityByUidAsync(source.Uid, default)).ReturnsAsync(
            new ResourceIdentitySnapshot(source.Uid, address.ScopeRef, address.Namespace, address.Kind, address.Name, 1, null, "etag"));
        var grants = new Mock<IResourceAccessPolicyService>();
        var resource = new ResourceAccessIdentity(source.Uid, address.ScopeRef, address.Namespace, address.Kind, 1);
        grants.SetupSequence(service => service.EvaluateAsync(resource, consumer, ResourceAccessAction.Use, default))
            .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.ExactGrant))
            .ReturnsAsync(new ResourceAccessDecision(false, ResourceAccessDecisionReasons.GrantMissing));
        var registry = new StoreProducerRegistry(null!, null!, null!, identities.Object, grants.Object, null!, null!, null!, TimeProvider.System);
        var refreshed = binding with
        {
            Publication = new(Guid.NewGuid(), "publication", "digest", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
        };
        await ContextProducerAuthorization.RequireAsync(registry, [refreshed], digest, consumer, default);
        await Assert.ThrowsExactlyAsync<StoreException>(() =>
            ContextProducerAuthorization.RequireAsync(registry, [refreshed], digest, consumer, default));
        await Assert.ThrowsExactlyAsync<StoreException>(() =>
            ContextProducerAuthorization.RequireAsync(registry, [], digest, consumer, default));
        await Assert.ThrowsExactlyAsync<StoreException>(() =>
            ContextProducerAuthorization.RequireAsync(registry, [binding with { Uid = Guid.NewGuid() }], digest, consumer, default));
        grants.Verify(service => service.EvaluateAsync(resource, consumer, ResourceAccessAction.Use, default), Times.Exactly(2));
    }
}
