using Agentstration.Application.Work;
using Agentstration.Resources;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Work.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class WorkSubmissionTests
{
    [TestMethod]
    public async Task WorkIsRejectedBeforeQueueingWithoutAnExecutionScope()
    {
        var repository = new Mock<IWorkItemRepository>(MockBehavior.Loose);
        var gateway = new Mock<IWorkExecutionGateway>(MockBehavior.Loose);
        var work = new WorkItemService(repository.Object, gateway.Object, TimeProvider.System,
            NullLogger<WorkItemService>.Instance, eventSinks: [], executionScopeAccessors: []);
        var workspace = new WorkspaceId(Guid.Parse("0fa45d4e-7d61-4424-824c-5be0c912cb54"));
        var command = new SubmitWorkItemCommand(workspace, "analysis", "Run");

        var error = await Assert.ThrowsExactlyAsync<WorkValidationException>(() => work.SubmitAsync(command, default));

        Assert.AreEqual("work_execution_scope_required", error.Code);
        repository.Verify(r => r.CreateAsync(It.IsAny<WorkItem>(), It.IsAny<CancellationToken>()), Times.Never());
        gateway.Verify(g => g.RequestExecutionAsync(It.IsAny<WorkExecutionRequest>(), It.IsAny<CancellationToken>()), Times.Never());
    }
}
