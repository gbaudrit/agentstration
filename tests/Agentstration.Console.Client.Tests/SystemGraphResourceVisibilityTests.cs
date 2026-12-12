using System.Text.Json;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Console;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class SystemGraphResourceVisibilityTests
{
    private static SystemGraphNode Node(string kind) { var uid = Guid.NewGuid(); return new(SystemGraphIds.Definition(uid), new(uid, ResourceScopeRef.Workspace(Guid.NewGuid()), ResourceNamespace.Default, kind, "custom"), "definition"); }
    private static SystemGraphPage Page(SystemGraphNode[] nodes, SystemGraphRelation[] edges) => new(nodes, edges, "s", DateTimeOffset.UnixEpoch, "partial", false, false, null);

    [TestMethod]
    [DataRow("StorageType")]
    [DataRow("ConnectedServiceType")]
    [DataRow("ConnectedServiceOperationType")]
    [DataRow("FunctionKind")]
    [DataRow("ModelProvider")]
    [DataRow("ToolProvider")]
    [DataRow("ExtensionRegistration")]
    public void TechnicalClassificationIsIndependentOfOwnerNameAndVersionAndKeepsTheRoot(string kind)
    {
        var node = Node(kind);
        var publication = node with { Id = node.Id + ":1", State = "publication" };
        var raw = Page([node, publication], []);
        Assert.IsTrue(SystemGraphResourceVisibility.IsTechnicalKind(kind));
        Assert.IsEmpty(SystemGraphResourceVisibility.Apply(SystemExplorerSummaries.CreateTechnical(raw), false, null).Graph.Nodes);
        Assert.AreEqual(node.Id, SystemGraphResourceVisibility.Apply(SystemExplorerSummaries.CreateTechnical(raw), false, node.Id).Graph.Nodes.Single().Id);
        Assert.HasCount(2, SystemGraphResourceVisibility.Apply(SystemExplorerSummaries.CreateTechnical(raw), true, null).Graph.Nodes);
        Assert.IsTrue(SystemGraphResourceVisibility.IsVisible(node with { ExternalService = new("https://example.invalid", "url") }, false, null));
    }

    [TestMethod]
    public void FunctionalProfilesContractsAndDeploymentEvidenceStayVisible()
    {
        foreach (var kind in new[] { "Storage", "ConnectedService", "ConnectedServiceOperation", "ModelProfile", "RuntimeProfile", "DataSourceProfile", "Schema", "AgentRevision", "AgentDeployment", "Tool", "DataSource", "KnowledgeSource", "Flow" })
            Assert.IsTrue(SystemGraphResourceVisibility.IsVisible(Node(kind), false, null), kind);
    }

    [TestMethod]
    public void HiddenIntermediatesKeepOnlyWitnessedDirectedPathsWithExactEvidenceAndCycleBounds()
    {
        var service = Node("ConnectedService"); var type = Node("ConnectedServiceType"); var flow = Node("Flow");
        SystemGraphRelation[] edges = [new(service.Id, type.Id, "exact-dependency", "definition.type"), new(type.Id, flow.Id, "exact-dependency", "versions.operationDiscovery.flow"), new(type.Id, type.Id, "declared-reference")];
        var raw = Page([service, type, flow], edges); var original = JsonSerializer.Serialize(raw);
        var filtered = SystemGraphResourceVisibility.Apply(SystemExplorerSummaries.CreateTechnical(raw), false, null);
        CollectionAssert.AreEquivalent(new[] { service.Id, flow.Id }, filtered.Graph.Nodes.Select(node => node.Id).ToArray());
        var link = filtered.Links.Single(); Assert.AreEqual(service.Id, link.Source.Id); Assert.AreEqual(flow.Id, link.Target.Id);
        var path = link.Paths.Single(); Assert.AreEqual("technical-path", path.Kind); Assert.AreEqual(type.Id, path.Via!.Id);
        CollectionAssert.AreEqual(edges.Take(2).ToArray(), path.Steps.ToArray());
        var usages = ResourceRelationsPresentation.Create(raw, flow.Id, SystemGraphDirection.Usages, 2);
        Assert.AreEqual(service.Id, usages.Summary.Links.Single().Source.Id);
        Assert.AreEqual(original, JsonSerializer.Serialize(raw));
        Assert.HasCount(1, ResourceRelationsPresentation.Create(raw, service.Id, SystemGraphDirection.Dependencies, 1).Summary.Graph.Nodes, "Masking never expands beyond requested depth.");
    }

    [TestMethod]
    public void TechnicalResourcesDoNotConsumeTheVisibleBudget()
    {
        var root = Node("Agent"); var hidden = Enumerable.Range(0, 100).Select(_ => Node("ToolProvider")).ToArray(); var tools = Enumerable.Range(0, 79).Select(_ => Node("Tool")).ToArray();
        var raw = Page([root, .. hidden, .. tools], hidden.Concat(tools).Select(node => new SystemGraphRelation(root.Id, node.Id, "declared-reference")).ToArray());
        var view = ResourceRelationsPresentation.Create(raw, root.Id, SystemGraphDirection.Dependencies, 1);
        Assert.HasCount(80, view.Summary.Graph.Nodes); Assert.AreEqual(100, view.TechnicalHiddenCount); Assert.AreEqual(180, view.TotalCount);
        Assert.IsFalse(view.Limited); Assert.IsTrue(view.Summary.Graph.Nodes.Skip(1).All(node => node.Identity.Kind == "Tool"));
    }
    [TestMethod]
    public void ParallelExactLinksAndAnIndirectPathRetainEveryOriginalStep()
    {
        var source = Node("ConnectedService"); var type = Node("ConnectedServiceType"); var target = Node("Flow");
        SystemGraphRelation[] edges = [new(source.Id, target.Id, "exact-dependency", "first"),
            new(source.Id, target.Id, "declared-reference", "second"), new(source.Id, type.Id, "exact-dependency", "type"),
            new(type.Id, target.Id, "exact-dependency", "discovery")];
        var raw = Page([source, type, target], edges);
        var result = SystemGraphResourceVisibility.Apply(SystemExplorerSummaries.CreateTechnical(raw), false, source.Id);
        var link = result.Links.Single(); Assert.HasCount(3, link.Paths);
        CollectionAssert.AreEquivalent(edges, link.Paths.SelectMany(path => path.Steps).ToArray());
        Assert.AreEqual("technical-path", link.Paths.Last().Kind);
    }

}
