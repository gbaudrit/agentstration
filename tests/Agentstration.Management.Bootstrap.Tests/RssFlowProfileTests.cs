using Agentstration.Infrastructure.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task CompleteNantesProfileDeclaresBothSourcesAndTheirConsumersInApplicationOrder()
    {
        var root = FindRepositoryRoot();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agentstration:Bootstrap:Path"] = Path.Combine(root, "deploy", "bootstrap", "profiles")
        }).Build();
        var archiveReader = new ZipPackArchiveReader();
        var catalog = new BootstrapProfileCatalog(configuration, new TestHostEnvironment(root), archiveReader);
        var snapshot = await catalog.GetSnapshotAsync(default);
        var summary = snapshot.Profiles.Single(profile => profile.Name == "rss-2-0-complete");
        Assert.IsTrue(summary.Valid, summary.Error);
        Assert.AreEqual(BootstrapProfileScope.Workspace, summary.Scope);
        Assert.AreEqual("2.0.1", summary.Version);
        Assert.AreEqual("nantes", summary.BundledPackProfile);
        CollectionAssert.AreEquivalent(new[] { "ollama", "foundry" }, summary.Infrastructure!.Variants.Select(item => item.Name).ToArray());
        Assert.HasCount(4, summary.InfrastructureModelInputs!);
        var providerBinding = summary.Bindings.Single();
        Assert.AreEqual(BootstrapBindingTargetKind.ModelProvider, providerBinding.TargetKind);
        Assert.IsTrue(providerBinding.Required);
        Assert.IsTrue(summary.InfrastructureModelInputs!.All(input => input.ProviderBinding == providerBinding.Name && input.Provider is null));
        var loaded = (await catalog.LoadAsync([summary.Name], default)).Single();
        Assert.AreEqual(PackBootstrapKinds.PackInstallation, loaded.Resources.Single().Resource.Kind);
        await using var bytes = File.OpenRead(Path.Combine(loaded.DirectoryPath, "nantes.pack.zip"));
        var archive = await archiveReader.ReadAsync(bytes, "nantes.pack.zip", default);
        var profile = archive.ProfileContents.Single();
        var resources = profile.Resources.Where(resource => !resource.Path.Contains("/foundry/", StringComparison.Ordinal))
            .Select(resource => ResourceManifestSerializer.FromJson<BootstrapResourceDocument>(resource.Manifest.GetRawText())).ToArray();
        Assert.HasCount(33, resources);
        Assert.IsFalse(resources.Any(resource => resource.Kind is "Vault" or "Secret" or "ModelProvider"));

        var storage = Named("Storage", "rss-2-0-postgresql");
        var knowledge = Named("Knowledge", "nantes-metropole-knowledge");
        var knowledgeBinding = Named("KnowledgeBinding", "nantes-metropole-knowledge-local");
        var agent = Named("Agent", "nantes-veille-memoire");
        var model = Named("ModelProfile", "nantes-tool-chat");
        Assert.AreEqual(providerBinding.Name, model.Definition.GetProperty("provider").GetProperty("binding").GetString());
        Assert.AreEqual("qwen3:1.7b", model.Definition.GetProperty("model").GetProperty("name").GetProperty("valueFrom").GetProperty("default").GetString());
        Assert.AreEqual("nantes-tool-chat", agent.Definition.GetProperty("modelProfile").GetProperty("name").GetString());
        var shared = agent.Definition.GetProperty("knowledgeRequirements").EnumerateArray().Single();
        Assert.AreEqual(knowledgeBinding.Metadata.Name, shared.GetProperty("binding").GetProperty("name").GetString());
        Assert.AreEqual(knowledge.Definition.GetProperty("publish").GetString(), shared.GetProperty("version").GetString());
        var selectedOperations = shared.GetProperty("operations").EnumerateArray().ToArray();
        var privateMemory = agent.Definition.GetProperty("privateStoreRequirements").EnumerateArray().Single();
        Assert.AreEqual(shared.GetProperty("key").GetString(), privateMemory.GetProperty("knowledgeKey").GetString());
        Assert.AreEqual("hindsight-memory", privateMemory.GetProperty("profile").GetProperty("name").GetString());
        Assert.AreEqual("1.0.0", privateMemory.GetProperty("version").GetString());
        Assert.AreEqual("perInitiatorIdentity", privateMemory.GetProperty("policy").GetProperty("isolation").GetString());
        CollectionAssert.AreEqual(new[] { "recall", "retain" }, privateMemory.GetProperty("operations").EnumerateArray()
            .Select(operation => operation.GetProperty("operation").GetString()).ToArray());
        var rssMapping = Named("DataMaterialization", "rss-items-mapping");
        CollectionAssert.AreEqual(new[] { "title", "description", "link", "publishedAt" }, rssMapping.Definition
            .GetProperty("draft").GetProperty("selection").GetProperty("properties").EnumerateArray()
            .Select(property => property.GetProperty("sourceName").GetString()).ToArray());
        Assert.AreEqual("postgresql.jsonb", storage.Definition.GetProperty("type").GetProperty("extensionContribution").GetProperty("contributionId").GetString());
        var database = storage.Definition.GetProperty("connectedService").GetProperty("resourceRef");
        Assert.AreEqual("nantes-alertes-postgresql", database.GetProperty("name").GetString());
        Assert.AreEqual("/instance", database.GetProperty("scopeRef").GetString());
        Assert.IsEmpty(resources.Where(resource => resource.Kind == "Storage" && resource.Definition.TryGetProperty("collections", out _)));
        var units = knowledge.Definition.GetProperty("content").GetProperty("units").EnumerateArray().ToArray();
        var inputs = knowledgeBinding.Definition.GetProperty("units").EnumerateArray().ToArray();
        var offers = knowledgeBinding.Definition.GetProperty("toolOffers").EnumerateArray().ToArray();
        foreach (var (sourceName, spaceName, mappingName, discoveryName, pointer, producerName, entitySet, unit) in new[]
        {
            ("rss-2-0-actualites", "rss-2-0-articles", "rss-items-mapping", "rss-2-0-google-news-operations", "/items", "rss-articles-producer", "RssItems", "actualites"),
            ("nantes-metropole-alertes", "nantes-metropole-alertes", "nantes-metropole-alertes-mapping", "nantes-metropole-operations", "/results", "nantes-alerts-producer", "NantesAlerts", "alertes")
        })
        {
            var source = Named("DataSource", sourceName);
            var materialization = Named("DataMaterialization", mappingName);
            var space = Named("Store", spaceName);
            var discovery = Named("ConnectedServiceOperationDiscovery", discoveryName);
            var exposure = Named("DataSourceQueryExposure", sourceName);
            var binding = source.Definition.GetProperty("materializationBinding");
            Assert.AreEqual(storage.Metadata.Name, space.Definition.GetProperty("storage").GetProperty("name").GetString());
            Assert.AreEqual(space.Metadata.Name, binding.GetProperty("store").GetProperty("name").GetString());
            Assert.AreEqual(materialization.Metadata.Name, binding.GetProperty("materialization").GetProperty("name").GetString());
            Assert.AreEqual(pointer, materialization.Definition.GetProperty("draft").GetProperty("selection").GetProperty("sourcePointer").GetString());
            Assert.AreEqual(discovery.Metadata.Name, source.Definition.GetProperty("dataset").GetProperty("acquisition")
                .GetProperty("operation").GetProperty("resourceRef").GetProperty("name").GetString());
            var producer = Named("StoreProducerBinding", producerName);
            Assert.AreEqual(sourceName, producer.Definition.GetProperty("producer").GetProperty("name").GetString());
            Assert.AreEqual(spaceName, producer.Definition.GetProperty("store").GetProperty("name").GetString());
            Assert.AreEqual(entitySet, producer.Definition.GetProperty("entitySet").GetString());
            Assert.IsTrue(Array.IndexOf(resources, space) < Array.IndexOf(resources, producer));
            Assert.IsTrue(Array.IndexOf(resources, source) < Array.IndexOf(resources, producer));
            Assert.IsTrue(Array.IndexOf(resources, source) < Array.IndexOf(resources, exposure));
            Assert.IsTrue(Array.IndexOf(resources, exposure) < Array.IndexOf(resources, knowledgeBinding));
            Assert.IsTrue(units.Any(input => input.GetProperty("key").GetString() == unit));
            var selected = inputs.Single(input => input.GetProperty("unit").GetString() == unit);
            Assert.AreEqual(sourceName, selected.GetProperty("dataSource").GetProperty("name").GetString());
            Assert.IsTrue(selected.GetProperty("useDefaultQueryTool").GetBoolean());
            var offer = offers.Single(item => item.GetProperty("unit").GetString() == unit);
            Assert.AreEqual(offer.GetProperty("name").GetString(),
                selectedOperations.Single(item => item.GetProperty("unit").GetString() == unit).GetProperty("name").GetString());
        }

        var newsQuery = Named("DataSource", "rss-2-0-actualites").Definition.GetProperty("dataset")
            .GetProperty("acquisition").GetProperty("parameters").GetProperty("q").GetProperty("valueFrom");
        Assert.AreEqual("Agentstration:Bootstrap:Parameters:RssNewsQuery", newsQuery.GetProperty("configuration").GetString());
        Assert.AreEqual("Nantes when:1h", newsQuery.GetProperty("default").GetString());

        var classifier = Named("Agent", "nantes-item-classifier");
        var classifierModel = Named("ModelProfile", "nantes-json-classifier");
        Assert.AreEqual(classifierModel.Metadata.Name, classifier.Definition.GetProperty("modelProfile").GetProperty("name").GetString());
        Assert.IsFalse(classifierModel.Definition.TryGetProperty("output", out _));
        Assert.AreEqual("disabled", classifierModel.Definition.GetProperty("reasoning").GetProperty("mode").GetString());
        Assert.IsFalse(classifier.Definition.TryGetProperty("knowledgeRequirements", out _));
        Assert.IsFalse(classifier.Definition.TryGetProperty("privateStoreRequirements", out _));
        Assert.IsFalse(classifier.Definition.TryGetProperty("tools", out _));
        Assert.AreEqual("object", classifier.Definition.GetProperty("outputSchema").GetProperty("type").GetString());
        var classification = Named("Flow", "nantes-classification");
        Assert.IsTrue(classification.Definition.GetProperty("publish").GetBoolean());
        var graph = classification.Definition.GetProperty("graph");
        var steps = graph.GetProperty("steps").EnumerateArray().ToArray();
        CollectionAssert.AreEquivalent(new[] { "actualites", "alertes" }, steps.Where(step => step.GetProperty("type").GetString() == "foreach")
            .Select(step => step.GetProperty("source").GetProperty("output").GetString()).ToArray());
        var classifiers = steps.Where(step => step.GetProperty("type").GetString() == "agent").ToArray();
        Assert.HasCount(2, classifiers);
        foreach (var step in classifiers)
        {
            var constraint = step.GetProperty("constraints").EnumerateArray().Single();
            Assert.AreEqual("outputContract", constraint.GetProperty("type").GetString());
            Assert.AreEqual(5, constraint.GetProperty("retries").GetInt32());
        }
        Assert.IsTrue(classifiers.All(step => step.GetProperty("agent").GetProperty("resourceId").GetString() == classifier.Metadata.Name
            && step.GetProperty("agent").GetProperty("version").GetInt64() == 1));
        Assert.IsTrue(Array.IndexOf(resources, knowledgeBinding) < Array.IndexOf(resources, classification));
        Assert.IsTrue(Array.IndexOf(resources, classifier) < Array.IndexOf(resources, classification));

        var projection = Named("Projection", "nantes-classified-records");
        var projectionFlow = Named("Flow", "nantes-classification-projection");
        var corpusStore = Named("Store", "nantes-classified-records");
        var corpusAgent = Named("Agent", "nantes-corpus-classe");
        Assert.IsTrue(Array.IndexOf(resources, corpusStore) < Array.IndexOf(resources, knowledgeBinding));
        Assert.IsTrue(Array.IndexOf(resources, classification) < Array.IndexOf(resources, projectionFlow));
        Assert.IsTrue(Array.IndexOf(resources, projectionFlow) < Array.IndexOf(resources, projection));
        Assert.AreEqual(corpusStore.Metadata.Name, inputs.Single(item => item.GetProperty("unit").GetString() == "corpus")
            .GetProperty("existingStore").GetProperty("name").GetString());
        Assert.AreEqual("query", offers.Single(item => item.GetProperty("unit").GetString() == "corpus").GetProperty("name").GetString());
        var corpusRequirement = corpusAgent.Definition.GetProperty("knowledgeRequirements").EnumerateArray().Single();
        Assert.AreEqual(knowledgeBinding.Metadata.Name, corpusRequirement.GetProperty("binding").GetProperty("name").GetString());
        Assert.AreEqual("corpus", corpusRequirement.GetProperty("operations").EnumerateArray().Single().GetProperty("unit").GetString());

        BootstrapResourceDocument Named(string kind, string name) =>
            resources.Single(resource => resource.Kind == kind && resource.Metadata.Name == name);
    }

    [TestMethod]
    public async Task RssTransformationFlowProfileIsAnOptionalInstanceCatalogEntry()
    {
        var root = FindRepositoryRoot();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agentstration:Bootstrap:Path"] = Path.Combine(root, "deploy", "bootstrap", "profiles")
        }).Build();
        var catalog = new BootstrapProfileCatalog(configuration, new TestHostEnvironment(root));
        var snapshot = await catalog.GetSnapshotAsync(default);
        var profile = snapshot.Profiles.Single(value => value.Name == "rss-2-0-flow");
        Assert.IsTrue(profile.Valid, profile.Error);
        Assert.AreEqual(BootstrapProfileScope.Instance, profile.Scope);
        Assert.IsFalse(snapshot.InitialProfiles.Contains(profile.Name, StringComparer.Ordinal));
        var loaded = await catalog.LoadAsync([profile.Name], default);
        var document = loaded.Single().Resources.Single().Resource;
        Assert.AreEqual("Flow", document.Kind);
        Assert.AreEqual("rss-2-0-items", document.Metadata.Name);
    }
}
