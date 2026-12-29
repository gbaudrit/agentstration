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
