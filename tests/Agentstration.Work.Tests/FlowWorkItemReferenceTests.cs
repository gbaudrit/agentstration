using Agentstration.Flows;
using Agentstration.Work;

namespace Agentstration.Work.Tests;

[TestClass]
public sealed class FlowWorkItemReferenceTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public void WorkItemCanReferenceAnExactFlowVersionWithoutEmbeddingDefinition()
    {
        var reference = new FlowReference(new FlowId("technical-router"), "1.0.0", false);
        var item = WorkItem.Create(WorkItemId.New(), TestScope.WorkspaceId, TestScope.PrincipalId, "question", "Help me", Now, flow: reference);
        var restored = WorkItem.Restore(item.ToSnapshot());
        Assert.AreEqual(reference, restored.Flow);
        Assert.Throws<FlowValidationException>(() => WorkItem.Create(WorkItemId.New(), TestScope.WorkspaceId, TestScope.PrincipalId, "question", "Help", Now,
            flow: new FlowReference(new FlowId("technical-router"), "1.0.0", true)));
    }

    private static readonly DateTimeOffset Now = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private static FlowRunScope TestScope { get; } = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), new(Guid.Parse("22222222-2222-2222-2222-222222222222")), Guid.Parse("33333333-3333-3333-3333-333333333333"));
}
