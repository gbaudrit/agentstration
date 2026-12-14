using Agentstration.Flows.Application;

namespace Agentstration.Flows.Tests;

[TestClass]
public sealed class FlowAuthoringContractTests
{
    [TestMethod]
    [TestCategory("Component")]
    public void AgentRoutingTemplateExportsItsEntryStepAndRouterAsYaml()
    {
        var graph = FlowDraftTemplates.Create("AgentRouting");

        var yaml = FlowDraftService.ToYaml(graph);

        StringAssert.Contains(yaml, "entryStep: input");
        StringAssert.Contains(yaml, "type: router");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CoreWorkflowNodeKindsRemainDistinct()
    {
        FlowNodeKind[] coreKinds =
        [
            FlowNodeKind.Input, FlowNodeKind.Agent, FlowNodeKind.Router,
            FlowNodeKind.Condition, FlowNodeKind.Transform, FlowNodeKind.Output
        ];

        CollectionAssert.AllItemsAreUnique(coreKinds);
        Assert.AreEqual(coreKinds.Length, Enum.GetValues<FlowNodeKind>().Count(coreKinds.Contains));
    }
}
