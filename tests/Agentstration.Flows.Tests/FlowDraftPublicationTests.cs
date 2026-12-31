using System.Text.Json;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Moq;

namespace Agentstration.Flows.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class FlowDraftPublicationTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task PublicationAcceptsImplicitOrMatchingExplicitOutputContractAndPinsFullToolInput(bool explicitContract, bool enumeratedTitle)
    {
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var id = new FlowId("handoff");
        var old = JsonSerializer.SerializeToElement(new { type = "object", properties = new { old = new { type = "integer" } } });
        var current = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { title = new { type = "string", minLength = 1 }, outputContract = new { type = "object" } },
            required = new[] { "title", "outputContract" },
            additionalProperties = false
        });
        var output = JsonSerializer.SerializeToElement(new { type = "string" });
        var title = enumeratedTitle
            ? JsonSerializer.SerializeToElement(new { type = "string", @enum = new[] { "Doc", "Test" } })
            : JsonSerializer.SerializeToElement(new { type = "string", minLength = 1 });
        var producer = explicitContract ? JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                title,
                outputContract = new { type = "object", @enum = new[] { new { schema = output } } }
            },
            required = new[] { "title", "outputContract" },
            additionalProperties = false
        }) : JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { title },
            required = new[] { "title" },
            additionalProperties = false
        });
        var previous = new FlowToolReference("send") { InputSchema = old };
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "writer", Agent = new("writer") { OutputSchema = producer } },
                new ToolFlowStepDefinition { Name = "send", Tool = previous,
                    ArgumentsMapping = JsonSerializer.SerializeToElement("${transition.output}") },
                new OutputFlowStepDefinition { Name = "done" }
            ],
            Transitions = [new("start", "input", "completed", "writer"), new("next", "writer", "success", "send"),
                new("finish", "send", "success", "done"), new("error", "send", "error", "done"), new("failure", "writer", "error", "done")]
        };
        var flow = new FlowResource(owner, id, id.Value, null, "2.0.0", true, null,
            new DirectFlowDefinition(new(FlowTargetKind.Agent, "writer")), new Dictionary<string, string>(),
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, Graph: graph);
        var repository = new Mock<IFlowRepository>();
        repository.Setup(r => r.GetExactAsync(owner, id, default)).ReturnsAsync(new StoredFlow(flow, "etag", flow.UpdatedAt));
        repository.Setup(r => r.CreateVersionAsync(It.IsAny<FlowVersion>(), default))
            .ReturnsAsync((FlowVersion version, CancellationToken _) => new StoredFlowVersion(version, "etag", version.PublishedAt));
        var tools = new Mock<IFlowToolContractResolver>(MockBehavior.Strict);
        tools.Setup(t => t.ResolveAsync(owner, id.Namespace, previous, default))
            .ReturnsAsync(previous with { InputSchema = current, OutputSchema = output });
        var service = new FlowService(repository.Object, TimeProvider.System, [], Mock.Of<ISchemaBindingResolver>(), toolContracts: tools.Object);
        var published = (await service.PublishVersionExactAsync(owner, id, "2.0.0", false, default)).Value.Graph!;
        var step = published.Steps.OfType<ToolFlowStepDefinition>().Single();
        Assert.IsTrue(JsonElement.DeepEquals(current, step.Tool.InputSchema!.Value));
        var contract = DataContracts.Declared(output, "tool-output");
        var arguments = explicitContract
            ? JsonSerializer.SerializeToElement(new { title = "Doc", outputContract = new { schema = output } })
            : JsonSerializer.SerializeToElement(new { title = "Doc" });
        DataContracts.Validate(DataContracts.Declared(producer, "agent-output"), arguments, "agent-output");
        var bound = DataContracts.BindOutputParameter(arguments, step.Tool.InputSchema, contract, "tool-input");
        DataContracts.Validate(DataContracts.Declared(current, "tool-input"), bound, "tool-input");
        Assert.IsTrue(JsonElement.DeepEquals(output, bound.GetProperty("outputContract").GetProperty("schema")));
    }

    [TestMethod]
    public async Task PublicationChecksThePinnedOutputOfTheOnlyRoutedAgent()
    {
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var id = new FlowId("handoff");
        var target = new FlowTargetReference(FlowTargetKind.Agent, "author");
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new RouterFlowStepDefinition { Name = "router", Candidates = [new("write", new("author"))], Fallback = new("author") },
                new AgentFlowStepDefinition { Name = "writer", Agent = new("${steps.router.output.selectedAgent}") },
                new ToolFlowStepDefinition { Name = "send", Tool = new("send") { InputSchema = JsonSerializer.SerializeToElement(
                    new { type = "object", properties = new { title = new { type = "string" } } }) } },
                new OutputFlowStepDefinition { Name = "done" }
            ],
            Transitions = [new("start", "input", "completed", "router"), new("route", "router", "selected", "writer"),
                new("next", "writer", "success", "send"), new("failure", "writer", "error", "done"),
                new("finish", "send", "success", "done"), new("error", "send", "error", "done")]
        };
        var flow = new FlowResource(owner, id, id.Value, null, "1.0.0", true, null,
            new RoutingFlowDefinition(FlowRoutingStrategy.Deterministic, [target], target), new Dictionary<string, string>(),
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, Graph: graph);
        var repository = new Mock<IFlowRepository>();
        repository.Setup(r => r.GetExactAsync(owner, id, default)).ReturnsAsync(new StoredFlow(flow, "etag", flow.UpdatedAt));
        repository.Setup(r => r.CreateVersionAsync(It.IsAny<FlowVersion>(), default))
            .ReturnsAsync((FlowVersion version, CancellationToken _) => new StoredFlowVersion(version, "etag", version.PublishedAt));
        var agents = new Mock<IFlowAgentReferenceResolver>();
        agents.Setup(r => r.ResolveAsync(owner, id.Namespace, target, default)).ReturnsAsync(() => target with
        {
            ScopeRef = owner,
            Namespace = id.Namespace,
            Version = "3",
            OutputSchema = JsonSerializer.SerializeToElement(new { type = "integer" })
        });
        var service = new FlowService(repository.Object, TimeProvider.System, [], Mock.Of<ISchemaBindingResolver>(), agentReferences: agents.Object);
        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            service.PublishVersionExactAsync(owner, id, "1.0.0", false, default));
        Assert.AreEqual("flow_agent_tool_contract_incompatible", error.Code);
        repository.Verify(r => r.CreateVersionAsync(It.IsAny<FlowVersion>(), default), Times.Never());
    }

    [TestMethod]
    public async Task PublishingRoutingFlowStoresThePinnedGraphAndItsHash()
    {
        var owner = ResourceScopeRef.Workspace(Guid.Parse("9d2ac4ab-365f-4def-b700-fe7ff0c46b68"));
        var id = new FlowId("designer-api-flow");
        var graph = FlowDraftTemplates.Create("AgentRouting");
        var draftHash = FlowDefinitionHash.Compute(graph);
        var sql = new FlowTargetReference(FlowTargetKind.Agent, "sql-expert");
        var dotnet = new FlowTargetReference(FlowTargetKind.Agent, "dotnet-expert");
        var definition = new RoutingFlowDefinition(FlowRoutingStrategy.Deterministic, [sql, dotnet], dotnet);
        var flow = new FlowResource(owner, id, id.Value, null, "1.0.0", true, null, definition,
            new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, Graph: graph);

        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        repository.Setup(r => r.GetExactAsync(owner, id, default))
            .ReturnsAsync(new StoredFlow(flow, "draft-etag", flow.UpdatedAt));
        repository.Setup(r => r.GetVersionExactAsync(owner, id, "1.0.0", default))
            .ReturnsAsync((StoredFlowVersion?)null);
        repository.Setup(r => r.CreateVersionAsync(It.Is<FlowVersion>(v => v.ScopeRef == owner && v.FlowId == id), default))
            .ReturnsAsync((FlowVersion version, CancellationToken _) => new StoredFlowVersion(version, "version-etag", version.PublishedAt));

        var pinnedSql = sql with { ScopeRef = owner, Namespace = id.Namespace, Version = "3" };
        var pinnedDotnet = dotnet with { ScopeRef = owner, Namespace = id.Namespace, Version = "8" };
        var agents = new Mock<IFlowAgentReferenceResolver>(MockBehavior.Loose);
        agents.Setup(r => r.ResolveAsync(owner, id.Namespace, sql, default)).ReturnsAsync(pinnedSql);
        agents.Setup(r => r.ResolveAsync(owner, id.Namespace, dotnet, default)).ReturnsAsync(pinnedDotnet);
        var schemas = new Mock<ISchemaBindingResolver>(MockBehavior.Loose);
        const string format = "json-schema";
        const string dialect = "https://json-schema.org/draft/2020-12/schema";
        var schema = graph.InputSchema!.Value;
        var hash = JsonSchemaSelection.DefinitionHash(format, dialect, schema);
        var context = new SchemaBindingResolutionContext(owner, id.Namespace, format);
        foreach (var path in new[] { "$.inputSchema", "$.steps[input].schema" })
        {
            var snapshot = new SchemaBindingSnapshot(path, format, dialect, schema, hash);
            schemas.Setup(r => r.ResolveAsync(path, It.Is<SchemaBinding>(b => b.Inline != null
                    && b.Inline.Format == format && b.Inline.Dialect == dialect && JsonElement.DeepEquals(b.Inline.Content, schema)), context, default))
                .ReturnsAsync(snapshot);
        }
        var service = new FlowService(repository.Object, TimeProvider.System, [], schemas.Object, agentReferences: agents.Object);

        var published = (await service.PublishVersionExactAsync(owner, id, "1.0.0", activate: false, default,
            releaseNotes: "Initial designer release")).Value;

        Assert.AreEqual("Initial designer release", published.ReleaseNotes);
        repository.Verify(r => r.CreateVersionAsync(published, default), Times.Once());
        var routing = Assert.IsInstanceOfType<RoutingFlowDefinition>(published.Definition);
        CollectionAssert.AreEqual(new[] { pinnedSql, pinnedDotnet }, routing.Destinations.ToArray());
        Assert.AreEqual(pinnedDotnet, routing.Fallback);
        Assert.IsNotNull(published.Graph);
        var router = published.Graph.Steps.OfType<RouterFlowStepDefinition>().Single();
        CollectionAssert.AreEqual(new long?[] { 3, 8 }, router.Candidates.Select(c => c.Agent.Version).ToArray());
        Assert.AreEqual(8L, router.Fallback?.Version);
        Assert.AreNotEqual(draftHash, published.DefinitionHash);
        Assert.AreEqual(FlowDefinitionHash.Compute(published.Graph), published.DefinitionHash);
        Assert.AreEqual(draftHash, FlowDefinitionHash.Compute(graph));
    }

}
