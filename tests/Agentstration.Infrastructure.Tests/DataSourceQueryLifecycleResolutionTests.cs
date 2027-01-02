using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class DataSourceQueryLifecycleResolutionTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task SQLiteLatestSelectsOnlyListedCompatiblePublicationsWhileExactPinsKeepResolving()
    {
        var root = Directory.CreateTempSubdirectory("data-source-query-lifecycle-");
        var token = TestContext.CancellationToken;
        var clock = TimeProvider.System;
        try
        {
            var connection = $"Data Source={Path.Combine(root.FullName, "catalogue.db")};Pooling=False";
            await using var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock);
            var resources = host.GetRequiredService<IResourceStore>();
            await resources.InitializeAsync(token);
            var lifecycle = host.GetRequiredService<IResourceLifecycleStore>();
            var context = host.GetRequiredService<CurrentRequestContext>();
            var identities = host.GetRequiredService<IIdentityStore>();
            var tenant = new Tenant(Guid.NewGuid(), "query-tenant", "Query tenant", TenantStatus.Active, clock.GetUtcNow());
            var workspace = new Workspace(Guid.NewGuid(), tenant.Id, "query-workspace", "Query workspace", WorkspaceStatus.Active, clock.GetUtcNow());
            var owner = ResourceScopeRef.Workspace(workspace.Id);
            var ns = ResourceNamespace.Parse("catalogue.fixture");
            const string name = "catalogue-query";
            var definition = new DataSourceQueryProperties
            {
                DisplayName = "Fixture query",
                Query = JsonSerializer.SerializeToElement(new { }),
                Selection = new() { Source = new("source", owner, ns), SourceUid = Guid.NewGuid(), AcquisitionScope = owner, Contract = new(new("fixture", "1", "fixture", "model")) }
            };
            var service = new DataSourceQueryService(resources, null!, null!, null!, context, context,
                Mock.Of<IAuthorizationService>(), null!, clock, null!, null!, lifecycle: lifecycle);
            StoredResource<DataSourceQueryResource> query;
            DataSourceQueryVersionResource compatible, unlisted, newer;
            using (context.PushSystem())
            {
                await identities.AddTenantAsync(tenant, token);
                await identities.AddWorkspaceAsync(workspace, token);
                query = await resources.PutExactAsync(owner, new DataSourceQueryResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = DataSourceResourceKinds.DataSourceQuery,
                    ScopeRef = owner,
                    Generation = 1,
                    Metadata = new() { Name = name, Namespace = ns },
                    Definition = definition
                }, null, true, token);
                compatible = await PublishFixtureAsync("1.0.0", definition, 1);
                unlisted = await PublishFixtureAsync("2.0.0", definition, 2);
                newer = await PublishFixtureAsync("3.0.0", definition with { Query = JsonSerializer.SerializeToElement(new { view = "new" }) }, 3);
                await UnlistAsync(unlisted);
            }

            using var request = context.Push(new RequestContext(Guid.NewGuid(), tenant.Id, workspace.Id));
            var reference = new DataSourceQueryReference { Query = new(name, owner, ns), QueryUid = query.Value.Uid };
            Assert.AreEqual(newer.Uid, (await service.ResolveAsync(reference, token)).Uid);
            Assert.AreEqual(compatible.Uid, (await service.ResolveAsync(reference, compatible.ContractDigest, token)).Uid);
            var exact = reference with { Version = unlisted.Version };
            Assert.AreEqual(unlisted.Uid, (await service.ResolveAsync(exact, token)).Uid);

            using (context.PushSystem()) await UnlistAsync(query.Value);
            var unavailable = await Assert.ThrowsAsync<DataSourceValidationException>(() => service.ResolveAsync(reference, token));
            Assert.AreEqual("data_source_query_version_unavailable", unavailable.Code);
            Assert.AreEqual(unlisted.Uid, (await service.ResolveAsync(exact, token)).Uid);

            async Task<DataSourceQueryVersionResource> PublishFixtureAsync(string version, DataSourceQueryProperties properties, int day) =>
                (await resources.CreateImmutableAsync(new DataSourceQueryVersionResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = DataSourceResourceKinds.DataSourceQueryVersion,
                    ScopeRef = owner,
                    Metadata = new() { Name = DataSourceSnapshotPolicy.VersionName(name, version), Namespace = ns },
                    QueryUid = query.Value.Uid,
                    QueryName = name,
                    QueryGeneration = 1,
                    Version = version,
                    Definition = properties,
                    DefinitionDigest = DataSourceQueryService.Digest(properties),
                    ContractDigest = DataSourceQueryService.Contract(properties),
                    PublishedAt = DateTimeOffset.UnixEpoch.AddDays(day)
                }, token)).Value;

            Task UnlistAsync(Resource value) => lifecycle.PutAsync(new(new(value.Uid, new(owner, ns, value.Kind, value.Name)), IsListed: false), null, token);
        }
        finally { root.Delete(recursive: true); }
    }
}
