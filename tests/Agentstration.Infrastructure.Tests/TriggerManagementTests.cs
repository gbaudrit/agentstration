using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Triggers;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Triggers;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class TriggerManagementTests
{
    private static readonly RequestContext Request = new(
        Guid.Parse("03229929-2aa4-473c-919b-7cae8abeff22"),
        Guid.Parse("f25475cf-2816-405d-bd01-02ea230ea42e"),
        Guid.Parse("e0e759b3-2b12-431e-8992-3d4993f83a18"));
    private static readonly ResourceScopeRef Workspace = ResourceScopeRef.Workspace(Request.WorkspaceId);
    private static readonly TriggerFlowTarget Target = new() { Name = "test-flow" };

    [TestMethod]
    public async Task RawCredentialsInNestedTriggerInputAreRejectedBeforeStorageAndScheduling()
    {
        var context = new CurrentRequestContext();
        using var requestScope = context.Push(Request);
        var store = new Mock<IResourceStore>(MockBehavior.Loose);
        var scheduler = new Mock<ITriggerSchedulerProjection>(MockBehavior.Loose);
        var management = CreateService(context, store.Object, scheduler.Object);
        var resource = Trigger("unsafe", JsonSerializer.SerializeToElement(new { nested = new { apiKey = "raw-value" } }));

        var error = await Assert.ThrowsExactlyAsync<TriggerValidationException>(() => management.CreateAsync(resource, default));

        Assert.AreEqual("trigger_invalid", error.Code);
        Assert.Contains("raw credentials", error.Message);
        store.Verify(s => s.PutExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<TriggerResource>(),
            It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
        scheduler.Verify(s => s.ReconcileAsync(It.IsAny<TriggerResource>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [TestMethod]
    public async Task ExplicitCredentialReferenceIsPreservedWhenCreatingATrigger()
    {
        var context = new CurrentRequestContext();
        using var requestScope = context.Push(Request);
        var store = new Mock<IResourceStore>(MockBehavior.Loose);
        var scheduler = new Mock<ITriggerSchedulerProjection>(MockBehavior.Loose);
        var management = CreateService(context, store.Object, scheduler.Object);
        const string reference = "provider-owned-reference";
        var resource = Trigger("safe-reference", JsonSerializer.SerializeToElement(new { credentialRef = reference }));
        store.Setup(s => s.PutExactAsync(Workspace,
                It.Is<TriggerResource>(value => value.Metadata.Name == resource.Metadata.Name), null, true, default))
            .ReturnsAsync((ResourceScopeRef _, TriggerResource value, string? _, bool _, CancellationToken _) =>
                new StoredResource<TriggerResource>(value, "created-etag", DateTimeOffset.UnixEpoch));
        scheduler.Setup(s => s.ReconcileAsync(It.Is<TriggerResource>(value => value.Metadata.Name == resource.Metadata.Name
            && value.ScopeRef == Workspace), default)).Returns(Task.CompletedTask);

        var stored = await management.CreateAsync(resource, default);

        Assert.AreEqual(Workspace, stored.Value.ScopeRef);
        Assert.AreEqual(reference, stored.Value.Definition.Input.GetProperty("credentialRef").GetString());
    }

    private static TriggerManagementService CreateService(CurrentRequestContext context, IResourceStore store, ITriggerSchedulerProjection scheduler)
    {
        var targetResolver = new Mock<ITriggerTargetValidator>(MockBehavior.Loose);
        targetResolver.Setup(t => t.ResolveAsync(ResourceNamespace.Default, Target, Workspace, false, default))
            .ReturnsAsync(Target with { Namespace = ResourceNamespace.Default, ScopeRef = Workspace, Version = "1.0.0" });
        return new TriggerManagementService(store, new TriggerOperationalContextAdapter(context, context),
            new QuartzTriggerScheduleCalculator(), targetResolver.Object, scheduler, TimeProvider.System);
    }

    private static TriggerResource Trigger(string name, JsonElement input) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = TriggerResourceKinds.Trigger,
        Metadata = new() { Name = name },
        Definition = new()
        {
            DisplayName = name,
            Enabled = false,
            Source = new() { Schedule = new() { Type = TriggerScheduleType.Once, At = DateTimeOffset.UnixEpoch.AddDays(1) } },
            Target = new() { Flow = Target },
            Input = input
        }
    };
}
