using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows.Application;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.DataSources;
using Agentstration.Infrastructure.Flows;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed partial class SourceSampleLifecycleTests
{
    private static readonly ReplaySourceSampleRequest Replay = new(ResourceNamespace.Default, []);

    [TestMethod]
    [DataRow("scope")]
    [DataRow("workspace")]
    [DataRow("principal")]
    [DataRow("tenant")]
    public async Task ReadRejectsAContextOutsideTheSampleOwner(string mismatch)
    {
        var fixture = new Fixture();
        SourceSample sample;
        using (fixture.Context.Push(fixture.Owner))
        {
            sample = await fixture.Service.AcquireAsync(new(fixture.Acquisition), default);
            Assert.AreEqual(sample.Id, (await fixture.Service.GetAsync(sample.Id, default)).Id);
        }
        var caller = mismatch switch
        {
            "workspace" => fixture.Owner with { WorkspaceId = Guid.NewGuid() },
            "principal" => fixture.Owner with { PrincipalId = Guid.NewGuid() },
            "tenant" => fixture.Owner with { TenantId = Guid.NewGuid() },
            _ => fixture.Owner
        };
        if (caller != fixture.Owner) fixture.AllowExecution(caller);
        using var request = mismatch == "scope" ? fixture.Context.PushInstance(caller) : fixture.Context.Push(caller);

        var error = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => fixture.Service.GetAsync(sample.Id, default));

        Assert.AreEqual("source_sample_unavailable", error.Code);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellingOrDeletingAQueuedSamplePreventsItsOperation(bool delete)
    {
        var fixture = new Fixture();
        using var owner = fixture.Context.Push(fixture.Owner);
        var sample = await fixture.Service.AcquireAsync(new(fixture.Acquisition), default);
        Assert.AreEqual(SourceSampleState.Pending, sample.State);

        if (delete) await fixture.Service.DeleteAsync(sample.Id, default);
        else await fixture.Service.CancelAsync(sample.Id, default);
        await fixture.Service.ProcessNextAsync(default);

        if (delete)
        {
            var missing = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => fixture.Service.GetAsync(sample.Id, default));
            Assert.AreEqual("source_sample_unavailable", missing.Code);
        }
        else
        {
            var cancelled = await fixture.Service.GetAsync(sample.Id, default);
            Assert.AreEqual(SourceSampleState.Cancelled, cancelled.State);
            Assert.IsNull(cancelled.Value);
            var error = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => fixture.Service.ReplayAsync(sample.Id, Replay, default));
            Assert.AreEqual("source_sample_not_conformant", error.Code);
        }
        fixture.Executor.Verify(port => port.ExecuteAsync(It.IsAny<DataSourceOperationAcquisitionBinding>(),
            It.IsAny<ResourceScopeRef>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [TestMethod]
    public async Task ReadAndReplayRejectTheSampleAtItsExactExpiryWithoutReacquiring()
    {
        // The persisted sample is still available to the service, which checks its own deadline.
        var storageClock = new SampleClock();
        var fixture = new Fixture(storageClock);
        using var owner = fixture.Context.Push(fixture.Owner);
        var sample = await fixture.Service.AcquireAsync(new(fixture.Acquisition), default);
        Assert.AreEqual(sample.CreatedAt + SourceSampleService.Lifetime, sample.ExpiresAt);
        fixture.ReturnResponse(sample, """{"dataset":"raw"}""");
        await fixture.Service.ProcessNextAsync(default);

        fixture.Clock.Now = sample.ExpiresAt.AddTicks(-1);
        Assert.AreEqual(SourceSampleState.Ready, (await fixture.Service.GetAsync(sample.Id, default)).State);
        var preview = await fixture.Service.ReplayAsync(sample.Id, Replay, default);
        Assert.IsNull(preview.ErrorCode);
        Assert.AreEqual("raw", preview.Values.Single().GetProperty("dataset").GetString());

        fixture.Clock.Now = sample.ExpiresAt;
        Assert.IsNotNull(fixture.Store.Get(fixture.Owner.WorkspaceId, sample.Id));
        var read = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => fixture.Service.GetAsync(sample.Id, default));
        var replay = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => fixture.Service.ReplayAsync(sample.Id, Replay, default));

        Assert.AreEqual("source_sample_unavailable", read.Code);
        Assert.AreEqual("source_sample_unavailable", replay.Code);
        fixture.VerifySingleAcquisition();

        storageClock.Now = sample.ExpiresAt;
        Assert.IsNull(fixture.Store.Get(fixture.Owner.WorkspaceId, sample.Id));
    }

    [TestMethod]
    public async Task InvalidResponseRemainsInspectableButReplayDoesNotCallTheOperationAgain()
    {
        var fixture = new Fixture();
        using var owner = fixture.Context.Push(fixture.Owner);
        var sample = await fixture.Service.AcquireAsync(new(fixture.Acquisition), default);
        fixture.ReturnResponse(sample, """{"dataset":42}""");

        await fixture.Service.ProcessNextAsync(default);

        var invalid = await fixture.Service.GetAsync(sample.Id, default);
        Assert.AreEqual(SourceSampleState.Invalid, invalid.State);
        Assert.AreEqual("source_sample_transport_invalid", invalid.ErrorCode);
        Assert.AreEqual(42, invalid.Value!.Value.GetProperty("dataset").GetInt32());
        var error = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => fixture.Service.ReplayAsync(sample.Id, Replay, default));
        Assert.AreEqual("source_sample_not_conformant", error.Code);
        fixture.VerifySingleAcquisition();
    }

    private sealed class Fixture
    {
        private readonly DatasetOperationFixture operation;

        public Fixture(TimeProvider? storageClock = null, bool instance = false)
        {
            Scope = instance ? ResourceScopeRef.Instance : ResourceScopeRef.Workspace(Owner.WorkspaceId);
            var scope = Scope;
            Store = new(new DirectExecutionPayloadPersistence(storageClock ?? Clock));
            Resources = new(Context);
            operation = new(Resources, Context, scope, Clock);
            AllowExecution(Owner);
            // These scenarios only capture raw responses and replay without transformation calls.
            var sequences = new SourceSequenceService(null!, null!, null!);
            Service = new(Store, Executor.Object, Operations, Context, Context, Authorization.Object, ScopedAuthorization, Formats, sequences, Clock,
                null!, null!, Resources, null!, null!);
        }

        public ResourceScopeRef Scope { get; }
        public RequestContext Owner { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        public CurrentRequestContext Context { get; } = new();
        public MemoryResourceStore Resources { get; }
        public IScopedAuthorizationService ScopedAuthorization { get; } = Mock.Of<IScopedAuthorizationService>();
        public Mock<IAuthorizationService> Authorization { get; } = new(MockBehavior.Loose);
        public Mock<IResourceAccessPolicyService> Access => operation.Access;
        public ConnectedServiceOperationService Operations => operation.Operations;
        public ConnectedServiceOperationTypeResource OperationType => operation.OperationType;
        public SchemaFormatRegistry Formats { get; } = new([new BuiltinJsonSchemaFormatHandler()]);
        public SampleClock Clock { get; } = new();
        public SourceSampleStore Store { get; }
        public SourceSampleService Service { get; }
        public DataSourceOperationAcquisitionBinding Acquisition => operation.Acquisition;
        public Mock<ISourceOperationSampleExecutor> Executor { get; } = new(MockBehavior.Loose);

        public void AllowExecution(RequestContext context) =>
            Authorization.Setup(port => port.EnsurePermissionAsync(context, AuthorizationPermissions.RunsExecute, It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

        public void GrantUse(Resource resource) => operation.GrantUse(resource);

        public void ReturnResponse(SourceSample sample, string value) =>
            Executor.Setup(port => port.ExecuteAsync(sample.Acquisition, Scope, sample.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Json(value));

        public void VerifySingleAcquisition() =>
            Executor.Verify(port => port.ExecuteAsync(It.IsAny<DataSourceOperationAcquisitionBinding>(),
                It.IsAny<ResourceScopeRef>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    private sealed class SampleClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
