using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class StoreProducerRefreshTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DelayedProjectionRefreshCannotRecreateAMissingOrRetiredStore(bool missing)
    {
        var fixture = new Fixture();
        var original = fixture.Current!;
        // Let the reservation commit, then lose the destination before acquisition of the use lease.
        fixture.AfterReservation = reserved => missing ? null : reserved with
        { Status = reserved.Status with { ProvisioningState = ProvisioningState.Canceled } };

        if (missing)
        {
            var failure = await Assert.ThrowsExactlyAsync<StoreException>(fixture.RefreshAsync);
            Assert.AreEqual("store_not_found", failure.Code);
            Assert.IsNull(fixture.Current);
        }
        else
        {
            var failed = await fixture.RefreshAsync();
            Assert.AreEqual(StoreProducerFreshness.Failed, failed.State);
            Assert.AreEqual("store_use_unavailable", failed.Binding.Failure);
            Assert.AreEqual(original.Uid, fixture.Current!.Uid);
            Assert.AreEqual(ProvisioningState.Canceled, fixture.Current.Status.ProvisioningState);
            Assert.AreEqual(original.Producers.Single().Publication, failed.Binding.Publication);
        }

        Assert.IsTrue(fixture.Reserved);
        var retry = await Assert.ThrowsExactlyAsync<StoreException>(fixture.RefreshAsync);
        Assert.AreEqual(missing ? "store_not_found" : "store_allocation_unavailable", retry.Code);
        fixture.Execution.VerifyNoOtherCalls();
        fixture.Allocation.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task EquivalentRefreshObservesOneExecutionAndReusesItsFreshPublication()
    {
        var fixture = new Fixture();
        var completed = new TaskCompletionSource<StoreProducerPublication>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, CancellationToken, Task> owner = (_, _) => Task.CompletedTask;
        Func<string, CancellationToken, Task> observer = (_, _) => throw new AssertFailedException("A joining operation cannot own preparation.");
        fixture.Execution.Setup(api => api.RefreshAsync(It.IsAny<StoreResource>(), It.IsAny<StoreProducerBinding>(),
            It.IsAny<Guid>(), owner, It.IsAny<CancellationToken>())).Returns(completed.Task);
        var first = fixture.RefreshAsync(owner);
        var joined = await fixture.RefreshAsync(observer);
        Assert.AreEqual(StoreProducerFreshness.Refreshing, joined.State);
        Assert.IsNotNull(joined.Binding.RefreshUid);
        var now = fixture.Clock.GetUtcNow();
        var receipt = new StoreProducerPublication(Guid.NewGuid(), "new", "digest", now, now);
        completed.SetResult(receipt);
        Assert.AreEqual(receipt, (await first).Binding.Publication);
        var fresh = await fixture.RefreshAsync(observer);
        Assert.AreEqual(StoreProducerFreshness.Fresh, fresh.State);
        Assert.AreEqual(receipt, fresh.Binding.Publication);
        fixture.Execution.Verify(api => api.RefreshAsync(It.IsAny<StoreResource>(), It.IsAny<StoreProducerBinding>(),
            joined.Binding.RefreshUid.Value, owner, It.IsAny<CancellationToken>()), Times.Once);
        fixture.Execution.VerifyNoOtherCalls();
    }

    private sealed class Fixture
    {
        private readonly ScopedResourceAddress address = new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Store", "feed");
        private readonly Guid bindingUid = Guid.NewGuid();
        private readonly StoreProducerRefreshService refresh;
        public FakeTimeProvider Clock { get; } = new();
        public Mock<IStoreProducerExecution> Execution { get; } = new(MockBehavior.Strict);
        public Mock<IStoreAllocation> Allocation { get; } = new(MockBehavior.Strict);
        public StoreResource? Current { get; private set; }
        public Func<StoreResource, StoreResource?>? AfterReservation { get; set; }
        public bool Reserved { get; private set; }

        public Fixture()
        {
            var scope = address.ScopeRef;
            var ns = address.Namespace;
            var producer = new StoreProducerReference(new(scope, ns, "Projection", "feed"), Guid.NewGuid(), 1);
            var mapping = new DataMaterializationReference(new(scope, ns, "DataMaterialization", "mapping"), Guid.NewGuid(), "1", "hash");
            var stale = Clock.GetUtcNow().AddHours(-1);
            Current = new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = address.Kind,
                ScopeRef = scope,
                Metadata = new() { Name = address.Name, Namespace = ns },
                Uid = Guid.NewGuid(),
                Generation = 1,
                Definition = new("Feed", null!),
                Provisioning = new("config", true),
                Status = new() { ProvisioningState = ProvisioningState.Succeeded },
                Producers = [new(bindingUid, new(producer, new(Guid.NewGuid()), new(TimeSpan.FromMinutes(10), true), mapping),
                    new(Guid.NewGuid(), "old", "digest", stale, stale))]
            };
            var resources = new Mock<IResourceStore>(MockBehavior.Strict);
            resources.Setup(api => api.GetExactAsync<StoreResource>(address, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Current is null ? null : new StoredResource<StoreResource>(Current, "etag", Clock.GetUtcNow()));
            resources.Setup(api => api.PutExactAsync(scope, It.IsAny<StoreResource>(), "etag", false, It.IsAny<CancellationToken>()))
                .ReturnsAsync((ResourceScopeRef _, StoreResource updated, string? _, bool _, CancellationToken _) =>
                {
                    Assert.AreEqual(Current!.Uid, updated.Uid);
                    Current = updated;
                    if (!Reserved && updated.Producers.Single().RefreshUid is not null)
                    {
                        Reserved = true;
                        if (AfterReservation is not null) Current = AfterReservation(updated);
                    }
                    return new StoredResource<StoreResource>(updated, "etag", Clock.GetUtcNow());
                });
            var identities = new Mock<IResourceIdentityCatalog>();
            identities.Setup(api => api.GetIdentityByUidAsync(producer.Uid, default))
                .ReturnsAsync(new ResourceIdentitySnapshot(producer.Uid, scope, ns, producer.Address.Kind,
                    producer.Address.Name, producer.Generation, null, "etag"));
            var access = new Mock<IResourceAccessPolicyService>();
            access.Setup(api => api.EvaluateAsync(It.IsAny<ResourceAccessIdentity>(), scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
            var scopes = new Mock<IResourceScopeOperations>();
            scopes.Setup(api => api.WriteAsync(It.IsAny<Resource>(), scope, AuthorizationPermissions.RunsExecute,
                It.IsAny<Func<CancellationToken, Task<StoreProducerStatus>>>(), default))
                .Returns((Resource _, ResourceScopeRef _, string _, Func<CancellationToken, Task<StoreProducerStatus>> write,
                    CancellationToken ct) => write(ct));
            var stores = new StoreService(resources.Object, scopes.Object, null!, null!, access.Object, null!, [], Clock);
            var retirement = new StoreRetirementService(stores, null!, null!, scopes.Object, access.Object, resources.Object,
                new CurrentRequestContext(), Allocation.Object, Clock, new ResourceGovernanceContext());
            var registry = new StoreProducerRegistry(stores, resources.Object, scopes.Object, identities.Object, access.Object,
                null!, null!, Execution.Object, Clock);
            refresh = new(stores, registry, scopes.Object, resources.Object, retirement, Execution.Object, Clock);
        }

        public Task<StoreProducerStatus> RefreshAsync() => refresh.RefreshAsync(address, bindingUid, default);

        public Task<StoreProducerStatus> RefreshAsync(Func<string, CancellationToken, Task> onExecutionStarted) =>
            refresh.RefreshAsync(address, bindingUid, onExecutionStarted, default);
    }
}
