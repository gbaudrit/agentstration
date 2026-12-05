using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Infrastructure.Flows;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Work;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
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
    public async Task FlowServicePersistsVersionsResolvesActiveAndEnforcesConcurrency()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var created = await fixture.Service.CreateAsync(TestScope.WorkspaceId, new CreateFlowCommand("technical-router", "Routes work", "1.0.0", true,
            new RoutingFlowDefinition(FlowRoutingStrategy.Capabilities, [new FlowTargetReference(FlowTargetKind.Agent, "technical-expert")])), default);
        var published = await fixture.Service.PublishVersionAsync(TestScope.WorkspaceId, created.Value.Id, "1.0.0", true, default);
        var precise = await fixture.Service.GetVersionAsync(TestScope.WorkspaceId, created.Value.Id, "1.0.0", default);
        var resolved = await fixture.Service.ResolveAsync(TestScope.WorkspaceId, new FlowReference(created.Value.Id), default);

        Assert.AreEqual(JsonSerializer.Serialize(published.Value, JsonOptions), JsonSerializer.Serialize(precise!.Value, JsonOptions));
        Assert.AreEqual("1.0.0", resolved.Version);
        Assert.AreEqual("1.0.0", (await fixture.Service.GetAsync(TestScope.WorkspaceId, created.Value.Id, default))!.Value.ActiveVersion);
        await Assert.ThrowsAsync<FlowConcurrencyException>(() => fixture.Service.UpdateAsync(TestScope.WorkspaceId, created.Value.Id,
            new UpdateFlowCommand("Changed", "1.1.0", true, created.Value.Definition), "\"stale\"", default));
        var duplicate = await Assert.ThrowsAsync<FlowValidationException>(() => fixture.Service.PublishVersionAsync(TestScope.WorkspaceId, created.Value.Id, "1.0.0", true, default));
        Assert.AreEqual("flow_version_already_published", duplicate.Code);
    }

    [TestMethod]
    public async Task ManagedFlowCanOnlyBeChangedByItsExactManager()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var manager = ResourceGovernance.Core("agentstration.core", "1.0.0");
        StoredFlow created;
        using (fixture.Governance.Push(manager))
            created = await fixture.Service.CreateAsync(TestScope.WorkspaceId, new CreateFlowCommand(
                "managed-flow", null, "1.0.0", true,
                new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent-id"))), default);

        Assert.AreEqual(manager, created.Value.Governance);
        var blocked = await Assert.ThrowsExactlyAsync<ResourceGovernanceViolationException>(() => fixture.Service.UpdateAsync(
            TestScope.WorkspaceId,
            created.Value.Id,
            new UpdateFlowCommand("forbidden", "1.0.1", true, created.Value.Definition),
            created.ETag,
            default));
        Assert.AreEqual("resource_managed", blocked.Code);

        var nextManagerVersion = ResourceGovernance.Core("agentstration.core", "2.0.0");
        StoredFlow updated;
        using (fixture.Governance.Push(nextManagerVersion))
            updated = await fixture.Service.UpdateAsync(
                TestScope.WorkspaceId,
                created.Value.Id,
                new UpdateFlowCommand("reconciled", "2.0.0", true, created.Value.Definition),
                created.ETag,
                default);

        Assert.AreEqual("2.0.0", updated.Value.Governance.Origin.Version);
        using (fixture.Governance.Push(nextManagerVersion))
            await fixture.Service.DeleteAsync(TestScope.WorkspaceId, created.Value.Id, updated.ETag, default);
    }

    [TestMethod]
    public async Task PublicationSnapshotsInheritedToolContractForEveryNamedSuccessOutput()
    {
        var outputSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { answer = new { type = "string" } }
        });
        await using var fixture = await FlowFixture.CreateAsync(
            resourceReferenceResolver: new ToolContractResolver(outputSchema));
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new ToolFlowStepDefinition { Name = "tool", Tool = new("answer") },
                new OutputFlowStepDefinition
                {
                    Name = "output2",
                    DisplayName = "Output 2",
                    Outcome = FlowOutputOutcome.Success,
                    OutputMapping = JsonSerializer.SerializeToElement("${transition.output}")
                },
                new OutputFlowStepDefinition { Name = "error", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("input-tool", "input", "completed", "tool"),
                new("tool-output2", "tool", "success", "output2"),
                new("tool-error", "tool", "error", "error")
            ]
        };
        var created = await fixture.Service.CreateAsync(TestScope.WorkspaceId, new CreateFlowCommand(
            "tool-contract-output", null, "1.0.0", true,
            new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent")),
            Graph: graph), default);

        var published = await fixture.Service.PublishVersionAsync(
            TestScope.WorkspaceId, created.Value.Id, "1.0.0", false, default);

        var publishedGraph = published.Value.Graph!;
        var output = publishedGraph.GetOutputs().Single(candidate => candidate.Name == "output2");
        Assert.AreEqual("string", output.Schema!.Value.GetProperty("properties")
            .GetProperty("answer").GetProperty("type").GetString());
        Assert.IsNull(publishedGraph.GetOutputs().Single(candidate => candidate.Name == "error").Schema);
        var draftOutput = created.Value.Graph!.Steps.OfType<OutputFlowStepDefinition>()
            .Single(candidate => candidate.Name == "output2");
        Assert.IsNull(draftOutput.Schema);
    }

    [TestMethod]
    public async Task DuplicateDraftPublicationDoesNotChangeTheFlowDefinition()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var created = await fixture.Service.CreateAsync(TestScope.WorkspaceId, new CreateFlowCommand("draft-duplicate", null, "1.0.0", true,
            new RoutingFlowDefinition(FlowRoutingStrategy.Capabilities, [new FlowTargetReference(FlowTargetKind.Agent, "agent-id")])), default);
        await fixture.Service.PublishVersionAsync(TestScope.WorkspaceId, created.Value.Id, "1.0.0", true, default);
        await fixture.Repository.CreateDraftAsync(new FlowDraft
        {
            WorkspaceId = TestScope.WorkspaceId,
            Id = "draft-duplicate-draft",
            FlowId = created.Value.Id,
            DisplayName = "Draft duplicate",
            Definition = new FlowGraphDefinition { EntryStep = "input", Steps = [new InputFlowStepDefinition { Name = "input" }], Transitions = [] },
            CreatedAt = Now,
            UpdatedAt = Now
        }, default);
        var before = await fixture.Service.GetAsync(TestScope.WorkspaceId, created.Value.Id, default);
        var drafts = new FlowDraftService(fixture.Repository, fixture.Service, new AlwaysValidFlowValidator(), TimeProvider.System);

        var duplicate = await Assert.ThrowsAsync<FlowValidationException>(() =>
            drafts.PublishAsync(TestScope.WorkspaceId, created.Value.Id, "1.0.0", null, true, default));

        Assert.AreEqual("flow_version_already_published", duplicate.Code);
        var after = await fixture.Service.GetAsync(TestScope.WorkspaceId, created.Value.Id, default);
        Assert.AreEqual(before!.ETag, after!.ETag);
    }

    [TestMethod]
    public async Task GraphOnlyDraftPublishesAsWorkflowWithoutPlaceholderAgent()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var drafts = new FlowDraftService(fixture.Repository, fixture.Service, new AlwaysValidFlowValidator(), TimeProvider.System);
        await drafts.CreateAsync(TestScope.WorkspaceId,
            new CreateFlowDraftCommand("graph-only", "Graph only", null, null, "Empty"), default);

        var published = await drafts.PublishAsync(TestScope.WorkspaceId, new FlowId("graph-only"), "1.0.0", null, true, default);

        var workflow = Assert.IsInstanceOfType<WorkflowFlowDefinition>(published.Value.Definition);
        Assert.AreEqual("input", workflow.EntryNodeId);
        Assert.AreEqual(FlowNodeKind.Input, workflow.Nodes.Single().Kind);
        var flow = await fixture.Service.GetAsync(TestScope.WorkspaceId, published.Value.FlowId, default);
        Assert.IsNotNull(flow);
        await fixture.Service.UpdateAsync(TestScope.WorkspaceId, published.Value.FlowId,
            new UpdateFlowCommand(null, "1.0.0", false, flow.Value.Definition, flow.Value.Metadata, flow.Value.Graph),
            flow.ETag, default);
        await drafts.PublishAsync(TestScope.WorkspaceId, published.Value.FlowId, "2.0.0", null, false, default);
        var disabled = await fixture.Service.GetAsync(TestScope.WorkspaceId, published.Value.FlowId, default);
        Assert.IsNotNull(disabled);
        Assert.IsFalse(disabled.Value.Enabled);
        Assert.AreEqual("1.0.0", disabled.Value.ActiveVersion);
    }

    [TestMethod]
    public async Task DraftPublicationPreservesExactAgentScopeWhilePinningLegacyAndGraphSnapshots()
    {
        var agentScopeRef = ResourceScopeRef.Instance;
        var agentNamespace = new ResourceNamespace("shared");
        var resolver = new ExactFlowAgentReferenceResolver(agentScopeRef, agentNamespace, "duplicate-agent");
        await using var fixture = await FlowFixture.CreateAsync(agentReferenceResolver: resolver);
        var drafts = new FlowDraftService(fixture.Repository, fixture.Service, new AlwaysValidFlowValidator(), TimeProvider.System);
        var created = await drafts.CreateAsync(TestScope.WorkspaceId,
            new CreateFlowDraftCommand("scoped-agent", "Scoped agent", null, null, "Empty"), default);
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition
                {
                    Name = "agent",
                    Agent = new("duplicate-agent", Namespace: agentNamespace, ScopeRef: agentScopeRef)
                },
                new OutputFlowStepDefinition { Name = "completed" }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-completed", "agent", "success", "completed")
            ]
        };
        await drafts.SaveAsync(TestScope.WorkspaceId, created.Value.FlowId,
            new UpdateFlowDraftCommand("Scoped agent", null, null, graph, "tester"), created.ETag, default);

        var published = await drafts.PublishAsync(TestScope.WorkspaceId, created.Value.FlowId,
            "1.0.0", null, true, default);

        Assert.AreEqual(2, resolver.References.Count);
        Assert.IsTrue(resolver.References.All(reference => reference.ScopeRef == agentScopeRef));
        Assert.IsTrue(resolver.References.All(reference => reference.Namespace == agentNamespace));
        var legacyTarget = Assert.IsInstanceOfType<RoutingFlowDefinition>(published.Value.Definition)
            .Destinations.Single();
        Assert.AreEqual(agentScopeRef, legacyTarget.ScopeRef);
        Assert.AreEqual(agentNamespace, legacyTarget.Namespace);
        var graphTarget = published.Value.Graph!.Steps.OfType<AgentFlowStepDefinition>().Single().Agent;
        Assert.AreEqual(agentScopeRef, graphTarget.ScopeRef);
        Assert.AreEqual(agentNamespace, graphTarget.Namespace);
    }

    [TestMethod]
    public async Task CreatesMissingDraftFromNamespacedPublishedVersion()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var @namespace = new ResourceNamespace("agentstration.assistant");
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" }],
            Transitions = []
        };
        var created = await fixture.Service.CreateAsync(TestScope.WorkspaceId, new CreateFlowCommand(
            "assistant-diagnostics",
            "Bootstrap diagnostics",
            "1.0.0",
            true,
            new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "assistant-diagnostics")),
            Graph: graph,
            DisplayName: "Assistant diagnostics"), @namespace, default);
        await fixture.Service.PublishVersionAsync(TestScope.WorkspaceId, created.Value.Id, "1.0.0", true, default);
        var drafts = new FlowDraftService(fixture.Repository, fixture.Service, new AlwaysValidFlowValidator(), TimeProvider.System);

        var draft = await drafts.CreateFromVersionAsync(TestScope.WorkspaceId, created.Value.Id, "1.0.0", "local-user", default);

        Assert.AreEqual(new FlowId("assistant-diagnostics", @namespace), draft.Value.FlowId);
        Assert.AreEqual("Assistant diagnostics", draft.Value.DisplayName);
        Assert.AreEqual("input", draft.Value.Definition.EntryStep);
        Assert.AreEqual(1L, draft.Value.Revision);
    }

    private sealed class AlwaysValidFlowValidator : IFlowDefinitionValidator
    {
        public ValueTask<FlowValidationResult> ValidateAsync(FlowGraphDefinition definition, FlowValidationContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new FlowValidationResult([]));
    }

    private sealed class ToolContractResolver(JsonElement outputSchema) : IFlowResourceReferenceResolver
    {
        public Task<bool> ExistsAsync(string resourceId, ResourceNamespace? @namespace,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<ResolvedFlowTool?> ResolveToolAsync(
            WorkspaceId workspaceId,
            ResourceNamespace ownerNamespace,
            FlowToolReference reference,
            CancellationToken cancellationToken) => Task.FromResult<ResolvedFlowTool?>(new(
                reference.ResourceId,
                reference.ResolveNamespace(ownerNamespace),
                JsonSerializer.SerializeToElement(new { type = "object" }),
                outputSchema.Clone(),
                true,
                true,
                false));
    }

    [TestMethod]
    public async Task ExplicitManagedDeleteRemovesOnlyOrphanedDirectAgentFlows()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var direct = await fixture.Service.CreateAsync(TestScope.WorkspaceId, new CreateFlowCommand(
            "system-direct-agent-expert",
            null,
            "1.0.0",
            true,
            new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "expert")),
            new Dictionary<string, string>
            {
                ["systemManaged"] = bool.TrueString,
                ["systemKind"] = "DirectAgentFlow"
            }), default);

        var protectedDelete = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            fixture.Service.DeleteAsync(TestScope.WorkspaceId, direct.Value.Id, direct.ETag, default));
        Assert.AreEqual("system_flow_managed", protectedDelete.Code);

        await fixture.Service.DeleteAsync(TestScope.WorkspaceId, direct.Value.Id, direct.ETag, allowSystemManaged: true, default);

        Assert.IsNull(await fixture.Service.GetAsync(TestScope.WorkspaceId, direct.Value.Id, default));

        var otherManaged = await fixture.Service.CreateAsync(TestScope.WorkspaceId, new CreateFlowCommand(
            "system-other",
            null,
            "1.0.0",
            true,
            new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "expert")),
            new Dictionary<string, string>
            {
                ["systemManaged"] = bool.TrueString,
                ["systemKind"] = "Other"
            }), default);
        var unsupportedDelete = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            fixture.Service.DeleteAsync(TestScope.WorkspaceId, otherManaged.Value.Id, otherManaged.ETag, allowSystemManaged: true, default));
        Assert.AreEqual("system_flow_managed", unsupportedDelete.Code);
    }

    [TestMethod]
    public void WorkItemCanReferenceAnExactFlowVersionWithoutEmbeddingDefinition()
    {
        var reference = new FlowReference(new FlowId("technical-router"), "1.0.0", false);
        var item = WorkItem.Create(WorkItemId.New(), TestScope.WorkspaceId, TestScope.PrincipalId, "question", "Help me", Now, flow: reference);
        var restored = WorkItem.Restore(item.ToSnapshot());
        Assert.AreEqual(reference, restored.Flow);
        Assert.Throws<FlowValidationException>(() => WorkItem.Create(WorkItemId.New(), TestScope.WorkspaceId, TestScope.PrincipalId, "question", "Help", Now,
            flow: new FlowReference(new FlowId("technical-router"), "1.0.0", true)));
    }

    [TestMethod]
    public async Task FlowRunSnapshotAndHistoryRemainAfterDeletingThePublishedFlow()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var created = await fixture.Service.CreateAsync(TestScope.WorkspaceId, new CreateFlowCommand("routing-run", "Routes SQL", "1.0.0", true,
            new RoutingFlowDefinition(FlowRoutingStrategy.Deterministic,
            [
                new FlowTargetReference(FlowTargetKind.Agent, "dotnet-expert"),
                new FlowTargetReference(FlowTargetKind.Agent, "sql-expert")
            ])), default);
        await fixture.Service.PublishVersionAsync(TestScope.WorkspaceId, created.Value.Id, "1.0.0", true, default);
        var queue = new TestFlowRunQueue();
        var runs = new FlowRunService(
            fixture.Repository,
            queue,
            new TestCancellationRegistry(),
            new NullFlowRunEventSink(),
            TimeProvider.System);
        using var input = JsonDocument.Parse("""{"prompt":"Review this SQL query"}""");

        var pending = await runs.CreateAsync(created.Value.Id, null, "local", FlowRunTrigger.Manual, "tester", "correlation-1", input.RootElement, TestScope, default);
        Assert.AreEqual(FlowRunStatus.Pending, pending.Value.Status);
        Assert.AreEqual(pending.Value.Id, queue.Enqueued.Single().RunId);
        Assert.AreEqual(TestScope, queue.Enqueued.Single().Scope);
        Assert.AreEqual("1.0.0", pending.Value.DefinitionSnapshot.Version);
        CollectionAssert.AreEqual(new[] { "Input", "Router", "Agent", "Output" },
            pending.Value.Steps.Select(step => step.StepName).ToArray());
        Assert.AreEqual(1, (await runs.ListAsync(created.Value.Id, FlowRunStatus.Pending,
            0, 20, TestScope, default)).Items.Count);

        var current = await fixture.Service.GetAsync(TestScope.WorkspaceId, created.Value.Id, default);
        await fixture.Service.DeleteAsync(TestScope.WorkspaceId, created.Value.Id, current!.ETag, default);

        Assert.IsNull(await fixture.Service.GetAsync(TestScope.WorkspaceId, created.Value.Id, default));
        Assert.IsNull(await fixture.Repository.GetVersionAsync(TestScope.WorkspaceId, created.Value.Id, "1.0.0", default));
        Assert.IsNotNull(await fixture.Repository.GetRunAsync(TestScope.WorkspaceId, pending.Value.Id, default));
        Assert.IsNotEmpty(await fixture.Repository.ListRunEventsAsync(TestScope.WorkspaceId, pending.Value.Id, 0, default));
    }

    [TestMethod]
    public async Task TypedGraphValidationReportsStructuralAndExpressionIssues()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new ConditionFlowStepDefinition { Name = "decision", Mode = "Advanced", Expression = "${system.now()}" },
                new OutputFlowStepDefinition { Name = "output" }
            ],
            Transitions =
            [
                new("to-decision", "input", "completed", "decision"),
                new("cycle", "decision", "true", "input")
            ]
        };

        var result = await new FlowGraphValidator(new ExistingResourceResolver()).ValidateAsync(graph, new FlowValidationContext(false), default);

        Assert.IsFalse(result.IsValid);
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "expression_invalid" && issue.StepId == "decision"));
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "flow_cycle_not_supported"));
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "step_unreachable" && issue.StepId == "output"));
    }

    [TestMethod]
    public async Task TypedGraphValidationResolvesAnExactlyScopedAgentReferenceWithoutFallingBackToItsName()
    {
        var scopeRef = ResourceScopeRef.Tenant(Guid.NewGuid());
        var resolver = new ExactAgentResourceResolver(scopeRef, "duplicate-agent");
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition
                {
                    Name = "agent",
                    Agent = new FlowResourceReference("duplicate-agent", ScopeRef: scopeRef)
                },
                new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success },
                new OutputFlowStepDefinition { Name = "error", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-completed", "agent", "success", "completed"),
                new("agent-error", "agent", "error", "error")
            ]
        };

        var result = await new FlowGraphValidator(resolver).ValidateAsync(graph, new(), default);

        Assert.IsTrue(result.IsValid);
        Assert.AreEqual(1, resolver.ExactCalls);
        Assert.AreEqual(0, resolver.UnscopedCalls);
    }

    [TestMethod]
    public async Task ArtifactOutputIsValidatedAndRoundTripsAsPartOfExecutableSteps()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition
                {
                    Name = "input",
                    ArtifactOutput = new() { FileName = "not-allowed.json" }
                },
                new ToolFlowStepDefinition
                {
                    Name = "fetch",
                    Tool = new("http.get"),
                    ArtifactOutput = new()
                    {
                        FileName = "response.json",
                        MediaType = "application/json",
                        ContentMapping = JsonSerializer.SerializeToElement("${step.output.body}"),
                        StorageFlow = new("artifact-storage-filesystem-write-builtin",
                            FlowCallVersionStrategy.Active, Namespace: ResourceNamespace.Default),
                        Clean = FlowStepArtifactCleanupMode.Always
                    }
                },
                new OutputFlowStepDefinition { Name = "output" }
            ],
            Transitions =
            [
                new("to-fetch", "input", "completed", "fetch"),
                new("to-output", "fetch", "success", "output"),
                new("fetch-error", "fetch", "error", "output")
            ]
        };

        var result = await new FlowGraphValidator(new ExistingResourceResolver())
            .ValidateAsync(graph, new FlowValidationContext(false), default);

        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "step_artifact_output_unsupported" && issue.StepId == "input"));
        Assert.IsFalse(result.Issues.Any(issue => issue.Code.StartsWith("step_artifact_", StringComparison.Ordinal) && issue.StepId == "fetch"));
        var json = JsonSerializer.Serialize(graph, JsonOptions);
        var restored = JsonSerializer.Deserialize<FlowGraphDefinition>(json, JsonOptions)!;
        var artifact = restored.Steps.OfType<ToolFlowStepDefinition>().Single().ArtifactOutput!;
        Assert.AreEqual("response.json", artifact.FileName);
        Assert.AreEqual("application/json", artifact.MediaType);
        Assert.AreEqual("${step.output.body}", artifact.ContentMapping!.Value.GetString());
        Assert.AreEqual("artifact-storage-filesystem-write-builtin", artifact.StorageFlow!.ResourceId);
        Assert.AreEqual(FlowCallVersionStrategy.Active, artifact.StorageFlow.VersionStrategy);
        Assert.AreEqual(FlowStepArtifactCleanupMode.Always, artifact.Clean);
        var yaml = FlowDraftService.ToYaml(graph);
        var yamlRestored = new FlowDraftService(null!, null!, null!, TimeProvider.System).ParseSource(yaml, "yaml");
        StringAssert.Contains(yaml, "artifactOutput:");
        StringAssert.Contains(yaml, "clean: true");
        Assert.AreEqual(FlowDefinitionHash.Compute(graph), FlowDefinitionHash.Compute(yamlRestored));
    }

    [TestMethod]
    public async Task TypedGraphValidationRequiresEveryDeclaredErrorOutputToBeConnected()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "agent", Agent = new("sample-agent") },
                new ToolFlowStepDefinition { Name = "tool", Tool = new("sample-tool") },
                new FlowCallStepDefinition { Name = "child", Flow = new("sample-flow") },
                new OutputFlowStepDefinition { Name = "output" },
                new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-tool", "agent", "success", "tool"),
                new("tool-output", "tool", "success", "output")
            ]
        };
        var validator = new FlowGraphValidator(new ExistingResourceResolver());

        var missing = await validator.ValidateAsync(graph, new FlowValidationContext(false), default);

        CollectionAssert.AreEquivalent(
            new[] { "agent", "tool" },
            missing.Issues.Where(issue => issue.Code == "error_transition_required").Select(issue => issue.StepId).ToArray());

        var connected = await validator.ValidateAsync(graph with
        {
            Transitions =
            [
                .. graph.Transitions,
                new("agent-error", "agent", "error", "failure"),
                new("tool-error", "tool", "error", "failure"),
                new("child-error", "child", "error", "failure")
            ]
        }, new FlowValidationContext(false), default);

        Assert.IsFalse(connected.Issues.Any(issue => issue.Code == "error_transition_required"));
    }

    [TestMethod]
    public async Task DraftSnapshotsPreserveRouterAndStaticAgentTargetsWithoutTreatingExpressionsAsAgents()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var queue = new TestFlowRunQueue();
        var runs = new FlowRunService(fixture.Repository, queue, new TestCancellationRegistry(),
            new NullFlowRunEventSink(), TimeProvider.System);

        var routed = await SnapshotAsync("routed", new FlowGraphDefinition
        {
            EntryStep = "router",
            Steps = [new RouterFlowStepDefinition
            {
                Name = "router",
                Candidates = [new("sql", new("sql-expert")), new("dotnet", new("dotnet-expert"))],
                Fallback = new("fallback-agent")
            }]
        });
        CollectionAssert.AreEqual(new[] { "sql-expert", "dotnet-expert" }, Assert.IsInstanceOfType<RoutingFlowDefinition>(routed).Destinations.Select(target => target.Id).ToArray());
        Assert.AreEqual("fallback-agent", Assert.IsInstanceOfType<RoutingFlowDefinition>(routed).Fallback?.Id);

        var staticAgent = await SnapshotAsync("static", new FlowGraphDefinition
        {
            EntryStep = "agent",
            Steps = [new AgentFlowStepDefinition { Name = "agent", Agent = new("sql-expert") }]
        });
        CollectionAssert.AreEqual(new[] { "sql-expert" }, Assert.IsInstanceOfType<RoutingFlowDefinition>(staticAgent).Destinations.Select(target => target.Id).ToArray());

        var dynamicAgent = await SnapshotAsync("dynamic", new FlowGraphDefinition
        {
            EntryStep = "agent",
            Steps = [new AgentFlowStepDefinition { Name = "agent", Agent = new("${steps.router.output.selectedAgent}") }]
        });
        Assert.IsInstanceOfType<WorkflowFlowDefinition>(dynamicAgent);

        var noTarget = await SnapshotAsync("no-target", new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" }]
        });
        Assert.IsInstanceOfType<WorkflowFlowDefinition>(noTarget);

        async Task<FlowDefinition> SnapshotAsync(string id, FlowGraphDefinition graph)
        {
            var now = TimeProvider.System.GetUtcNow();
            var draft = new FlowDraft { WorkspaceId = TestScope.WorkspaceId, Id = $"{id}-draft", FlowId = new(id), DisplayName = id, Definition = graph, CreatedAt = now, UpdatedAt = now };
            using var input = JsonDocument.Parse("{}");
            var pending = await runs.CreateDraftAsync(draft, FlowRunTrigger.Manual, "tester", id, input.RootElement, TestScope, default);
            return pending.Value.DefinitionSnapshot.Definition;
        }
    }

    [TestMethod]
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

    private sealed class ExactAgentResourceResolver(ResourceScopeRef expectedScopeRef, string expectedName)
        : IFlowResourceReferenceResolver
    {
        public int ExactCalls { get; private set; }
        public int UnscopedCalls { get; private set; }

        public Task<bool> ExistsAsync(string resourceId, ResourceNamespace? @namespace,
            CancellationToken cancellationToken)
        {
            UnscopedCalls++;
            return Task.FromResult(false);
        }

        public Task<bool> ExistsExactAsync(ResourceScopeRef scopeRef, string resourceId,
            ResourceNamespace? @namespace, CancellationToken cancellationToken)
        {
            ExactCalls++;
            return Task.FromResult(scopeRef == expectedScopeRef
                && resourceId == expectedName
                && (@namespace ?? ResourceNamespace.Default) == ResourceNamespace.Default);
        }
    }

    private sealed class ExactFlowAgentReferenceResolver(
        ResourceScopeRef expectedScopeRef,
        ResourceNamespace expectedNamespace,
        string expectedName) : IFlowAgentReferenceResolver
    {
        public List<FlowTargetReference> References { get; } = [];

        public Task<FlowTargetReference> ResolveAsync(ResourceScopeRef ownerScopeRef,
            ResourceNamespace ownerNamespace, FlowTargetReference reference,
            CancellationToken cancellationToken)
        {
            References.Add(reference);
            Assert.AreEqual(expectedScopeRef, reference.ScopeRef);
            Assert.AreEqual(expectedNamespace, reference.Namespace);
            Assert.AreEqual(expectedName, reference.Id);
            return Task.FromResult(reference with
            {
                Version = "1",
                ResourceUid = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
                RevisionUid = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
                DefinitionHash = "pinned-definition"
            });
        }
    }

}

