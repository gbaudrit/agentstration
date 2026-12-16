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
        var catalog = new BootstrapProfileCatalog(configuration, new TestHostEnvironment(root));
        var loaded = (await catalog.LoadAsync(["rss-2-0-complete"], default)).Single();
        var resources = loaded.Resources.Select(value => value.Resource).ToArray();

        Assert.AreEqual(BootstrapProfileScope.Instance, loaded.Summary.Scope);
        CollectionAssert.AreEqual(new[] { "Schema", "Schema", "Schema", "Schema", "Vault", "Secret", "ConnectedService",
            "Storage", "DataMaterialization", "Store", "ConnectedService", "ConnectedServiceOperationDiscovery", "DataSource",
            "ConnectedService", "ConnectedServiceOperationDiscovery", "DataMaterialization", "Store", "DataSource",
            "DataSourceQueryExposure", "DataSourceQueryExposure", "StoreProducerBinding", "StoreProducerBinding", "KnowledgeSource" },
            resources.Select(resource => resource.Kind).ToArray());

        var storage = Named("Storage", "rss-2-0-postgresql");
        var knowledge = Named("KnowledgeSource", "nantes-metropole-knowledge");
        Assert.AreEqual("postgresql.jsonb", storage.Definition.GetProperty("type").GetProperty("extensionContribution").GetProperty("contributionId").GetString());
        Assert.IsFalse(knowledge.Definition.TryGetProperty("output", out _));
        Assert.IsEmpty(resources.Where(resource => resource.Kind == "Storage" && resource.Definition.TryGetProperty("collections", out _)));
        var inputs = knowledge.Definition.GetProperty("dataSources").EnumerateArray().ToArray();
        foreach (var (sourceName, spaceName, mappingName, discoveryName, pointer, producerName, entitySet) in new[]
        {
            ("rss-2-0-actualites", "rss-2-0-articles", "rss-items-mapping", "rss-2-0-google-news-operations", "/items", "rss-articles-producer", "RssItems"),
            ("nantes-metropole-alertes", "nantes-metropole-alertes", "nantes-metropole-alertes-mapping", "nantes-metropole-operations", "/results", "nantes-alerts-producer", "NantesAlerts")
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
            Assert.IsTrue(Array.IndexOf(resources, source) < Array.IndexOf(resources, knowledge));
            Assert.IsTrue(inputs.Any(input => input.GetProperty("dataSource").GetProperty("name").GetString() == sourceName));
        }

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
