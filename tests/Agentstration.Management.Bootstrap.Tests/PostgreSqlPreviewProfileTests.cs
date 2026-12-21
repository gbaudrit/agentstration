using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Schemas;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task PostgreSqlPreviewProfileIsOptionalAndUsesTargetSuppliedConnectionBindings()
    {
        var root = FindRepositoryRoot();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agentstration:Bootstrap:Path"] = Path.Combine(root, "deploy", "bootstrap", "profiles")
        }).Build();
        var catalog = new BootstrapProfileCatalog(configuration, new TestHostEnvironment(root));
        var snapshot = await catalog.GetSnapshotAsync(default);
        var profile = snapshot.Profiles.Single(value => value.Name == "preview-postgresql-documents");

        Assert.IsTrue(profile.Valid, profile.Error);
        Assert.AreEqual(BootstrapProfileScope.Instance, profile.Scope);
        Assert.AreEqual(7, profile.ResourceCount);
        Assert.IsFalse(snapshot.InitialProfiles.Contains(profile.Name, StringComparer.Ordinal));
        Assert.IsEmpty(profile.Bindings, "Connection values come from the target configuration, without interactive bindings.");
        var loaded = await catalog.LoadAsync([profile.Name], default);
        var resources = loaded.Single().Resources.Select(value => value.Resource).ToArray();
        CollectionAssert.AreEqual(new[] { "Schema", "Vault", "Secret", "ConnectedService", "Storage", "DataMaterialization", "DataSpace" },
            resources.Select(resource => resource.Kind).ToArray());

        var document = resources[0];
        var schema = document.Definition.Deserialize<SchemaProperties>(JsonSerializerOptions.Web);
        Assert.IsNotNull(schema);
        Assert.IsFalse(string.IsNullOrWhiteSpace(schema.DisplayName));
        var storage = resources[4];
        var materialization = resources[5];
        var space = resources[6];
        var draft = materialization.Definition.GetProperty("draft");
        Assert.AreEqual(document.Metadata.Name, draft.GetProperty("source").GetProperty("reference").GetProperty("name").GetString());
        Assert.AreEqual("PreviewDocuments", draft.GetProperty("entitySet").GetString());
        Assert.AreEqual("id", draft.GetProperty("businessKeySourceName").GetString());
        Assert.AreEqual("create", storage.Definition.GetProperty("envelope").GetProperty("writeModes").EnumerateArray().Single().GetString());
        Assert.AreEqual(storage.Metadata.Name, space.Definition.GetProperty("storage").GetProperty("name").GetString());
        Assert.AreEqual(materialization.Metadata.Name, space.Definition.GetProperty("materialization").GetProperty("name").GetString());
    }
}
