using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.JsonSchemaToEdm;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Secrets;
using Agentstration.Secrets.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
[DoNotParallelize]
public sealed class LifecycleCatalogueApiTests : ModelManagementApiTestBase
{
    private static WebApplicationFactory<Program> factory = null!;

    public TestContext TestContext { get; set; } = null!;

    [ClassInitialize]
    public static void InitializeHost(TestContext _) => factory = Factory();

    [ClassCleanup]
    public static async Task DisposeHostAsync() => await factory.DisposeAsync();

    [TestMethod]
    public async Task PublicationChoicesExcludeUnlistedParentsAndRevisionsWhileHistoryAndExactReadsRetainThem()
    {
        var token = TestContext.CancellationToken;
        var request = await GetBootstrapContextAsync(factory);
        var owner = ResourceScopeRef.Workspace(request.WorkspaceId);
        var ns = ResourceNamespace.Parse("catalogue.fixture");
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var resources = factory.Services.GetRequiredService<IResourceStore>();
        var lifecycle = factory.Services.GetRequiredService<IResourceLifecycleStore>();
        var schemas = factory.Services.GetRequiredService<SchemaManagementService>();
        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);
        const string schemaName = "catalogue-schema";
        const string profileName = "catalogue-profile";
        const string listedVersion = "1.0.0";
        const string unlistedVersion = "2.0.0";
        var schemaProperties = new SchemaProperties
        {
            DisplayName = "Fixture schema",
            Format = SchemaFormatIds.JsonSchema,
            Content = JsonSerializer.SerializeToElement(new { type = "object" })
        };
        Resource schema;
        Resource profile;
        Guid schemaVersionUid;
        Guid profileVersionUid;
        using (scopes.PushSystem())
        {
            schema = (await schemas.CreateAsync(new SchemaResource
            {
                ScopeRef = owner,
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SchemaResourceKinds.Schema,
                Metadata = new() { Name = schemaName, Namespace = ns },
                Definition = schemaProperties
            }, token)).Value;
            await schemas.PublishAsync(owner, ns, schemaName, listedVersion, token);
            var schemaVersion = (await schemas.PublishAsync(owner, ns, schemaName, unlistedVersion, token)).Value;
            schemaVersionUid = schemaVersion.Uid;

            var properties = new DataSourceProfileProperties { DisplayName = "Fixture profile", AcquisitionFlow = new() { Name = "fixture-flow" } };
            profile = (await resources.PutExactAsync(owner, new DataSourceProfileResource
            {
                ScopeRef = owner,
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceProfile,
                Generation = 1,
                Metadata = new() { Name = profileName, Namespace = ns },
                Definition = properties,
                ActiveVersion = unlistedVersion
            }, null, true, token)).Value;
            await SaveRevisionAsync(listedVersion);
            var profileVersion = await SaveRevisionAsync(unlistedVersion);
            profileVersionUid = profileVersion.Uid;
            await UnlistAsync(lifecycle, schemaVersion, token);
            await UnlistAsync(lifecycle, profileVersion, token);

            async Task<DataSourceProfileRevisionResource> SaveRevisionAsync(string version)
            {
                var nameHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{profileName}\0{version}")))[..32];
                return (await resources.CreateImmutableAsync(new DataSourceProfileRevisionResource
                {
                    ScopeRef = owner,
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = DataSourceResourceKinds.DataSourceProfileRevision,
                    Metadata = new() { Name = $"data-source-profile-revision-{nameHash}", Namespace = ns },
                    ProfileUid = profile.Uid,
                    ProfileName = profileName,
                    ProfileGeneration = 1,
                    Version = version,
                    Definition = properties,
                    DefinitionHash = $"definition-{version}",
                    DependencyHash = "dependencies",
                    PublishedAt = DateTimeOffset.UnixEpoch.AddDays(version == listedVersion ? 1 : 2),
                    PublishedBy = request.PrincipalId,
                    AcquisitionFlow = new("fixture-flow", ns, listedVersion, false, null, null, null, "flow") { ScopeRef = owner }
                }, token)).Value;
            }
        }

        var schemaQuery = $"?scopeRef={Uri.EscapeDataString(owner.Value)}&resourceNamespace={ns}";
        var profileQuery = $"?scopeRef={Uri.EscapeDataString(owner.Value)}&namespace={ns}";
        var schemaPath = $"/api/schemas/{schemaName}/versions";
        var profilePath = $"/api/datasourceprofiles/{profileName}/revisions";
        CollectionAssert.AreEquivalent(new[] { listedVersion, unlistedVersion }, await SchemaVersionsAsync(selectable: false));
        CollectionAssert.AreEquivalent(new[] { listedVersion, unlistedVersion }, await ProfileVersionsAsync(selectable: false));
        CollectionAssert.AreEqual(new[] { listedVersion }, await SchemaVersionsAsync(selectable: true));
        CollectionAssert.AreEqual(new[] { listedVersion }, await ProfileVersionsAsync(selectable: true));
        var discovery = await client.GetFromJsonAsync<DataSourceProfileResource[]>("/api/datasourceprofiles", token);
        var discovered = discovery!.Single(item => item.Uid == profile.Uid);
        Assert.AreEqual(listedVersion, discovered.PublishedVersion);
        Assert.IsNull(discovered.ActiveVersion);

