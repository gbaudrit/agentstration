using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Web.FlowDesigner.Components;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.FlowDesigner.Tests;

[TestClass]
public sealed class FlowTopologyProjectorTests
{
    internal static FlowGraphDefinition ClassificationGraph(bool vertical, bool explicitResult)
    {
        // Same topology as rss-2-0-complete/zz-20-classification-flow.yaml.
        return new FlowGraphDefinition
        {
            EntryStep = "input",
            Designer = new FlowDesignerMetadata { PreferredLayout = vertical ? "Vertical" : "Horizontal" },
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new ForeachFlowStepDefinition { Name = "read-actualites", Source = ClassificationSource("actualites") },
                new AgentFlowStepDefinition { Name = "classify-actualite", Agent = new("nantes-item-classifier") },
                new TransformFlowStepDefinition { Name = "enrich-actualite" },
                new ForeachFlowStepDefinition { Name = "read-alertes", Source = ClassificationSource("alertes") },
                new AgentFlowStepDefinition { Name = "classify-alerte", Agent = new("nantes-item-classifier") },
                new TransformFlowStepDefinition { Name = "enrich-alerte" },
                new OutputFlowStepDefinition { Name = "completed" },
                new OutputFlowStepDefinition { Name = "failed", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("start", "input", "completed", "read-actualites"),
                new("dispatch-actualite", "read-actualites", "process", "classify-actualite"),
                new("actualite-classified", "classify-actualite", "success", "enrich-actualite"),
                new("return-actualite", "enrich-actualite", "completed", "read-actualites") { TargetInput = explicitResult ? "result" : null },
                new("actualite-failed", "classify-actualite", "error", "failed"),
                new("query-actualites-failed", "read-actualites", "error", "failed"),
                new("read-alertes", "read-actualites", "completed", "read-alertes"),
                new("dispatch-alerte", "read-alertes", "process", "classify-alerte"),
                new("alerte-classified", "classify-alerte", "success", "enrich-alerte"),
                new("return-alerte", "enrich-alerte", "completed", "read-alertes") { TargetInput = explicitResult ? "result" : null },
                new("alerte-failed", "classify-alerte", "error", "failed"),
                new("query-alertes-failed", "read-alertes", "error", "failed"),
                new("finish", "read-alertes", "completed", "completed")
            ]
        };

        static FlowCollectionSource ClassificationSource(string unit) => new()
        {
            Kind = "knowledge",
            Resource = new("nantes-metropole-knowledge-local", ResourceScopeRef.Instance, ResourceNamespace.Default),
            Output = unit,
            Operation = "query",
            Arguments = JsonSerializer.SerializeToElement(new { filter = "not-for-display" })
        };
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public void ProcessReturnsStayBesideTheirOwnChainAndPreserveSharedFailurePaths(bool vertical, bool explicitResult)
    {
        var graph = ClassificationGraph(vertical, explicitResult);
        var preview = FlowTopologyProjector.ProjectPreview(WorkflowDefinition(), graph);
        double Axis(string key) => vertical ? preview.FindBySelection(key)!.Y : preview.FindBySelection(key)!.X;
        double Depth(string key) => vertical ? preview.FindBySelection(key)!.X : preview.FindBySelection(key)!.Y;
        Assert.IsTrue(Axis("input") < Axis("read-actualites") && Axis("read-actualites") < Axis("failed"));
        Assert.IsTrue(Axis("failed") < Axis("read-alertes") && Axis("read-alertes") < Axis("completed"));
        Assert.AreEqual(Depth("input"), Depth("completed"));
        foreach (var item in new[] { "actualite", "alerte" })
        {
            Assert.AreEqual(Axis($"read-{item}s"), Axis($"classify-{item}"));
            Assert.AreEqual(Axis($"read-{item}s"), Axis($"enrich-{item}"));
            Assert.IsTrue(Depth("failed") < Depth($"classify-{item}") && Depth($"classify-{item}") < Depth($"enrich-{item}"));
        }
        Assert.IsEmpty(graph.Designer.NodePositions);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var cut = context.Render<FlowTopologyViewer>(p => p.Add(c => c.Graph, preview).Add(c => c.InitiallyFit, true));
        Assert.HasCount(graph.Steps.Count, cut.FindAll(".topology-node"));
        Assert.HasCount(graph.Transitions.Count, cut.FindAll("path[data-edge-id]"));
        Assert.HasCount(graph.Transitions.Count, cut.FindAll(".edge-label-wrap"));
        Assert.HasCount(2, cut.FindAll(".topology-node.foreach .flow-collection-caption"));
        foreach (var unit in new[] { "actualites", "alertes" })
        {
            var card = cut.FindAll(".topology-node.foreach").Single(element => element.QuerySelector(".node-copy strong")!.TextContent == $"read-{unit}");
            Assert.AreEqual(unit, card.QuerySelector(".flow-collection-caption strong")!.TextContent);
            Assert.AreEqual("nantes-metropole-knowledge-local", card.QuerySelector(".flow-collection-caption > span")!.TextContent);
            StringAssert.Contains(card.GetAttribute("aria-label"), $"Source default/nantes-metropole-knowledge-local · Instance / {unit}");
        }
        Assert.DoesNotContain("not-for-display", cut.Markup);
        var run = Run(WorkflowDefinition(), graph) with
        {
            Steps = [new FlowStepRun { StepName = "classify-alerte", StepType = "agent", Status = FlowStepRunStatus.Failed, SelectedTransition = "alerte-failed" }]
        };
        var observed = FlowTopologyProjector.ProjectPreview(run);
        Assert.AreEqual("alertes", observed.FindBySelection("read-alertes")!.Subtitle);
        Assert.AreEqual(FlowTopologyEdgeState.Failed, observed.Edges.Single(edge => edge.Id == "alerte-failed").State);
        Assert.AreEqual(FlowTopologyEdgeState.Inactive, observed.Edges.Single(edge => edge.Id == "alerte-classified").State);
    }

    [TestMethod]
    public void BranchingProcessFallsBackToForwardRanksWithoutDroppingReturns()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new ForeachFlowStepDefinition { Name = "items" },
                new ConditionFlowStepDefinition { Name = "choose", Mode = "Simple" },
                new TransformFlowStepDefinition { Name = "first" },
                new TransformFlowStepDefinition { Name = "second" },
                new OutputFlowStepDefinition { Name = "end" }
            ],
            Transitions =
            [
                new("start", "input", "completed", "items"),
                new("dispatch", "items", "process", "choose"),
                new("yes", "choose", "true", "first"),
                new("no", "choose", "false", "second"),
                new("return-first", "first", "completed", "items") { TargetInput = "result" },
                new("return-second", "second", "completed", "items") { TargetInput = "result" },
                new("finish", "items", "completed", "end")
            ]
        };
        var preview = FlowTopologyProjector.ProjectPreview(WorkflowDefinition(), graph);
        Assert.HasCount(graph.Transitions.Count, preview.Edges);
        Assert.IsNull(preview.FindBySelection("items")!.Subtitle);
        Assert.IsTrue(preview.FindBySelection("items")!.X < preview.FindBySelection("choose")!.X);
        Assert.IsTrue(preview.FindBySelection("choose")!.X < preview.FindBySelection("first")!.X);
        Assert.AreNotEqual(preview.FindBySelection("first")!.Y, preview.FindBySelection("second")!.Y);
    }

    [TestMethod]
    public void PreviewArrangesOverlappingDesignerNodesWithoutChangingSavedPositions()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "agent", Agent = new("welcome-agent") },
                new OutputFlowStepDefinition { Name = "output" }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-output", "agent", "success", "output")
            ],
            Designer = new FlowDesignerMetadata
            {
                NodePositions = new Dictionary<string, FlowNodePosition>
                {
                    ["input"] = new(0, 0),
                    ["agent"] = new(0, 0),
                    ["output"] = new(0, 0)
                }
            }
        };

        var preview = FlowTopologyProjector.ProjectPreview(WorkflowDefinition(), graph);

        Assert.IsTrue(preview.FindBySelection("input")!.X < preview.FindBySelection("agent")!.X);
        Assert.IsTrue(preview.FindBySelection("agent")!.X < preview.FindBySelection("output")!.X);
        Assert.HasCount(2, preview.Edges);
        Assert.AreEqual(new FlowNodePosition(0, 0), graph.Designer.NodePositions["agent"]);
        Assert.AreEqual(0d, FlowTopologyProjector.Project(WorkflowDefinition(), graph).FindBySelection("agent")!.X);
    }

    [TestMethod]
    public void RunPreviewArrangesTheSnapshotAndPreservesExecutionState()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "agent", Agent = new("welcome-agent") },
                new OutputFlowStepDefinition { Name = "completed" },
                new OutputFlowStepDefinition { Name = "error" }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-completed", "agent", "success", "completed"),
                new("agent-error", "agent", "error", "error")
            ],
            Designer = new FlowDesignerMetadata
            {
                NodePositions = new Dictionary<string, FlowNodePosition>
                {
                    ["input"] = new(0, 0),
                    ["agent"] = new(420, 360),
                    ["completed"] = new(900, 0),
                    ["error"] = new(980, 420)
                }
            }
        };
        var run = Run(WorkflowDefinition(), graph) with
        {
            Steps =
            [
                new FlowStepRun { StepName = "input", StepType = "input", Status = FlowStepRunStatus.Succeeded, SelectedTransition = "input-agent" },
                new FlowStepRun { StepName = "agent", StepType = "agent", Status = FlowStepRunStatus.Succeeded, SelectedTransition = "agent-completed" },
                new FlowStepRun { StepName = "completed", StepType = "output", Status = FlowStepRunStatus.Succeeded },
                new FlowStepRun { StepName = "error", StepType = "output", Status = FlowStepRunStatus.Skipped }
            ]
        };

        var topology = FlowTopologyProjector.ProjectPreview(run);

        var input = topology.FindBySelection("input")!;
        var agent = topology.FindBySelection("agent")!;
        var completed = topology.FindBySelection("completed")!;
        var error = topology.FindBySelection("error")!;
        Assert.IsTrue(input.X < agent.X);
        Assert.IsTrue(agent.X < completed.X);
        Assert.AreEqual(completed.X, error.X);
        Assert.AreNotEqual(completed.Y, error.Y);
        Assert.AreEqual("Succeeded", agent.Status);
        Assert.AreEqual("Skipped", error.Status);
        Assert.AreEqual(FlowTopologyEdgeState.Observed, topology.Edges.Single(edge => edge.Id == "agent-completed").State);
        Assert.AreEqual(FlowTopologyEdgeState.Inactive, topology.Edges.Single(edge => edge.Id == "agent-error").State);
        Assert.AreEqual(new FlowNodePosition(420, 360), graph.Designer.NodePositions["agent"]);
    }

    [TestMethod]
    public void RunPreviewArrangesArbitraryAgentAndFlowStepCountsByGraphDepth()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "triage", Agent = new("triage-agent") },
                new FlowCallStepDefinition { Name = "delegate", Flow = new("child-flow") },
                new AgentFlowStepDefinition { Name = "review", Agent = new("review-agent") },
                new AgentFlowStepDefinition { Name = "audit", Agent = new("audit-agent") },
                new OutputFlowStepDefinition { Name = "completed" },
                new OutputFlowStepDefinition { Name = "rejected" }
            ],
            Transitions =
            [
                new("input-triage", "input", "completed", "triage"),
                new("triage-delegate", "triage", "success", "delegate"),
                new("delegate-review", "delegate", "success", "review"),
                new("delegate-audit", "delegate", "audit", "audit"),
                new("review-completed", "review", "success", "completed"),
                new("audit-completed", "audit", "success", "completed"),
                new("review-rejected", "review", "error", "rejected")
            ],
            Designer = new FlowDesignerMetadata { PreferredLayout = "Vertical" }
        };

        var topology = FlowTopologyProjector.ProjectPreview(Run(WorkflowDefinition(), graph));

        var input = topology.FindBySelection("input")!;
        var triage = topology.FindBySelection("triage")!;
        var delegatedFlow = topology.FindBySelection("delegate")!;
        var review = topology.FindBySelection("review")!;
        var audit = topology.FindBySelection("audit")!;
        var completed = topology.FindBySelection("completed")!;
        var rejected = topology.FindBySelection("rejected")!;
        Assert.AreEqual("horizontal", topology.Layout);
        Assert.IsTrue(input.X < triage.X);
        Assert.IsTrue(triage.X < delegatedFlow.X);
        Assert.IsTrue(delegatedFlow.X < review.X);
        Assert.AreEqual(review.X, audit.X);
        Assert.AreNotEqual(review.Y, audit.Y);
        Assert.IsTrue(review.X < completed.X);
        Assert.AreEqual(completed.X, rejected.X);
        Assert.AreNotEqual(completed.Y, rejected.Y);
        Assert.AreEqual("flow", delegatedFlow.Type);
        Assert.HasCount(graph.Steps.Count, topology.Nodes);
        Assert.HasCount(graph.Transitions.Count, topology.Edges);
    }

    [TestMethod]
    public void SelectedErrorTransitionIsProjectedAsFailedInsteadOfObserved()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "fetch",
            Steps =
            [
                new ToolFlowStepDefinition { Name = "fetch", Tool = new("rest.get") },
                new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions = [new("fetch-failure", "fetch", "error", "failure")]
        };
        var run = Run(WorkflowDefinition(), graph) with
        {
            Steps =
            [
                new FlowStepRun
                {
                    StepName = "fetch",
                    StepType = "tool",
                    Status = FlowStepRunStatus.Failed,
                    SelectedTransition = "fetch-failure"
                },
                new FlowStepRun { StepName = "failure", StepType = "output", Status = FlowStepRunStatus.Failed }
            ]
        };

        var topology = FlowTopologyProjector.ProjectPreview(run);

        Assert.AreEqual(FlowTopologyEdgeState.Failed, topology.Edges.Single().State);
    }

    [TestMethod]
    public void WorkflowProjectionPreservesBranchesPositionsAndConditions()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new ConditionFlowStepDefinition { Name = "decision", Mode = "Simple" },
                new OutputFlowStepDefinition { Name = "accepted" },
                new OutputFlowStepDefinition { Name = "rejected", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("to-decision", "input", "completed", "decision"),
                new("yes", "decision", "true", "accepted", "${input.approved}"),
                new("no", "decision", "false", "rejected")
            ],
            Designer = new FlowDesignerMetadata
            {
                NodePositions = new Dictionary<string, FlowNodePosition>
                {
                    ["input"] = new(10, 20),
                    ["decision"] = new(200, 20),
                    ["accepted"] = new(400, 0),
                    ["rejected"] = new(400, 140)
                }
            }
        };

        var topology = FlowTopologyProjector.Project(WorkflowDefinition(), graph);

        Assert.HasCount(4, topology.Nodes);
        Assert.HasCount(3, topology.Edges);
        Assert.AreEqual(10d, topology.FindBySelection("input")!.X);
        Assert.AreEqual(FlowTopologyEdgeKind.Conditional, topology.Edges.Single(edge => edge.Id == "yes").Kind);
        Assert.AreEqual("true · ${input.approved}", topology.Edges.Single(edge => edge.Id == "yes").Label);
        Assert.AreNotEqual(topology.FindBySelection("accepted")!.Y, topology.FindBySelection("rejected")!.Y);
    }

    [TestMethod]
    public void ConcurrentProjectionUsesFanOutInsteadOfParticipantSequence()
    {
        var definition = Orchestration(new ConcurrentOrchestrationPattern());

        var topology = FlowTopologyProjector.Project(definition);

        Assert.AreEqual("fan-out", topology.Layout);
        Assert.HasCount(2, topology.Edges.Where(edge => edge.From == "system:input"));
        Assert.IsFalse(topology.Edges.Any(edge => edge.From == "participant:researcher" && edge.To == "participant:reviewer"));
    }

    [TestMethod]
    public void HandoffProjectionShowsDirectedRoutesAndObservedTransfer()
    {
        var definition = Orchestration(new HandoffOrchestrationPattern(
            "researcher",
            [new FlowHandoff("researcher", "reviewer"), new FlowHandoff("reviewer", "researcher")],
            Autonomous: true));
        var run = Run(definition);
        var events = new[]
        {
            Event(1, "researcher"),
            HandoffEvent(2, "researcher", "reviewer"),
            Event(3, "reviewer")
        };

        var topology = FlowTopologyProjector.Project(run, events);

        Assert.IsTrue(topology.FindBySelection("researcher")!.IsInitial);
        Assert.AreEqual(FlowTopologyEdgeState.Observed,
            topology.Edges.Single(edge => edge.Id == "handoff-entry").State);
        Assert.AreEqual(FlowTopologyEdgeState.Observed,
            topology.Edges.Single(edge => edge.From == "participant:researcher" && edge.To == "participant:reviewer").State);
        Assert.Contains("#1", topology.Edges.Single(edge => edge.From == "participant:researcher" && edge.To == "participant:reviewer").Label!, StringComparison.Ordinal);
        Assert.AreEqual(FlowTopologyEdgeState.Declared,
            topology.Edges.Single(edge => edge.From == "participant:reviewer" && edge.To == "participant:researcher").State);
        Assert.HasCount(1, topology.Transfers);
        Assert.AreEqual(new FlowTopologyTransfer(1, "researcher", "reviewer", 2), topology.Transfers[0]);
    }

    [TestMethod]
    public void HandoffProjectionNumbersRepeatedTransfersInExecutionOrder()
    {
        var definition = Orchestration(new HandoffOrchestrationPattern(
            "researcher",
            [new FlowHandoff("researcher", "reviewer"), new FlowHandoff("reviewer", "researcher")],
            Autonomous: true));
        var events = new[]
        {
            HandoffEvent(10, "researcher", "reviewer"),
            HandoffEvent(20, "reviewer", "researcher"),
            HandoffEvent(30, "researcher", "reviewer")
        };

        var topology = FlowTopologyProjector.Project(Run(definition), events);

        Assert.HasCount(3, topology.Transfers);
        Assert.AreEqual("handoff · #1, #3",
            topology.Edges.Single(edge => edge.From == "participant:researcher" && edge.To == "participant:reviewer").Label);
        Assert.AreEqual("handoff · #2",
            topology.Edges.Single(edge => edge.From == "participant:reviewer" && edge.To == "participant:researcher").Label);
    }

    [TestMethod]
    public void SucceededHandoffProjectionHighlightsObservedTerminalRoute()
    {
        var definition = Orchestration(new HandoffOrchestrationPattern(
            "researcher",
            [new FlowHandoff("researcher", "reviewer")],
            Autonomous: true));
        var run = Run(definition) with { Status = FlowRunStatus.Succeeded };

        var topology = FlowTopologyProjector.Project(run, [Event(1, "researcher"), Event(2, "reviewer")]);

        Assert.AreEqual(FlowTopologyEdgeState.Declared,
            topology.Edges.Single(edge => edge.Id == "terminal:researcher").State);
        Assert.AreEqual(FlowTopologyEdgeState.Observed,
            topology.Edges.Single(edge => edge.Id == "terminal:reviewer").State);
    }

    [TestMethod]
    public void HandoffProjectionRanksParticipantsFromInitialRouteAndLeavesRoomBetweenLanes()
    {
        var definition = new OrchestrationFlowDefinition(
            [
                new(FlowTargetKind.Agent, "welcome"),
                new(FlowTargetKind.Agent, "solution-advisor"),
                new(FlowTargetKind.Agent, "technical-expert"),
                new(FlowTargetKind.Agent, "integration-expert")
            ],
            new HandoffOrchestrationPattern(
                "welcome",
                [
                    new("welcome", "solution-advisor"),
                    new("welcome", "technical-expert"),
                    new("solution-advisor", "integration-expert"),
                    new("technical-expert", "integration-expert"),
                    new("integration-expert", "welcome")
                ]));

        var topology = FlowTopologyProjector.Project(definition);

        Assert.AreEqual(FlowTopologyEdgeState.Declared,
            topology.Edges.Single(edge => edge.Id == "handoff-entry").State);
        var welcome = topology.FindBySelection("welcome")!;
        var advisor = topology.FindBySelection("solution-advisor")!;
        var technical = topology.FindBySelection("technical-expert")!;
        var integration = topology.FindBySelection("integration-expert")!;
        var output = topology.Nodes.Single(node => node.Id == "system:output");
        Assert.IsTrue(advisor.X - welcome.X >= 300);
        Assert.AreEqual(advisor.X, technical.X);
        Assert.IsTrue(Math.Abs(advisor.Y - technical.Y) >= 170);
        Assert.IsTrue(integration.X - advisor.X >= 300);
        Assert.IsTrue(output.X - integration.X >= 300);
    }

    [TestMethod]
    public void GroupChatProjectionUsesSharedConversationHubAndObservedTurnOrder()
    {
        var definition = Orchestration(new GroupChatOrchestrationPattern(8));

        var topology = FlowTopologyProjector.Project(Run(definition), [Event(1, "researcher"), Event(2, "reviewer")]);

        Assert.AreEqual("hub", topology.Layout);
        Assert.IsTrue(topology.Nodes.Single(node => node.Id == "coordinator:conversation").IsCoordinator);
        Assert.HasCount(2, topology.Edges.Where(edge => edge.Kind == FlowTopologyEdgeKind.Collaboration && edge.Bidirectional));
        Assert.IsTrue(topology.Edges.Any(edge => edge.Kind == FlowTopologyEdgeKind.Dynamic && edge.State == FlowTopologyEdgeState.Observed));
        Assert.AreEqual(1, topology.FindBySelection("researcher")!.TurnCount);
    }

    [TestMethod]
    public void MagenticProjectionKeepsManagerDistinctFromParticipants()
    {
        var definition = Orchestration(new MagenticOrchestrationPattern(new(FlowTargetKind.Agent, "manager"), MaximumRounds: 6));

        var topology = FlowTopologyProjector.Project(definition);

        var manager = topology.Nodes.Single(node => node.Id == "coordinator:manager");
        Assert.IsTrue(manager.IsCoordinator);
        Assert.AreEqual("manager", manager.SelectionKey);
        Assert.HasCount(2, topology.Nodes.Where(node => node.Id.StartsWith("participant:", StringComparison.Ordinal)));
        Assert.HasCount(2, topology.Edges.Where(edge => edge.From == manager.Id && edge.Kind == FlowTopologyEdgeKind.Collaboration));
    }

    [TestMethod]
    public void RunProjectionHighlightsSelectedWorkflowTransitionAndStatuses()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" }, new OutputFlowStepDefinition { Name = "output" }, new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error }],
            Transitions = [new("success", "input", "completed", "output"), new("failed", "input", "failed", "failure")]
        };
        var run = Run(WorkflowDefinition(), graph) with
        {
            Steps =
            [
                new FlowStepRun { StepName = "input", StepType = "input", Status = FlowStepRunStatus.Succeeded, SelectedTransition = "success" },
                new FlowStepRun { StepName = "output", StepType = "output", Status = FlowStepRunStatus.Succeeded },
                new FlowStepRun { StepName = "failure", StepType = "output", Status = FlowStepRunStatus.Skipped }
            ]
        };

        var topology = FlowTopologyProjector.Project(run);

        Assert.AreEqual(FlowTopologyEdgeState.Observed, topology.Edges.Single(edge => edge.Id == "success").State);
        Assert.AreEqual(FlowTopologyEdgeState.Inactive, topology.Edges.Single(edge => edge.Id == "failed").State);
        Assert.AreEqual("Skipped", topology.FindBySelection("failure")!.Status);
    }

    private static WorkflowFlowDefinition WorkflowDefinition() => new(
        "input",
        [new FlowNode("input", FlowNodeKind.Input)],
        []);

    private static OrchestrationFlowDefinition Orchestration(FlowOrchestrationPattern pattern) => new(
        [new(FlowTargetKind.Agent, "researcher"), new(FlowTargetKind.Agent, "reviewer")],
        pattern);

    private static FlowRun Run(FlowDefinition definition, FlowGraphDefinition? graph = null) => new()
    {
        WorkspaceId = WorkspaceId,
        Id = "run-1",
        FlowId = new("flow"),
        FlowVersion = "1.0.0",
        Input = JsonSerializer.SerializeToElement(new { prompt = "test" }),
        CreatedAt = DateTimeOffset.UtcNow,
        Scope = new FlowRunScope(Guid.Empty, WorkspaceId, Guid.Empty),
        DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Workspace(WorkspaceId.Value), new("flow"), "1.0.0", null, definition, new Dictionary<string, string>(), DateTimeOffset.UtcNow, graph)
    };

    private static FlowRunEvent Event(long sequence, string participant) => new(
        WorkspaceId,
        "run-1",
        sequence,
        FlowRunEventType.ParticipantTurnStarted,
        participant,
        JsonSerializer.SerializeToElement(new { turn = sequence }),
        DateTimeOffset.UtcNow);

    private static FlowRunEvent HandoffEvent(long sequence, string from, string to) => new(
        WorkspaceId,
        "run-1",
        sequence,
        FlowRunEventType.ParticipantHandoff,
        from,
        JsonSerializer.SerializeToElement(new { from, to }),
        DateTimeOffset.UtcNow);

    private static readonly Agentstration.Resources.WorkspaceId WorkspaceId = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
}
