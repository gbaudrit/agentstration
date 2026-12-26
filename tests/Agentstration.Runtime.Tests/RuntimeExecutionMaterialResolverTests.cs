using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class RuntimeExecutionMaterialResolverTests
{
    [TestMethod]
    public void GraphMaterialIncludesRoutedAndStaticAgentsButNotDynamicExpressions()
    {
        var version = RoutedVersion();
        var references = RuntimeExecutionMaterialResolver.ExecutionAgentReferences(version);

        CollectionAssert.AreEquivalent(
            new[] { "reviewer", "sql-expert", "dotnet-expert" },
            references.Select(value => value.Target.Id).ToArray());
        Assert.IsFalse(references.Any(value => value.Target.Id.StartsWith("${", StringComparison.Ordinal)));
        Assert.AreEqual(1, references.Count(value => value.Target.Id == "sql-expert"));
    }

    [TestMethod]
    [DataRow("SQL", "sql", "sql-expert", true)]
    [DataRow("general question", "fallback", "sql-expert", true)]
    [DataRow("Dotnet", "dotnet", "dotnet-expert", true)]
    [DataRow("SQL", "dotnet", "dotnet-expert", false)]
    [DataRow("SQL", "sql", "reviewer", false)]
    public void RoutedParticipantRequiresTheCompletedDecisionForThePinnedInput(
        string input, string selectedRoute, string selectedAgent, bool allowed)
    {
        var version = RoutedVersion();
        var run = new FlowRun
        {
            Id = "flowrun-routing",
            FlowId = version.FlowId,
            FlowVersion = version.Version,
            DefinitionSnapshot = version,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Scope = new(Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(input)
        };
        var empty = JsonSerializer.SerializeToElement(new { });
        var tool = new RuntimeExecutionToolMaterial("reference", ResourceNamespace.Default, "reference", null, empty, null, false,
            "fixture-provider", ResourceNamespace.Default, "reference");
        var agents = RuntimeExecutionMaterialResolver.ExecutionAgentReferences(version)
            .Select(reference => new RuntimeExecutionAgentMaterial("agent-material", reference.ParticipantId, Guid.NewGuid(),
                reference.Target.Id, 1, "revision", "definition", "maf", reference.Target.Id, "", "", "test-model",
                ResourceNamespace.Default, [])
            {
                ContextPreparations = reference.Target.Id == "dotnet-expert"
                    ? [new("reference", "fixture", tool, empty, "/text", 256)] : []
            }).ToArray();
        Assert.IsFalse(RuntimeExecutionMaterialResolver.ContextParticipants(run, agents).ContainsKey("dynamic-agent"));
        var resolved = RuntimeExecutionMaterialResolver.ContextParticipants(run with
        {
            Steps = [new()
            {
                StepName = "router", StepType = "router", Status = FlowStepRunStatus.Succeeded,
                Output = JsonSerializer.SerializeToElement(new { selectedRoute, selectedAgent })
            }]
        }, agents);
        Assert.AreEqual("reviewer", resolved["reviewer"].Single());
        Assert.AreEqual(allowed, resolved.ContainsKey("dynamic-agent"));
        if (allowed)
            Assert.AreEqual("Agent:" + selectedAgent, resolved["dynamic-agent"].Single());
    }

    [TestMethod]
    [DataRow("support request", "Agent:0")]
    [DataRow("hello", "Agent:1")]
    public void SimpleRoutingOnlyAuthorizesTheSelectedRevisionAfterTheDecision(string input, string participant)
    {
        var route = new FlowTargetReference(FlowTargetKind.Agent, "support", "1", ResourceNamespace.Default);
        var version = new FlowVersion(ResourceScopeRef.Workspace(Guid.NewGuid()), new FlowId("routing", ResourceNamespace.Default),
            "1.0.0", null, new RoutingFlowDefinition(FlowRoutingStrategy.Deterministic, [route], route with { Version = "2" }),
            new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, null, "sha256:routing");
        var run = new FlowRun
        {
            Id = "flowrun-routing",
            FlowId = version.FlowId,
            FlowVersion = version.Version,
            DefinitionSnapshot = version,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Scope = new(Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(input)
        };
        Assert.IsFalse(RuntimeExecutionMaterialResolver.ContextParticipants(run, []).ContainsKey("Agent"));
        var resolved = RuntimeExecutionMaterialResolver.ContextParticipants(run with
        {
            Steps = [new()
            {
                StepName = "Router", StepType = "router", Status = FlowStepRunStatus.Succeeded, SelectedTransition = "support"
            }]
        }, []);
        Assert.AreEqual(participant, resolved["Agent"].Single());
    }

    [TestMethod]
    public void ContextPreparationRequiresAResumableRootBeforeTheFirstEffect()
    {
        var version = RoutedVersion();
        var run = new FlowRun
        {
            Id = "flowrun-routing",
            FlowId = version.FlowId,
            FlowVersion = version.Version,
            DefinitionSnapshot = version,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Scope = new(Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement("question")
        };
        var assignment = new RuntimeWorkerAssignment
        {
            Id = new(Guid.NewGuid()),
            WorkspaceId = run.Scope.WorkspaceId,
            TargetRunId = run.Id,
            TargetKind = RuntimeAssignmentTargetKind.FlowRun,
            RuntimeCapability = "microsoft-agent-framework",
            RuntimeCapabilityVersion = "1.0",
            ExecutionMaterialVersion = "1.0",
            ExecutionMaterialDigest = "sha256:flow-context",
            ExecutionMaterialId = "material",
            CreatedAt = run.CreatedAt,
            UpdatedAt = run.CreatedAt
        };
        RuntimeExecutionMaterialResolver.RequireResumableContext(assignment, run);
        Assert.ThrowsExactly<RuntimeExecutionMaterialException>(() =>
            RuntimeExecutionMaterialResolver.RequireResumableContext(assignment with { TransientPayloads = true }, run));
        Assert.ThrowsExactly<RuntimeExecutionMaterialException>(() =>
            RuntimeExecutionMaterialResolver.RequireResumableContext(assignment, run with { Id = "inline-child" }));
        var cleanup = version.Graph! with
        {
            Steps = [new ToolFlowStepDefinition { Name = "notify", Tool = new("send"), ArtifactOutput = new() }]
        };
        Assert.ThrowsExactly<RuntimeExecutionMaterialException>(() =>
            RuntimeExecutionMaterialResolver.RequireResumableContext(assignment, run with { DefinitionSnapshot = version with { Graph = cleanup } }));
    }

    private static FlowVersion RoutedVersion()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "router",
            Steps =
            [
                new RouterFlowStepDefinition
                {
                    Name = "router",
                    Candidates =
                    [
                        new("sql", new("sql-expert")),
                        new("dotnet", new("dotnet-expert"))
                    ],
                    Fallback = new("sql-expert")
                },
                new AgentFlowStepDefinition
                {
                    Name = "dynamic-agent",
                    Agent = new("${steps.router.output.selectedAgent}")
                },
                new AgentFlowStepDefinition { Name = "reviewer", Agent = new("reviewer") }
            ]
        };
        return new FlowVersion(ResourceScopeRef.Workspace(Guid.NewGuid()),
            new FlowId("routed", ResourceNamespace.Default), "1.0", null,
            new DirectFlowDefinition(new(FlowTargetKind.Agent, "unused")),
            new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, graph, "sha256:routed");
    }
}
