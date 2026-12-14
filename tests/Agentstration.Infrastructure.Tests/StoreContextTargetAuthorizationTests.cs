using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Stores;
using Agentstration.Tools.Mcp;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class StoreContextTargetAuthorizationTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReuseOfPreparedContextRejectsRetiredOrRevokedStore(bool retired)
    {
        var owner = ResourceScopeRef.Instance;
        var consumer = ResourceScopeRef.Workspace(Guid.NewGuid());
        var ns = ResourceNamespace.Default;
        var address = new ScopedResourceAddress(owner, ns, StoreResourceKinds.Store, "bound-memory");
        var publication = new StoreProfileVersionReference(new(owner, ns, StoreProfileKinds.Version, "profile"), Guid.NewGuid(), "sha256:selection");
        var store = new StoreResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = owner,
            Kind = StoreResourceKinds.Store,
            Metadata = new() { Name = address.Name, Namespace = ns },
            Uid = Guid.NewGuid(),
            Generation = 2,
            Definition = new("Bound memory", null!) { ProfileVersion = publication },
            Status = new() { ProvisioningState = ProvisioningState.Succeeded }
        };
        var current = store;
        var granted = true;
        var storage = new Mock<IResourceStore>(MockBehavior.Strict);
        storage.Setup(resources => resources.GetExactAsync<StoreResource>(address, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new StoredResource<StoreResource>(current, "etag", DateTimeOffset.UnixEpoch));
        var access = new Mock<IResourceAccessPolicyService>(MockBehavior.Strict);
        access.Setup(policy => policy.EvaluateAsync(new(store.Uid, owner, ns, store.Kind, store.Generation),
            consumer, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ResourceAccessDecision(granted, granted ? "granted" : ResourceAccessDecisionReasons.GrantMissing));
        var stores = new StoreService(storage.Object, null!, null!, null!, access.Object, null!, [], TimeProvider.System);
        var invoker = new StoreBoundToolInvoker(storage.Object, access.Object, installation: null!, stores: stores,
            profiles: null!, storages: null!, implementations: null!, retirement: null!, allocation: null!, remote: null!, clock: TimeProvider.System);
        var proof = new RuntimeBoundToolExposure(StoreResourceKinds.Store, consumer, "run", "invocation", "agent", Guid.NewGuid(), "notes_recall",
            "recall", null, null, "sha256:mapping", new(publication.Address, publication.Uid, publication.Digest),
            new Dictionary<string, RuntimeBoundResourceReference>(StringComparer.Ordinal) { ["target"] = new(address, store.Uid) });

        Assert.AreEqual(store.Uid, (await invoker.RequireReadyTargetAsync(proof, default)).Uid);
        if (retired) current = store with { Status = store.Status with { ProvisioningState = ProvisioningState.Canceled } };
        else granted = false;

        var failure = await Assert.ThrowsExactlyAsync<ToolResolutionException>(() => invoker.RequireReadyTargetAsync(proof, default));
        Assert.AreEqual(retired ? "store_tool_target_unavailable" : "store_tool_access_denied", failure.Code);
    }
}
