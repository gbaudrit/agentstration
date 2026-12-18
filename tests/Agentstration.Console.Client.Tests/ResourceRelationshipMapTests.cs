using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Console;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ResourceRelationshipMapTests
{
    [TestMethod]
    public void AgentOverviewFollowsExactCallersAndOnlySelectedKnowledgeBindingsToSharedStorage()
    {
        var agent = Node("Agent", "Nantes");
        var revision = Node("AgentRevision", "Nantes-2", version: "2");
        var caller = Node("Flow", "Daily", version: "1.0.0");
        var unrelatedAgent = Node("AgentRevision", "Other", version: "1");
        var unrelatedFlow = Node("Flow", "Other flow", version: "1.0.0");
        var publication = Node("KnowledgeVersion", "Nantes", version: "1.0.0");
        var binding = Node("KnowledgeBinding", "Selected");
        var otherBinding = Node("KnowledgeBinding", "Other binding");
        var alerts = Node("KnowledgeBinding", "alerts", part: "KnowledgeBoundUnit");
        var news = Node("KnowledgeBinding", "news", part: "KnowledgeBoundUnit");
        var other = Node("KnowledgeBinding", "other", part: "KnowledgeBoundUnit");
        var alertsSource = Node("DataSource", "Alert source");
        var newsSource = Node("DataSource", "News source");
        var otherSource = Node("DataSource", "Unselected source");
        var alertsStore = Node("Store", "Alerts store");
        var newsStore = Node("Store", "News store");
        var storage = Node("Storage", "Shared storage");
        var unit = Node("KnowledgeVersion", "alerts", part: "KnowledgeUnit");
        var tool = Node("Tool", "Alert tool");
        var call = new SystemGraphRelation(caller.Id, revision.Id, "exact-dependency", "graph.steps[inspect].agent");
        var access = new SystemGraphRelation(agent.Id, publication.Id, SystemGraphRelationKinds.AgentKnowledgeExploitation)
        {
            ViaNodeId = binding.Id,
            Path = new(tool.Id, unit.Id, "nantes_alertes_query", "agent-knowledge-version")
        };
        var observation = new SystemGraphPage(
            [agent, revision, caller, unrelatedAgent, unrelatedFlow, publication, binding, otherBinding, alerts, news, other, alertsSource,
                newsSource, otherSource, alertsStore, newsStore, storage, unit, tool],
            [
                new(agent.Id, revision.Id, "publication"), call, new(unrelatedFlow.Id, unrelatedAgent.Id, "exact-dependency"), access,
                new(publication.Id, binding.Id, "knowledge-local-binding"), new(publication.Id, otherBinding.Id, "knowledge-local-binding"),
                new(binding.Id, alerts.Id, "knowledge-unit"), new(binding.Id, news.Id, "knowledge-unit"), new(otherBinding.Id, other.Id, "knowledge-unit"),
                new(alerts.Id, alertsSource.Id, "exact-dependency"), new(news.Id, newsSource.Id, "exact-dependency"), new(other.Id, otherSource.Id, "exact-dependency"),
                new(alertsSource.Id, alertsStore.Id, "store-producer-output"), new(newsSource.Id, newsStore.Id, "store-producer-output"),
                new(alertsStore.Id, storage.Id, "exact-dependency"), new(newsStore.Id, storage.Id, "exact-dependency")
            ], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);

        var map = ResourceRelationshipMaps.Create(observation, agent.Id);
        CollectionAssert.AreEquivalent(new[] { agent.Id, caller.Id, publication.Id, alertsSource.Id, newsSource.Id, alertsStore.Id, newsStore.Id, storage.Id },
            map.Graph.Nodes.Select(node => node.Id).ToArray());
        var callerLink = map.Links.Single(link => link.Caption == "Calls").Evidence;
        Assert.AreEqual(agent.Id, callerLink.Target.Id);
        Assert.AreEqual(call, callerLink.Paths.Single().Steps.Single(), "The overview preserves the pin to the exact revision.");
        Assert.AreEqual(access, map.Links.Single(link => link.Caption == "Knowledge").Evidence.Paths.Single().Steps.Single());
        Assert.AreEqual(2, map.Links.Count(link => link.Caption == "UsesData" && link.Evidence.Paths.Single().Steps.Count == 3));
        Assert.AreEqual(2, map.Graph.Relations.Count(edge => edge.Target == storage.Id));
    }

    private static SystemGraphNode Node(string kind, string name, string? version = null, string? part = null)
    {
        var uid = Guid.NewGuid();
        return new(SystemGraphIds.Definition(uid), new(uid, ResourceScopeRef.Instance, ResourceNamespace.Default, kind, name),
            version is null ? "definition" : "publication", new(Publication: version))
        { PartKind = part };
    }
}
