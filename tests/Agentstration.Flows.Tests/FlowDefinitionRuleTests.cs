using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Resources;

namespace Agentstration.Flows.Tests;

[TestClass]
public sealed class FlowDefinitionRuleTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public void RoutingWorkflowOrchestrationAndCompositeValidateStructure()
    {
        Assert.Throws<FlowValidationException>(() => FlowValidator.Validate(Definition("routing",
            new RoutingFlowDefinition(FlowRoutingStrategy.Capabilities, []))));
        Assert.Throws<FlowValidationException>(() => FlowValidator.Validate(Definition("workflow-entry",
            new WorkflowFlowDefinition("missing", [new FlowNode("start", FlowNodeKind.Function)], []))));
        Assert.Throws<FlowValidationException>(() => FlowValidator.Validate(Definition("workflow-edge",
            new WorkflowFlowDefinition("start", [new FlowNode("start", FlowNodeKind.Function)], [new FlowEdge("start", "missing")]))));
        Assert.Throws<FlowValidationException>(() => FlowValidator.Validate(Definition("orchestration",
            new OrchestrationFlowDefinition([], new SequentialOrchestrationPattern()))));
        Assert.Throws<FlowValidationException>(() => FlowValidator.Validate(Definition("self",
            new CompositeFlowDefinition(FlowCompositionMode.Sequential, [new FlowReference(new FlowId("self"), "1.0.0", false)]))));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void OrchestrationValidationEnforcesBoundsAndHandoffReachability()
    {
        var participants = new[] { "agent-a", "agent-b", "agent-c" }
            .Select(id => new FlowTargetReference(FlowTargetKind.Agent, id))
            .ToArray();

        AssertValidationCode(
            "group_chat_iterations_invalid",
            new OrchestrationFlowDefinition(participants, new GroupChatOrchestrationPattern(FlowValidator.MaximumGroupChatIterations + 1)));
        AssertValidationCode(
            "handoff_participant_unreachable",
            new OrchestrationFlowDefinition(participants, new HandoffOrchestrationPattern(
                "agent-a",
                [new FlowHandoff("agent-a", "agent-b")])));
        AssertValidationCode(
            "handoff_route_duplicate",
            new OrchestrationFlowDefinition(participants[..2], new HandoffOrchestrationPattern(
                "agent-a",
                [new FlowHandoff("agent-a", "agent-b"), new FlowHandoff("agent-a", "agent-b")])));
        AssertValidationCode(
            "magentic_limits_invalid",
            new OrchestrationFlowDefinition(participants[..2], new MagenticOrchestrationPattern(
                new FlowTargetReference(FlowTargetKind.Agent, "manager"),
                MaximumRounds: FlowValidator.MaximumMagenticRounds + 1)));
        AssertValidationCode(
            "orchestration_participant_duplicate",
            new OrchestrationFlowDefinition([participants[0], participants[0]], new SequentialOrchestrationPattern()));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void EveryFlowDefinitionRoundTripsWithDiscriminator()
    {
        FlowDefinition[] definitions =
        [
            new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent-a")),
            new RoutingFlowDefinition(FlowRoutingStrategy.Capabilities, [new FlowTargetReference(FlowTargetKind.Agent, "expert")]),
            new WorkflowFlowDefinition("start", [new FlowNode("start", FlowNodeKind.Function)], []),
            new OrchestrationFlowDefinition(
                [new FlowTargetReference(FlowTargetKind.Agent, "agent-a"), new FlowTargetReference(FlowTargetKind.Agent, "agent-b")],
                new ConcurrentOrchestrationPattern()),
            new CompositeFlowDefinition(FlowCompositionMode.Sequential, [new FlowReference(new FlowId("child"), "1.0.0", false)])
        ];

        foreach (var definition in definitions)
        {
            var json = JsonSerializer.Serialize(definition, JsonOptions);
            StringAssert.Contains(json, "flowKind");
            var restored = JsonSerializer.Deserialize<FlowDefinition>(json, JsonOptions);
            Assert.AreEqual(definition.GetType(), restored!.GetType());
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void EveryOrchestrationPatternRoundTripsWithoutRuntimeTypes()
    {
        FlowOrchestrationPattern[] patterns =
        [
            new SequentialOrchestrationPattern(),
            new ConcurrentOrchestrationPattern(),
            new HandoffOrchestrationPattern("agent-a", [new FlowHandoff("agent-a", "agent-b")]),
            new GroupChatOrchestrationPattern(),
            new MagenticOrchestrationPattern(new FlowTargetReference(FlowTargetKind.Agent, "manager"))
        ];

        foreach (var pattern in patterns)
        {
            var json = JsonSerializer.Serialize(pattern, JsonOptions);
            StringAssert.Contains(json, "strategy");
            Assert.IsFalse(json.Contains("Microsoft.Agents", StringComparison.Ordinal));
            var restored = JsonSerializer.Deserialize<FlowOrchestrationPattern>(json, JsonOptions);
            Assert.AreEqual(pattern.GetType(), restored!.GetType());
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DirectFlowRequiresExactlyOneTypedTarget()
    {
        var valid = Definition("direct", new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "sql-expert")));
        FlowValidator.Validate(valid);
        var exception = Assert.Throws<FlowValidationException>(() => FlowValidator.Validate(Definition("invalid", new DirectFlowDefinition(null!))));
        Assert.AreEqual("flow_target_required", exception.Code);
        Assert.Throws<FlowValidationException>(() => FlowValidator.Validate(Definition("direct-flow",
            new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Flow, "child")))));
    }


    private static readonly DateTimeOffset Now = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private static void AssertValidationCode(string code, FlowDefinition definition)
    {
        var exception = Assert.ThrowsExactly<FlowValidationException>(() => FlowValidator.Validate(Definition($"invalid-{code}", definition)));
        Assert.AreEqual(code, exception.Code);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static FlowResource Definition(string name, FlowDefinition definition) => new(ResourceScopeRef.Workspace(TestScope.WorkspaceId.Value), new FlowId(name), name, null, "1.0.0", true, null, definition, new Dictionary<string, string>(), Now, Now);

    private static FlowRunScope TestScope { get; } = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), new(Guid.Parse("22222222-2222-2222-2222-222222222222")), Guid.Parse("33333333-3333-3333-3333-333333333333"));
}
