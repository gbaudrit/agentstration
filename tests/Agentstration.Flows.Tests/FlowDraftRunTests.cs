using System.Text.Json;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Moq;

namespace Agentstration.Flows.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class FlowDraftRunTests
{
    private static readonly FlowRunScope Scope = new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        new(Guid.Parse("22222222-2222-2222-2222-222222222222")),
        Guid.Parse("33333333-3333-3333-3333-333333333333"));

    [TestMethod]
    public async Task AcceptedDraftRunCarriesItsRevisionGraphAndCaptureOptions()
    {
        var configuration = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "datasource.acquisition/v1" };
        var draft = RoutingDraft() with { Configuration = configuration };
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        repository.Setup(store => store.CreateRunAsync(It.IsAny<FlowRun>(), CancellationToken.None))
            .ReturnsAsync((FlowRun created, CancellationToken _) => new StoredFlowRun(created, "etag", created.CreatedAt));
        repository.Setup(store => store.AppendRunEventAsync(It.IsAny<FlowRunEvent>(), CancellationToken.None))
            .ReturnsAsync((FlowRunEvent created, CancellationToken _) => created);
        var queue = new Mock<IFlowRunQueue>(MockBehavior.Loose);
        queue.Setup(work => work.EnqueueAsync(It.IsAny<FlowRunQueueItem>(), CancellationToken.None))
            .Returns(ValueTask.CompletedTask);
        var service = CreateService(repository.Object, queue.Object);
        var input = JsonSerializer.SerializeToElement(new { prompt = "Review this SQL query" });

        var stored = await service.CreateDraftAsync(draft, FlowRunTrigger.Manual, "designer", "draft-test", input,
            Scope, CancellationToken.None, persistToolResponses: false, persistToolArguments: true);

        var run = stored.Value;
        Assert.AreEqual(FlowDefinitionState.Draft, run.DefinitionState);
        Assert.AreEqual(draft.Revision, run.DraftRevision);
        Assert.AreEqual(draft.FlowId, run.DefinitionSnapshot.FlowId);
        Assert.AreEqual(Scope.ScopeRef, run.DefinitionSnapshot.ScopeRef);
        Assert.IsNotNull(run.DefinitionSnapshot.Graph);
        configuration.Clear();
        Assert.AreEqual("datasource.acquisition/v1", run.DefinitionSnapshot.Metadata[FlowMetadataKeys.Contract]);
        Assert.AreEqual(draft.DefinitionHash, FlowDefinitionHash.Compute(run.DefinitionSnapshot.Graph));
        Assert.AreEqual(draft.DefinitionHash, run.DefinitionHash);
        Assert.IsFalse(string.IsNullOrWhiteSpace(run.DefinitionSnapshotId));
        Assert.IsTrue(JsonElement.DeepEquals(input, run.Input));
        Assert.AreEqual(true, run.PersistToolArguments);
        Assert.AreEqual(false, run.PersistToolResponses);
        queue.Verify(work => work.EnqueueAsync(new FlowRunQueueItem(run.Id, Scope), CancellationToken.None), Times.Once);
    }

    [TestMethod]
    public async Task MissingPromptRejectsTheDraftRunBeforePersistenceAndDispatch()
    {
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        var queue = new Mock<IFlowRunQueue>(MockBehavior.Loose);
        var service = CreateService(repository.Object, queue.Object);

        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            service.CreateDraftAsync(RoutingDraft(), FlowRunTrigger.Manual, "designer", "invalid-draft-test",
                JsonSerializer.SerializeToElement(new { }), Scope, CancellationToken.None));

        Assert.AreEqual("flow_input_required", error.Code);
        Assert.AreEqual("flow-input", error.ContractFailure?.Boundary);
        Assert.AreEqual("$.prompt", error.ContractFailure?.Path);
        repository.Verify(store => store.CreateRunAsync(It.IsAny<FlowRun>(), It.IsAny<CancellationToken>()), Times.Never);
        queue.Verify(work => work.EnqueueAsync(It.IsAny<FlowRunQueueItem>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static FlowDraft RoutingDraft() => new()
    {
        Id = "designer-draft",
        FlowId = new("designer-flow"),
        WorkspaceId = Scope.WorkspaceId,
        Revision = 2,
        DisplayName = "Designer Flow",
        Definition = FlowDraftTemplates.Create("AgentRouting"),
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch
    };

    private static FlowRunService CreateService(IFlowRepository repository, IFlowRunQueue queue) =>
        new(repository, queue, new Mock<IFlowRunCancellationRegistry>(MockBehavior.Loose).Object,
            new NullFlowRunEventSink(), TimeProvider.System);
}
