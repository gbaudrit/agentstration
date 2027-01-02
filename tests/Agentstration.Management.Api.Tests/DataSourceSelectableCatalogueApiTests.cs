using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class DataSourceSelectableCatalogueApiTests : ModelManagementApiTestBase
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task QueryAndAcquisitionTargetChoicesUnlistExactIdentitiesWhileRetainingHistoryAndAdministration()
    {
        var token = TestContext.CancellationToken;
        await using var factory = Factory();
        var request = await GetBootstrapContextAsync(factory);
        var owner = ResourceScopeRef.Workspace(request.WorkspaceId);
        var ns = ResourceNamespace.Parse("catalogue.fixture");
        var lifecycle = factory.Services.GetRequiredService<IResourceLifecycleStore>();
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var store = factory.Services.GetRequiredService<IResourceStore>();
        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);
        const string profileName = "historic-profile";
        const string sourceName = "catalogue-source";
        const string queryName = "catalogue-query";
        const string listedVersion = "1.0.0";
        const string unlistedVersion = "2.0.0";
        DataSourceResource source;
        DataSourceQueryResource query;
        DataSourceAcquisitionTargetResource listedTarget, hiddenTarget;
        DataSourceQueryVersionResource listedPublication, hiddenPublication;
        using (scopes.PushSystem())
        {
            var profileDefinition = new DataSourceProfileProperties { DisplayName = "Catalogue fixture", AcquisitionFlow = new() { Name = "fixture-flow" } };
            var profile = (await store.PutExactAsync(owner, new DataSourceProfileResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceProfile,
                ScopeRef = owner,
                Generation = 1,
                Metadata = new() { Name = profileName, Namespace = ns },
                Definition = profileDefinition,
                ActiveVersion = listedVersion
            }, null, true, token)).Value;
            var flow = new ResolvedDataSourceFlowBinding("fixture-flow", ns, listedVersion, false, null, null, null, "flow") { ScopeRef = owner };
            var profileKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{profileName}\0{listedVersion}")))[..32];
            await store.CreateImmutableAsync(new DataSourceProfileRevisionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceProfileRevision,
                ScopeRef = owner,
                Metadata = new() { Name = $"data-source-profile-revision-{profileKey}", Namespace = ns },
                ProfileUid = profile.Uid,
                ProfileName = profileName,
                ProfileGeneration = 1,
                Version = listedVersion,
                DefinitionHash = "profile-contract",
                DependencyHash = "dependencies",
                PublishedAt = DateTimeOffset.UnixEpoch,
                PublishedBy = request.PrincipalId,
                Definition = profileDefinition,
                AcquisitionFlow = flow
            }, token);
            source = (await store.PutExactAsync(owner, new DataSourceResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSource,
                ScopeRef = owner,
                Generation = 1,
                Metadata = new() { Name = sourceName, Namespace = ns },
                Definition = new() { DisplayName = "Fixture source", Profile = new(profileName, owner, ns) }
            }, null, true, token)).Value;
            var resolved = new ResolvedDataSourceProfile
            {
                Name = profileName,
                Namespace = ns,
                ScopeRef = owner,
                Uid = profile.Uid,
                Generation = 1,
                Version = listedVersion,
                DefinitionHash = "profile-contract",
                DependencyHash = "dependencies",
                Definition = profileDefinition,
                AcquisitionFlow = flow,
                ToolBindings = []
            };
            listedTarget = await SaveTargetAsync("listed-target");
            hiddenTarget = await SaveTargetAsync("hidden-target");
            var queryDefinition = new DataSourceQueryProperties
            {
                DisplayName = "Fixture query",
                Query = JsonSerializer.SerializeToElement(new { }),
                Selection = new() { Source = new(sourceName, owner, ns), SourceUid = source.Uid, AcquisitionScope = owner, Contract = new(new("fixture", "1", "fixture", "model")) }
            };
            query = (await store.PutExactAsync(owner, new DataSourceQueryResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceQuery,
                ScopeRef = owner,
                Generation = 1,
                Metadata = new() { Name = queryName, Namespace = ns },
                Definition = queryDefinition
            }, null, true, token)).Value;
            listedPublication = await SaveQueryVersionAsync(listedVersion);
            hiddenPublication = await SaveQueryVersionAsync(unlistedVersion);
            await UnlistAsync(hiddenTarget);
            await UnlistAsync(hiddenPublication);

            async Task<DataSourceAcquisitionTargetResource> SaveTargetAsync(string name) => (await store.PutExactAsync(owner, new DataSourceAcquisitionTargetResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceAcquisitionTarget,
                ScopeRef = owner,
                Generation = 1,
                Metadata = new() { Name = name, Namespace = ns },
                DisplayName = name,
                DataSourceScopeRef = owner,
                DataSourceName = sourceName,
                DataSourceUid = source.Uid,
                DataSourceNamespace = ns,
                DataSourceGeneration = 1,
                Profile = resolved,
                DiscoveryId = "fixture-discovery",
                DiscoveryUid = Guid.NewGuid(),
                ChoiceId = name,
                ChoiceDisplayName = name,
                PromotedAt = DateTimeOffset.UnixEpoch,
                PromotedBy = request.PrincipalId
            }, null, true, token)).Value;

            async Task<DataSourceQueryVersionResource> SaveQueryVersionAsync(string version) => (await store.CreateImmutableAsync(new DataSourceQueryVersionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceQueryVersion,
                ScopeRef = owner,
                Metadata = new() { Name = $"query-{version}", Namespace = ns },
                QueryUid = query.Uid,
                QueryName = queryName,
                QueryGeneration = 1,
                Version = version,
                Definition = queryDefinition,
                DefinitionDigest = "definition",
                ContractDigest = "contract",
                PublishedAt = DateTimeOffset.UnixEpoch.AddDays(version == listedVersion ? 1 : 2)
            }, token)).Value;
        }

        var queryParameters = $"?scopeRef={Uri.EscapeDataString(owner.Value)}&namespace={ns}";
        var versions = $"/api/datasourcequeries/{queryName}/versions" + queryParameters;
        var targets = $"/api/datasources/{sourceName}/acquisition-targets" + queryParameters;
        var selectableVersions = await client.GetFromJsonAsync<DataSourceQueryVersionResource[]>(versions + "&selectable=true", token);
        var explicitChoice = selectableVersions!.Single();
        Assert.AreEqual(listedPublication.Uid, explicitChoice.Uid);
        Assert.AreEqual(listedVersion, explicitChoice.Version);
        var selectableTargets = await client.GetFromJsonAsync<DataSourceAcquisitionTargetView[]>(targets + "&selectable=true", token);
        Assert.AreEqual(listedTarget.Uid, selectableTargets!.Single().Target.Uid);

        using (scopes.PushSystem())
        {
            await UnlistAsync(query);
            await UnlistAsync(source);
        }
        Assert.IsEmpty((await client.GetFromJsonAsync<DataSourceQueryVersionResource[]>(versions + "&selectable=true", token))!);
        Assert.IsEmpty((await client.GetFromJsonAsync<DataSourceAcquisitionTargetView[]>(targets + "&selectable=true", token))!);
        var historical = await client.GetFromJsonAsync<DataSourceQueryVersionResource[]>(versions, token);
        CollectionAssert.AreEqual(new[] { hiddenPublication.Uid, listedPublication.Uid }, historical!.Select(item => item.Uid).ToArray());
        var administration = await client.GetFromJsonAsync<DataSourceAcquisitionTargetView[]>(targets, token);
        CollectionAssert.AreEquivalent(new[] { hiddenTarget.Uid, listedTarget.Uid }, administration!.Select(item => item.Target.Uid).ToArray());
        Assert.AreEqual(query.Uid, (await client.GetFromJsonAsync<DataSourceQueryResource>($"/api/datasourcequeries/{queryName}" + queryParameters, token))!.Uid);

        Task UnlistAsync(Resource resource) => lifecycle.PutAsync(new(new(resource.Uid,
            new(owner, resource.Namespace, resource.Kind, resource.Name)), IsListed: false), null, token);
    }
}
