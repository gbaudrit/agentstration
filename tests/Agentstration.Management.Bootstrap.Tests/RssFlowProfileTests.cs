using Agentstration.ResourceManagement.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task CompleteRssProfileDeclaresItsDependenciesInApplicationOrder()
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
        CollectionAssert.AreEqual(new[] { "Schema", "Schema", "Schema", "Vault", "Secret", "ConnectedService",
            "Storage", "DataMaterialization", "DataSpace", "ConnectedService", "ConnectedServiceOperationDiscovery", "DataSource" },
            resources.Select(resource => resource.Kind).ToArray());

        var storage = resources.Single(resource => resource.Kind == "Storage");
        var materialization = resources.Single(resource => resource.Kind == "DataMaterialization");
        var space = resources.Single(resource => resource.Kind == "DataSpace");
        var discovery = resources.Single(resource => resource.Kind == "ConnectedServiceOperationDiscovery");
        var producer = resources.Single(resource => resource.Kind == "DataSource").Definition;

        Assert.AreEqual(storage.Metadata.Name, space.Definition.GetProperty("storage").GetProperty("name").GetString());
        var binding = producer.GetProperty("materializationBinding");
        Assert.AreEqual(space.Metadata.Name, binding.GetProperty("dataSpace").GetProperty("name").GetString());
        Assert.AreEqual(materialization.Metadata.Name, binding.GetProperty("materialization").GetProperty("name").GetString());
        Assert.AreEqual(discovery.Metadata.Name, producer.GetProperty("dataset").GetProperty("acquisition")
            .GetProperty("operation").GetProperty("resourceRef").GetProperty("name").GetString());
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
