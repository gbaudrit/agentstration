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

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void OverviewFollowsPrivateMemoryAndUsesOnlyMatchingServiceGenerations(bool current)
    {
        var agent = Node("Agent", "Nantes");
        var profile = Node("StoreProfileVersion", "hindsight-memory", version: "1.0.0");
        var storage = Node("Storage", "Hindsight");
        var storageType = Node("StorageType", "Hindsight memory", version: "1.0.0");
        var extension = Node("ExtensionRegistration", "paired-123") with { DisplayName = "Hindsight" };
        var extensionPin = Pin(extension with { DisplayName = null }, 1);
        var service = Node("ConnectedService", "Hindsight API") with { Evidence = new(3) };
        var pinned = Pin(service, current ? 3 : 2);
        var endpoint = service with
        {
            Id = "external-service:hindsight:endpoint",
            State = "declared-external-service",
            ExternalService = new("https://hindsight.invalid", "endpoint")
        };
        var duplicate = endpoint with { Id = "external-service:hindsight:duplicate" };
        var alternate = endpoint with
        {
            Id = "external-service:hindsight:alternate",
            ExternalService = new("https://other.invalid:8443", "alternate")
        };
        var otherStore = Node("Store", "Unrelated");
        var observation = new SystemGraphPage(
            [agent, profile, storage, storageType, extension, extensionPin, service, pinned, endpoint, duplicate, alternate, otherStore],
            [
                new(agent.Id, profile.Id, "agent-private-store-profile") { Label = "memoire" },
                new(profile.Id, storage.Id, "exact-dependency", "snapshot.storage"),
                new(storage.Id, storageType.Id, "exact-dependency", "definition.type") { Role = SystemGraphRelationRoles.ImplementationType },
                new(storageType.Id, extensionPin.Id, "exact-dependency", "versions.contribution.provider") { Role = SystemGraphRelationRoles.ExtensionProvider },
                new(storage.Id, pinned.Id, "exact-dependency", "definition.connectedService"),
                new(service.Id, endpoint.Id, "declared-external-service"),
                new(service.Id, duplicate.Id, "declared-external-service"),
                new(service.Id, alternate.Id, "declared-external-service")
            ], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);

        var map = ResourceRelationshipMaps.Create(observation, agent.Id);
        CollectionAssert.AreEquivalent(new[] { agent.Id, profile.Id, storage.Id, service.Id }, map.Graph.Nodes.Select(node => node.Id).ToArray());
        Assert.AreEqual("memoire", map.Links.Single(link => link.Caption == "PrivateMemory").Evidence.Paths.Single().Steps.Single().Label);
        Assert.HasCount(3, map.Links);
        if (current) CollectionAssert.AreEqual(new[] { "https://hindsight.invalid", "https://other.invalid:8443" }, map.ExternalOrigins[service.Id].ToArray());
        else Assert.IsEmpty(map.ExternalOrigins);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void DataSourceOverviewFollowsItsPinnedOperationWithoutDisplayingAnOperationCard(bool current)
    {
        var dataSource = Node("DataSource", "Alertes Nantes");
        var operation = Node("ConnectedServiceOperation", "Query dataset") with { Evidence = new(2) };
        var pinned = Pin(operation, current ? 2 : 1);
        var service = Node("ConnectedService", "Nantes API");
        var observation = new SystemGraphPage([dataSource, operation, pinned, service],
            [
                new(dataSource.Id, pinned.Id, "exact-dependency", "definition.dataset.acquisition.operation"),
                new(operation.Id, service.Id, "exact-dependency", "definition.service")
            ], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);

        var map = ResourceRelationshipMaps.Create(observation, dataSource.Id);
        Assert.AreEqual(current ? 2 : 1, map.Graph.Nodes.Count);
        Assert.IsFalse(map.Graph.Nodes.Any(node => node.DisplayKind == "ConnectedServiceOperation"));
        if (current)
        {
            var link = map.Links.Single(value => value.Caption == "AcquiresFrom").Evidence;
            Assert.AreEqual(service.Id, link.Target.Id);
            Assert.AreEqual(2, link.Paths.Single().Steps.Count);
        }
        else Assert.IsEmpty(map.Links);
    }

    [TestMethod]
    public void KnowledgeOverviewGroupsRevisionConsumersUnderTheirAuthorizedAgent()
    {
        var knowledge = Node("KnowledgeVersion", "Nantes", version: "1.0.0");
        var agent = Node("Agent", "Veille");
        var first = Node("AgentRevision", "veille-1", version: "1");
        var second = Node("AgentRevision", "veille-2", version: "2");
        var unknown = Node("AgentRevision", "unresolved-owner", version: "1");
        var access = new SystemGraphRelation(first.Id, knowledge.Id, SystemGraphRelationKinds.AgentKnowledgeExploitation);
        var access2 = access with { Source = second.Id };
        var observation = new SystemGraphPage([knowledge, agent, first, second, unknown],
            [new(agent.Id, first.Id, "publication"), new(agent.Id, second.Id, "publication"), access, access2,
                access with { Source = unknown.Id }], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);

        var map = ResourceRelationshipMaps.Create(observation, knowledge.Id);
        CollectionAssert.AreEquivalent(new[] { knowledge.Id, agent.Id }, map.Graph.Nodes.Select(node => node.Id).ToArray());
        var link = map.Links.Single();
        Assert.AreEqual(agent.Id, link.Evidence.Source.Id);
        Assert.AreEqual(knowledge.Id, link.Evidence.Target.Id);
        CollectionAssert.AreEquivalent(new[] { access, access2 }, link.Evidence.Paths.Select(path => path.Steps.Single()).ToArray());
    }

    [TestMethod]
    public void KnowledgeOverviewFollowsOnlyTheSelectedPublicationToItsSourcesAndStorage()
    {
        var knowledge = Node("Knowledge", "Nantes");
        var publication = Node("KnowledgeVersion", "Nantes", version: "1.0.0");
        var sibling = Node("KnowledgeVersion", "Nantes", version: "2.0.0");
        var siblingBinding = Node("KnowledgeBinding", "Sibling binding");
        var siblingUnit = Node("KnowledgeBinding", "Other", part: "KnowledgeBoundUnit");
        var siblingSource = Node("DataSource", "Sibling source");
        var binding = Node("KnowledgeBinding", "Nantes local");
        var unit = Node("KnowledgeBinding", "Alerts", part: "KnowledgeBoundUnit");
        var source = Node("DataSource", "Alert source");
        var store = Node("Store", "Alert store");
        var storage = Node("Storage", "Shared storage");
        var observation = new SystemGraphPage([knowledge, publication, sibling, siblingBinding, siblingUnit, siblingSource, binding, unit, source, store, storage],
            [
                new(knowledge.Id, publication.Id, "knowledge-publication"),
                new(knowledge.Id, sibling.Id, "knowledge-publication"),
                new(sibling.Id, siblingBinding.Id, "knowledge-local-binding"),
                new(siblingBinding.Id, siblingUnit.Id, "knowledge-unit"),
                new(siblingUnit.Id, siblingSource.Id, "exact-dependency"),
                new(publication.Id, binding.Id, "knowledge-local-binding"),
                new(binding.Id, unit.Id, "knowledge-unit"),
                new(unit.Id, source.Id, "exact-dependency"),
                new(source.Id, store.Id, "store-producer-output"),
                new(store.Id, storage.Id, "exact-dependency")
            ], "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);

        var map = ResourceRelationshipMaps.Create(observation, publication.Id);
        CollectionAssert.AreEquivalent(new[] { publication.Id, source.Id, store.Id, storage.Id },
            map.Graph.Nodes.Select(node => node.Id).ToArray());
        CollectionAssert.AreEquivalent(new[] { "UsesData", "Feeds", "UsesStorage" },
            map.Links.Select(link => link.Caption).ToArray());
        Assert.HasCount(3, map.Links.Single(link => link.Caption == "UsesData").Evidence.Paths.Single().Steps);
    }

    [TestMethod]
    public void DataSourceOverviewShowsItsConfiguredProfile()
    {
        var source = Node("DataSource", "Alert source");
        var selectedProfile = Node("DataSourceProfile", "Alerts");
        var otherProfile = Node("DataSourceProfile", "Other profile");
        var reference = new SystemGraphRelation(source.Id, selectedProfile.Id, "dynamic-dependency", "definition.profile");
        var observation = new SystemGraphPage([source, selectedProfile, otherProfile],
            [reference, new(source.Id, otherProfile.Id, "dynamic-dependency", "definition.other")],
            "snapshot", DateTimeOffset.UnixEpoch, "partial", false, false, null);

        var map = ResourceRelationshipMaps.Create(observation, source.Id);
        CollectionAssert.AreEquivalent(new[] { source.Id, selectedProfile.Id }, map.Graph.Nodes.Select(node => node.Id).ToArray());
        var link = map.Links.Single();
        Assert.AreEqual("UsesProfile", link.Caption);
        Assert.AreEqual(reference, link.Evidence.Paths.Single().Steps.Single());
    }

    private static SystemGraphNode Pin(SystemGraphNode definition, long generation) => definition with
    {
        Id = SystemGraphIds.Generation(definition.Identity.ResourceUid, generation),
        State = "recorded-generation",
        Evidence = new(generation)
    };

    private static SystemGraphNode Node(string kind, string name, string? version = null, string? part = null)
    {
        var uid = Guid.NewGuid();
        return new(SystemGraphIds.Definition(uid), new(uid, ResourceScopeRef.Instance, ResourceNamespace.Default, kind, name),
            version is null ? "definition" : "publication", new(Publication: version))
        { PartKind = part };
    }
}
