using System.Text.Json;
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
    [TestCategory("Component")]
    [DataRow("", 4)]
    [DataRow(", retries: 0", 0)]
    [DataRow(", retries: 5", 5)]
    [DataRow(", retries: 10", 10)]
    public void OutputConstraintRoundTripsOnlyTheRetryBudget(string settings, int expected)
    {
        var parser = new FlowDraftService(null!, null!, null!, TimeProvider.System);
        var graph = parser.ParseSource($$"""
            entryStep: summarize
            steps:
              - type: agent
                name: summarize
                agent: { resourceId: writer }
                constraints:
                  - { type: outputContract, id: format, correction: obsolete{{settings}} }
            transitions: []
            """, "yaml");

        var yaml = FlowDraftService.ToYaml(graph);
        var json = JsonSerializer.Serialize(graph, JsonSerializerOptions.Web);
        Assert.IsFalse(yaml.Contains("correction:", StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("\"correction\"", StringComparison.Ordinal));
        foreach (var restored in new[] { graph, parser.ParseSource(yaml, "yaml"), parser.ParseSource(json, "json") })
        {
            var step = Assert.IsInstanceOfType<AgentFlowStepDefinition>(restored.Steps.Single());
            var rule = Assert.IsInstanceOfType<FlowOutputContractConstraint>(step.Constraints!.Single());
            Assert.AreEqual(expected, rule.Retries);
        }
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