        using (scopes.PushSystem())
        {
            await UnlistAsync(lifecycle, schema, token);
            await UnlistAsync(lifecycle, profile, token);
        }
        Assert.IsEmpty(await SchemaVersionsAsync(selectable: true));
        Assert.IsEmpty(await ProfileVersionsAsync(selectable: true));
        Assert.HasCount(2, await SchemaVersionsAsync(selectable: false));
        Assert.HasCount(2, await ProfileVersionsAsync(selectable: false));
        Assert.AreEqual(schemaVersionUid, (await client.GetFromJsonAsync<SchemaVersionResource>($"{schemaPath}/{unlistedVersion}{schemaQuery}", token))!.Uid);
        Assert.AreEqual(profileVersionUid, (await client.GetFromJsonAsync<DataSourceProfileRevisionResource>($"{profilePath}/{unlistedVersion}{profileQuery}", token))!.Uid);

        async Task<string[]> SchemaVersionsAsync(bool selectable) =>
            (await client.GetFromJsonAsync<ValueResponse<SchemaVersionResource>>(schemaPath + schemaQuery + (selectable ? "&selectable=true" : ""), token))!
                .Value.Select(value => value.Version).ToArray();

        async Task<string[]> ProfileVersionsAsync(bool selectable) =>
            (await client.GetFromJsonAsync<DataSourceProfileRevisionResource[]>(profilePath + profileQuery + (selectable ? "&selectable=true" : ""), token))!
                .Select(value => value.Version).ToArray();
    }

    [TestMethod]
    public async Task DefinitionListsApplyLifecycleBeforeTakingPagesAndExactReadsRetainUnlistedValues()
    {
        var token = TestContext.CancellationToken;
        var request = await GetBootstrapContextAsync(factory);
        var owner = ResourceScopeRef.Workspace(request.WorkspaceId);
        var ns = ResourceNamespace.Parse("aa.catalogue");
        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var resources = factory.Services.GetRequiredService<IResourceStore>();
        var lifecycle = factory.Services.GetRequiredService<IResourceLifecycleStore>();

        await VerifyPagesAsync("/api/knowledge", KnowledgeKinds.Knowledge, name => new KnowledgeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Knowledge,
            Definition = new(name, [])
        });
        await VerifyPagesAsync("/api/knowledge-bindings", KnowledgeKinds.Binding, name => new KnowledgeBindingResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Binding,
            Definition = new(new(new(owner, ns, KnowledgeKinds.Version, "fixture"), Guid.NewGuid(), "fixture"),
                new(StoreVisibility.Private, StoreLifetime.Durable, InitiatorIsolationMode.None), [])
        });
        await VerifyPagesAsync("/api/projections", ProjectionKinds.Projection, name => new ProjectionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ProjectionKinds.Projection,
            Definition = new() { DisplayName = name }
        }, namespaceParameter: "namespace");
        var model = new SchemaBindingSnapshot("/target", "csdl-json", null, JsonSerializer.SerializeToElement(new { }), "fixture");
        var publication = new DataMaterializationVersion("1.0.0", "fixture", model, model, null!,
            new("", "Records", [], new("Id", KeySupplyKind.GeneratedGuid, null)), "1", "fixture", "1",
            null!, [], DateTimeOffset.UnixEpoch, "fixture");
        await VerifyPagesAsync("/api/data-materializations", DataMaterializationKinds.DataMaterialization, name => new DataMaterializationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataMaterializationKinds.DataMaterialization,
            DisplayName = name,
            Versions = [publication]
        });

        async Task VerifyPagesAsync<T>(string list, string kind, Func<string, T> shape, string namespaceParameter = "resourceNamespace") where T : Resource
        {
            T hidden;
            using (scopes.PushSystem())
            {
                hidden = await SeedAsync("catalogue-0-hidden");
                await SeedAsync("catalogue-1-visible");
                await SeedAsync("catalogue-2-visible");
                await UnlistAsync(lifecycle, hidden, token);
            }
            var first = await client.GetFromJsonAsync<PagedResponse<T>>($"{list}?skip=0&take=1", token);
            Assert.AreEqual("catalogue-1-visible", first!.Value.Single().Name, kind);
            Assert.IsNotNull(first.NextLink, kind);
            var second = await client.GetFromJsonAsync<PagedResponse<T>>(first.NextLink, token);
            Assert.AreEqual("catalogue-2-visible", second!.Value.Single().Name, kind);
            Assert.IsNull(second.NextLink, kind);
            var exact = await client.GetFromJsonAsync<T>($"{list}/{hidden.Name}?scopeRef={Uri.EscapeDataString(owner.Value)}&{namespaceParameter}={ns}", token);
            Assert.AreEqual(hidden.Uid, exact!.Uid, kind);

            async Task<T> SeedAsync(string name) => (await resources.PutExactAsync(owner, shape(name) with
            {
                ScopeRef = owner,
                Generation = 1,
                Metadata = new() { Name = name, Namespace = ns }
            }, null, true, token)).Value;
        }
    }

    [TestMethod]
    public async Task SecretVaultAndDataSourceCataloguesFilterBothScopedChoicesAndOrdinaryLists()
    {
        var token = TestContext.CancellationToken;
        var request = await GetBootstrapContextAsync(factory);
        var owner = ResourceScopeRef.Workspace(request.WorkspaceId);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var resources = factory.Services.GetRequiredService<IResourceStore>();
        var lifecycle = factory.Services.GetRequiredService<IResourceLifecycleStore>();
        var vaultShape = new VaultResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Vault,
            Definition = new() { DisplayName = "Fixture vault", ProviderType = "fixture-unavailable" }
        };
        var secretShape = new SecretResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Secret,
            Definition = new() { DisplayName = "Fixture secret", Vault = new("hidden-vault", owner), Key = "fixture-key" }
        };
        var sourceShape = new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            Definition = new() { DisplayName = "Fixture source" }
        };
        VaultResource hiddenVault, listedVault;
        SecretResource hiddenSecret, listedSecret;
        DataSourceResource hiddenSource, listedSource;
        using (scopes.PushSystem())
        {
            hiddenVault = await SaveAsync(vaultShape, "hidden-vault");
            listedVault = await SaveAsync(vaultShape, "listed-vault");
            hiddenSecret = await SaveAsync(secretShape, "hidden-secret");
            listedSecret = await SaveAsync(secretShape, "listed-secret");
            hiddenSource = await SaveAsync(sourceShape, "hidden-source");
            listedSource = await SaveAsync(sourceShape, "listed-source");
            foreach (var hidden in new Resource[] { hiddenVault, hiddenSecret, hiddenSource })
                await UnlistAsync(lifecycle, hidden, token);
        }

        var scope = Uri.EscapeDataString(owner.Value);
        foreach (var query in new[] { "", $"?consumerScopeRef={scope}" })
        {
            var vaults = await client.GetFromJsonAsync<VaultResponse[]>("/api/vaults" + query, token);
            AssertVisible(vaults!.Select(value => value.Resource), listedVault, hiddenVault);
            var secrets = await client.GetFromJsonAsync<SecretResponse[]>("/api/secrets" + query, token);
            AssertVisible(secrets!.Select(value => value.Resource), listedSecret, hiddenSecret);
        }
        var sources = await client.GetFromJsonAsync<DataSourceResource[]>("/api/datasources", token);
        AssertVisible(sources!, listedSource, hiddenSource);

        var exactVault = await client.GetFromJsonAsync<VaultResponse>($"/api/vaults/{hiddenVault.Name}?scopeRef={scope}", token);
        var exactSecret = await client.GetFromJsonAsync<SecretResponse>($"/api/secrets/{hiddenSecret.Name}?scopeRef={scope}", token);
        var exactSource = await client.GetFromJsonAsync<DataSourceResource>($"/api/datasources/{hiddenSource.Name}?scopeRef={scope}", token);
        Assert.AreEqual(hiddenVault.Uid, exactVault!.Resource.Uid);
        Assert.AreEqual(hiddenSecret.Uid, exactSecret!.Resource.Uid);
        Assert.AreEqual(hiddenSource.Uid, exactSource!.Uid);

        async Task<T> SaveAsync<T>(T shape, string name) where T : Resource =>
            (await resources.PutExactAsync(owner, shape with
            {
                ScopeRef = owner,
                Generation = 1,
                Metadata = new() { Name = name }
            }, null, true, token)).Value;

        static void AssertVisible(IEnumerable<Resource> candidates, Resource listed, Resource hidden)
        {
            var ids = candidates.Select(value => value.Uid).ToHashSet();
            Assert.Contains(listed.Uid, ids);
            Assert.DoesNotContain(hidden.Uid, ids);
        }
    }

    private static Task UnlistAsync(IResourceLifecycleStore lifecycle, Resource resource, CancellationToken token) => lifecycle.PutAsync(
        new(new(resource.Uid, new(resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Name)), IsListed: false), null, token);
}
