using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task EveryShippedProfileDeclaresItsEffectiveVersion()
    {
        var root = Path.Combine(FindRepositoryRoot(), "deploy", "bootstrap", "profiles");
        var snapshot = await ShippedCatalog().GetSnapshotAsync(default);

        Assert.IsNull(snapshot.Error);
        Assert.IsNotEmpty(snapshot.Profiles);
        foreach (var profile in snapshot.Profiles)
        {
            Assert.IsTrue(profile.Valid, $"{profile.Name}: {profile.Error}");
            var yaml = await File.ReadAllTextAsync(Path.Combine(root, profile.Name, "profile.yaml"));
            var descriptor = ResourceManifestSerializer.FromYaml<BootstrapResourceDocument>(yaml);
            Assert.IsTrue(descriptor.Definition.TryGetProperty("version", out var version), profile.Name);
            Assert.AreEqual(version.GetString(), profile.Version, profile.Name);
        }
    }

    [TestMethod]
    public async Task NantesComposesProtectedStorageAndTwoUntransformedLocalSources()
    {
        var profiles = await ShippedCatalog().LoadAsync(["nantes-postgresql", "nantes-alertes"], default);
        var resources = profiles.SelectMany(profile => profile.Resources).Select(item => item.Resource).ToArray();
        JsonElement Definition(string kind, string name) =>
            resources.Single(item => item.Kind == kind && item.Metadata.Name == name).Definition;

        var password = Definition("Secret", "nantes-alertes-postgresql-password");
        Assert.AreEqual("Agentstration:Bootstrap:Secrets:NantesPostgreSqlPassword",
            password.GetProperty("valueFrom").GetProperty("configuration").GetString());
        var database = Definition("ConnectedService", "nantes-alertes-postgresql");
        var secret = database.GetProperty("bindings").EnumerateArray().Single(item => item.GetProperty("inputId").GetString() == "password");
        Assert.AreEqual("nantes-alertes-postgresql-password", secret.GetProperty("secret").GetProperty("resourceRef").GetProperty("name").GetString());
        var storage = Definition("Storage", "nantes-alertes-jsonb");
        Assert.AreEqual("documents-database", storage.GetProperty("connectedService").GetProperty("binding").GetString());
        Assert.AreEqual("postgresql.jsonb", storage.GetProperty("type").GetProperty("extensionContribution").GetProperty("contributionId").GetString());
        Assert.AreEqual("local", Definition("Storage", "nantes-alertes-content").GetProperty("type").GetProperty("resourceRef").GetProperty("name").GetString());

        var projection = Definition("Projection", "nantes-alertes");
        Assert.AreEqual("nantes-alertes-content", projection.GetProperty("output").GetProperty("storage").GetProperty("resourceRef").GetProperty("name").GetString());
        var sources = projection.GetProperty("dataSources").EnumerateArray().ToArray();
        Assert.HasCount(2, sources);
        foreach (var (name, output, discovery) in new[]
        {
            ("nantes-alertes", "alertes", "nantes-operations"),
            ("nantes-actualites", "rss", "nantes-news-operations")
        })
        {
            var input = sources.Single(item => item.GetProperty("dataSource").GetProperty("name").GetString() == name);
            Assert.IsTrue(input.GetProperty("required").GetBoolean());
            Assert.IsFalse(input.TryGetProperty("transformationFlow", out _));
            var dataset = Definition("DataSource", name).GetProperty("dataset");
            Assert.AreEqual("nantes-alertes-content", dataset.GetProperty("storage").GetProperty("resourceRef").GetProperty("name").GetString());
            var acquisition = dataset.GetProperty("acquisition");
            var operation = acquisition.GetProperty("operation").GetProperty("resourceRef");
            Assert.AreEqual(discovery, operation.GetProperty("name").GetString());
            Assert.AreEqual(output, operation.GetProperty("output").GetString());
            var selected = Definition("ConnectedServiceOperationDiscovery", discovery).GetProperty("operations").EnumerateArray().Single();
            Assert.AreEqual(output, selected.GetProperty("name").GetString());
            Assert.IsTrue(selected.GetProperty("enabled").GetBoolean());
            var selector = selected.GetProperty("selector");
            Assert.AreEqual("GET", selector.GetProperty("method").GetString());
            var parameters = acquisition.GetProperty("parameters");
            if (output == "alertes")
            {
                Assert.AreEqual("getRecords", selector.GetProperty("operationId").GetString());
                Assert.AreEqual("/catalog/datasets/{dataset_id}/records", selector.GetProperty("path").GetString());
                Assert.AreEqual("244400404_alertes-notifications-nantes-metropole", parameters.GetProperty("path").GetProperty("dataset_id").GetString());
                Assert.AreEqual(20, parameters.GetProperty("query").GetProperty("limit").GetProperty("valueFrom").GetProperty("default").GetInt32());
            }
            else
            {
                Assert.AreEqual("https://news.google.com/rss/search", selector.GetProperty("endpoint").GetString());
                Assert.AreEqual("Nantes when:1d", parameters.GetProperty("q").GetString());
                Assert.AreEqual("fr", parameters.GetProperty("hl").GetString());
                Assert.AreEqual("FR", parameters.GetProperty("gl").GetString());
                Assert.AreEqual("FR:fr", parameters.GetProperty("ceid").GetString());
            }
        }
    }

    private static BootstrapProfileCatalog ShippedCatalog()
    {
        var root = FindRepositoryRoot();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agentstration:Bootstrap:Path"] = Path.Combine(root, "deploy", "bootstrap", "profiles")
        }).Build();
        return new BootstrapProfileCatalog(configuration, new TestHostEnvironment(root));
    }
}
