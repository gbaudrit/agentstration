using System.Text.Json;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Console;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ResourceRelationsPresentationTests
{
    private static SystemGraphNode Node(string kind) { var uid = Guid.NewGuid(); return new(SystemGraphIds.Definition(uid), new(uid, ResourceScopeRef.Instance, ResourceNamespace.Default, kind, kind), "definition"); }
    private static SystemGraphPage Page(SystemGraphNode[] nodes, SystemGraphRelation[] edges) => new(nodes, edges, "partial", DateTimeOffset.UnixEpoch, "partial", false, false, null);

    [TestMethod]
    public void VisibleLevelsContractToolDefinitionsAndNeverPromoteUnselectedToolSetMembers()
    {
        var agent = Node("Agent"); var other = Node("Agent"); var tool = Node("Tool"); var definition = Node("ToolDefinition") with { State = "publication" };
        var knowledge = Node("KnowledgeSource"); var data = Node("DataSource"); var set = Node("ToolSet") with { State = "publication" };
        var input = Page([agent, other, tool, definition, knowledge, data, set],
            [new(agent.Id, tool.Id, "toolset-access") { ViaNodeId = set.Id }, new(other.Id, set.Id, "declared-reference"),
             new(set.Id, tool.Id, "exact-dependency"), new(tool.Id, definition.Id, "exact-dependency"),
             new(definition.Id, knowledge.Id, "dynamic-dependency"), new(knowledge.Id, data.Id, "exact-dependency")]);
        var serialized = JsonSerializer.Serialize(input);
        var first = ResourceRelationsPresentation.Create(input, data.Id, SystemGraphDirection.Usages, 1);
        CollectionAssert.AreEquivalent(new[] { data.Id, knowledge.Id }, first.Summary.Graph.Nodes.Select(node => node.Id).ToArray());
        Assert.IsTrue(first.CanExpand);
        var expanded = ResourceRelationsPresentation.Create(input, data.Id, SystemGraphDirection.Usages, 3);
        CollectionAssert.AreEquivalent(new[] { data.Id, knowledge.Id, tool.Id, agent.Id }, expanded.Summary.Graph.Nodes.Select(node => node.Id).ToArray());
        Assert.AreEqual(set.Id, expanded.Summary.Links.Single(link => link.Source.Id == agent.Id).Paths.Single().Via!.Id);
        Assert.AreEqual(definition.Id, expanded.Summary.Links.Single(link => link.Target.Id == tool.Id).ToolDefinitions.Single().Id);
        Assert.AreEqual(serialized, JsonSerializer.Serialize(input));
    }

    [TestMethod]
    public void CyclesAndLargeNeighborhoodsStayBoundedWithTheExactRootPinned()
    {
        var root = Node("DataSource"); var siblings = Enumerable.Range(0, 120).Select(_ => Node("Tool")).ToArray();
        var input = Page([root, .. siblings], [.. siblings.Select(node => new SystemGraphRelation(node.Id, root.Id, "exact-dependency")), new(root.Id, siblings[0].Id, "dynamic-dependency")]);
        var result = ResourceRelationsPresentation.Create(input, root.Id, SystemGraphDirection.Usages, 3);
        Assert.HasCount(ResourceRelationsPresentation.NodeLimit, result.Summary.Graph.Nodes); Assert.AreEqual(root.Id, result.Summary.Graph.Nodes[0].Id);
        Assert.IsTrue(result.Limited); Assert.IsFalse(result.Summary.Graph.GloballyComplete);
        var ids = result.Summary.Graph.Nodes.Select(node => node.Id).ToHashSet();
        Assert.IsTrue(result.Summary.Graph.Relations.All(edge => ids.Contains(edge.Source) && ids.Contains(edge.Target)));
        Assert.IsEmpty(ResourceRelationsPresentation.Create(input, "missing", SystemGraphDirection.Usages, 1).Summary.Graph.Nodes);
    }
    [TestMethod]
    public void ThreeLevelsExposeTheModelProviderAndExtensionAndFilteringKeepsDepthSemantics()
    {
        var agent = Node("Agent"); var profile = Node("ModelProfile"); var provider = Node("ModelProvider"); var extension = Node("ExtensionRegistration");
        var input = Page([agent, profile, provider, extension], [new(agent.Id, profile.Id, "declared-reference"),
            new(profile.Id, provider.Id, "declared-reference"), new(provider.Id, extension.Id, "declared-reference")]);
        var two = ResourceRelationsPresentation.Create(input, agent.Id, SystemGraphDirection.Dependencies, 2, showTechnicalResources: true);
        CollectionAssert.AreEquivalent(new[] { agent.Id, profile.Id, provider.Id }, two.Summary.Graph.Nodes.Select(node => node.Id).ToArray());
        Assert.IsTrue(two.CanExpand);
        var hidden = new HashSet<string> { "Agent", "ModelProvider" };
        var three = ResourceRelationsPresentation.Create(input, agent.Id, SystemGraphDirection.Dependencies, 3, hidden, showTechnicalResources: true);
        CollectionAssert.AreEquivalent(new[] { agent.Id, profile.Id, extension.Id }, three.Summary.Graph.Nodes.Select(node => node.Id).ToArray());
        Assert.HasCount(1, three.Summary.Graph.Relations, "Hiding a type must not invent direct dependencies across the hidden resource.");
        Assert.AreEqual(4, three.TotalCount); Assert.AreEqual(1, three.HiddenCount); Assert.IsFalse(three.CanExpand);
        Assert.IsTrue(three.Kinds.Contains("ModelProvider"));
        var uses = ResourceRelationsPresentation.Create(input, extension.Id, SystemGraphDirection.Usages, 3, hidden, showTechnicalResources: true);
        CollectionAssert.AreEquivalent(new[] { extension.Id, profile.Id }, uses.Summary.Graph.Nodes.Select(node => node.Id).ToArray());
    }

    [TestMethod]
    public void HiddenTypesDoNotConsumeTheVisibleWindowBudgetOrChangeReceivedMetadata()
    {
        var root = Node("Agent"); var tools = Enumerable.Range(0, 120).Select(_ => Node("Tool")).ToArray(); var extension = Node("ExtensionRegistration");
        var input = Page([root, .. tools, extension], [.. tools.Select(tool => new SystemGraphRelation(root.Id, tool.Id, "declared-reference")),
            new(tools[^1].Id, extension.Id, "declared-reference")]);
        var serialized = JsonSerializer.Serialize(input);
        var result = ResourceRelationsPresentation.Create(input, root.Id, SystemGraphDirection.Dependencies, 2, new HashSet<string> { "Tool" }, showTechnicalResources: true);
        CollectionAssert.AreEquivalent(new[] { root.Id, extension.Id }, result.Summary.Graph.Nodes.Select(node => node.Id).ToArray());
        Assert.IsFalse(result.Limited); Assert.AreEqual(122, result.TotalCount); Assert.AreEqual(120, result.HiddenCount);
        Assert.AreEqual(serialized, JsonSerializer.Serialize(input));
    }

    [TestMethod]
    public void KnowledgeUsagesFollowPublicationsAndBindingsToAgents()
    {
        var knowledge = Node("Knowledge");
        var version = Node("KnowledgeVersion") with { State = "publication" };
        var binding = Node("KnowledgeBinding");
        var agent = Node("Agent");
        var data = Node("DataSource");
        var tool = Node("Tool");
        var part = binding with { Id = "bound-unit", State = "recorded-knowledge-unit", PartKind = "KnowledgeBoundUnit" };
        var input = Page([knowledge, version, binding, agent, data, tool, part],
            [new(knowledge.Id, version.Id, "knowledge-publication"), new(version.Id, binding.Id, "knowledge-local-binding"),
             new(agent.Id, binding.Id, "agent-knowledge-binding"), new(binding.Id, part.Id, "knowledge-unit"),
             new(part.Id, data.Id, "exact-dependency"), new(part.Id, tool.Id, "knowledge-tool-offer")]);

        var usages = ResourceRelationsPresentation.Create(input, knowledge.Id, SystemGraphDirection.Usages, 3);
        CollectionAssert.AreEquivalent(new[] { knowledge.Id, version.Id, binding.Id, agent.Id },
            usages.Summary.Graph.Nodes.Select(node => node.Id).ToArray());

        var dependencies = ResourceRelationsPresentation.Create(input, agent.Id, SystemGraphDirection.Dependencies, 3);
        CollectionAssert.AreEquivalent(new[] { agent.Id, binding.Id, part.Id, data.Id },
            dependencies.Summary.Graph.Nodes.Select(node => node.Id).ToArray());
        Assert.IsTrue(dependencies.Kinds.Contains("KnowledgeUnit"));
    }

    [TestMethod]
    public void MergesMatchedUnitsAfterTraversalAndKeepsOtherVersionsAndTargetsIndependent()
    {
        var knowledge = Node("Knowledge");
        var publication = Node("KnowledgeVersion");
        var otherPublication = Node("KnowledgeVersion");
        var binding = Node("KnowledgeBinding");
        var otherBinding = Node("KnowledgeBinding");
        var agent = Node("Agent");
        var source = Node("DataSource");
        var otherSource = Node("DataSource");
        var declared = publication with { Id = "unit:v1", PartKind = "KnowledgeUnit", DisplayName = "alerts" };
        var other = otherPublication with { Id = "unit:v2", PartKind = "KnowledgeUnit", DisplayName = "alerts" };
        var configured = binding with { Id = "unit:configured", PartKind = "KnowledgeBoundUnit", DisplayName = "alerts" };
        var sibling = otherBinding with { Id = "unit:sibling", PartKind = "KnowledgeBoundUnit", DisplayName = "alerts" };

        var input = Page([knowledge, publication, otherPublication, binding, otherBinding, agent, source, otherSource, declared, other, configured, sibling],
        [
            new(knowledge.Id, publication.Id, "knowledge-publication"),
            new(knowledge.Id, otherPublication.Id, "knowledge-publication"),
            new(publication.Id, binding.Id, "knowledge-local-binding"),
            new(publication.Id, otherBinding.Id, "knowledge-local-binding"),
            new(publication.Id, declared.Id, "knowledge-unit"),
            new(otherPublication.Id, other.Id, "knowledge-unit"),
            new(binding.Id, configured.Id, "knowledge-unit"),
            new(otherBinding.Id, sibling.Id, "knowledge-unit"),
            new(configured.Id, declared.Id, SystemGraphRelationKinds.KnowledgeUnitCorrespondence),
            new(sibling.Id, declared.Id, SystemGraphRelationKinds.KnowledgeUnitCorrespondence),
            new(configured.Id, source.Id, "exact-dependency"),
            new(sibling.Id, otherSource.Id, "exact-dependency"),
            new(agent.Id, binding.Id, "agent-knowledge-binding"),
            new(agent.Id, publication.Id, "agent-knowledge-version")
        ]);

        var view = ResourceRelationsPresentation.Create(input, knowledge.Id, SystemGraphDirection.Dependencies, 4).Summary;
        CollectionAssert.AreEquivalent(new[] { declared.Id, other.Id },
            view.Graph.Nodes.Where(node => node.PartKind == "KnowledgeUnit").Select(node => node.Id).ToArray());
        CollectionAssert.AreEquivalent(new[] { declared.Id, configured.Id, sibling.Id },
            view.RepresentedNodes[declared.Id].Select(node => node.Id).ToArray());
        var targetLink = view.Links.Single(link => link.Source.Id == declared.Id && link.Target.Id == source.Id);
        Assert.AreEqual(binding.Id, targetLink.Paths.Single().Via!.Id);
        Assert.AreEqual(configured.Id, targetLink.Paths.Single().Steps.Single().Source);

        var agentView = ResourceRelationsPresentation.Create(input, agent.Id, SystemGraphDirection.Dependencies, 4).Summary;
        Assert.AreEqual(declared.Id, agentView.Graph.Nodes.Single(node => node.PartKind == "KnowledgeUnit").Id);
        Assert.IsFalse(agentView.Graph.Nodes.Any(node => node.Id == otherSource.Id || node.Id == otherBinding.Id));
        var usages = ResourceRelationsPresentation.Create(input, source.Id, SystemGraphDirection.Usages, 4).Summary;
        Assert.IsTrue(usages.Graph.Nodes.Any(node => node.Id == agent.Id));
        Assert.IsFalse(usages.Graph.Nodes.Any(node => node.Id == otherBinding.Id));
    }
}
