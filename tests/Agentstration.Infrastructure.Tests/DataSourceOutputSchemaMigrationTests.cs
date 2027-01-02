using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Schemas;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Security.Contracts;
using Agentstration.Storage.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using PostgreSqlContext = Agentstration.ResourceManagement.Storage.PostgreSql.ResourceManagementDbContext;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class DataSourceOutputSchemaMigrationTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new { type = "object" });

    public TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(false, DisplayName = "Data Source Schema migration on SQLite")]
    [DataRow(true, DisplayName = "Data Source Schema migration on PostgreSQL")]
    public async Task ReopensOnlyTheExactApprovedDataSourceOutputSchemaWriteAfterLostAcknowledgement(bool postgres)
    {
        var root = Directory.CreateTempSubdirectory("data-source-schema-migration-");
        try
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
            await VerifyMigrationAsync(connection!, postgres, TestContext.CancellationToken);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task VerifyMigrationAsync(string connection, bool postgres, CancellationToken token)
    {
        var clock = new FakeTimeProvider();
        var operationContext = new CurrentRequestContext();
        var operation = new DatasetOperationFixture(new MemoryResourceStore(operationContext), operationContext, Owner, clock);
        var application = Guid.NewGuid();
        var name = application.ToString("N");
        DataSourceOutputSchemaMigrationProof proof;
        StoredResource<DataSourceResource> before;
        await using (var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres, clock))
        {
            if (postgres)
            {
                await using var db = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync(token);
                await db.Database.MigrateAsync(token);
            }
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            var context = host.GetRequiredService<CurrentRequestContext>();
            using var system = context.PushSystem();
            var middleware = new NativeFamily(host, clock, operation);
            var old = await middleware.PublishAsync($"old-{name}", null, token);
            var next = await middleware.PublishAsync($"new-{name}", application, token);
            var pending = await middleware.CreateSourceAsync($"source-{name}", old, token);
            var address = new ScopedResourceAddress(Owner, pending.Value.Namespace, pending.Value.Kind, pending.Value.Name);
            proof = new(application, "sha256:" + new string('a', 64), address,
                pending.Value.Uid, pending.Value.Generation, pending.ETag, old, next);
            Assert.IsNull(await middleware.Service.FindOutputSchemaMigrationAsync(proof, token));

            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
                middleware.Service.ApplyOutputSchemaMigrationAsync(proof with { ConsumerETag = "stale" }, token));
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
                middleware.Service.ApplyOutputSchemaMigrationAsync(proof with { Successor = next with { ETag = "stale" } }, token));
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
                middleware.Service.ApplyOutputSchemaMigrationAsync(proof with { ApplicationId = Guid.NewGuid() }, token));
            Assert.AreEqual(pending.ETag, (await store.GetExactAsync<DataSourceResource>(address, token))?.ETag);

            var racing = new NativeFamily(host, clock, operation, duringValidation: async ct =>
            {
                await store.PutExactAsync(Owner, pending.Value with
                { Definition = pending.Value.Definition with { DisplayName = "Concurrent editorial change" } }, pending.ETag, false, ct);
            });
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => racing.Service.ApplyOutputSchemaMigrationAsync(proof, token));
            Assert.IsNull(await middleware.Service.FindOutputSchemaMigrationAsync(proof, token));
            before = (await store.GetExactAsync<DataSourceResource>(address, token))!;
            Assert.AreEqual("Concurrent editorial change", before.Value.Definition.DisplayName);
            Assert.AreEqual(old.SchemaUid, before.Value.Definition.Dataset?.OutputSchemaSnapshot?.SchemaUid);

            proof = proof with { ConsumerETag = before.ETag };
            var lost = new NativeFamily(host, clock, operation, loseAcknowledgement: true);
            await Assert.ThrowsExactlyAsync<IOException>(() => lost.Service.ApplyOutputSchemaMigrationAsync(proof, token));
        }

        await using var reopened = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres, clock);
        using var owner = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
        var reopenedStore = reopened.GetRequiredService<IResourceStore>();
        var family = new NativeFamily(reopened, clock, operation);
        var receipt = await family.Service.FindOutputSchemaMigrationAsync(proof, token);
        Assert.IsNotNull(receipt);
        Assert.AreEqual(proof, receipt.Proof);
        Assert.AreEqual(checked(before.Value.Generation + 1), receipt.Generation);
        Assert.AreNotEqual(before.ETag, receipt.ETag);
        Assert.IsNull(await family.Service.FindOutputSchemaMigrationAsync(proof with { ActionKey = "sha256:" + new string('b', 64) }, token));
        Assert.IsNull(await family.Service.FindOutputSchemaMigrationAsync(proof with { ApplicationId = Guid.NewGuid() }, token));
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => family.Service.ApplyOutputSchemaMigrationAsync(proof, token));

        var after = (await reopenedStore.GetExactAsync<DataSourceResource>(proof.Consumer, token))!;
        Assert.AreEqual(receipt.ETag, after.ETag);
        Assert.AreEqual(after.ETag, after.Value.Status.ResourceVersion);
        Assert.AreEqual(proof.ConsumerUid, after.Value.Uid);
        Assert.AreEqual(proof.Successor.SchemaUid, after.Value.Definition.Dataset?.OutputSchemaSnapshot?.SchemaUid);
        Assert.AreEqual(proof.Successor.Binding(), after.Value.Definition.Dataset?.OutputSchemaBinding);
        var priorDataset = before.Value.Definition.Dataset!;
        var currentDataset = after.Value.Definition.Dataset! with
        {
            OutputSchemaBinding = priorDataset.OutputSchemaBinding,
            OutputSchemaSnapshot = priorDataset.OutputSchemaSnapshot
        };
        var preserved = after.Value with
        {
            ETag = before.ETag,
            Generation = before.Value.Generation,
            Status = after.Value.Status with { ResourceVersion = before.Value.Status.ResourceVersion },
            Definition = after.Value.Definition with { Dataset = currentDataset }
        };
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(before.Value), JsonSerializer.SerializeToElement(preserved)));
        Assert.IsFalse(JsonSerializer.SerializeToElement(after.Value).TryGetProperty("$dataSourceOutputSchemaMigration", out _));

        var edited = await family.Service.PutAsync(proof.Consumer.Namespace, proof.Consumer.Name, Owner,
            after.Value.Definition with { DisplayName = "Ordinary edit" }, after.ETag, token);
        Assert.AreEqual(after.Value.Generation, edited.Value.Generation);
        Assert.AreNotEqual(after.ETag, edited.ETag);
        Assert.IsNull(await family.Service.FindOutputSchemaMigrationAsync(proof, token));
        Assert.AreEqual(proof.Successor.SchemaUid, edited.Value.Definition.Dataset?.OutputSchemaSnapshot?.SchemaUid);
    }

    private sealed class NativeFamily
    {
        private readonly SchemaManagementService schemas;
        private readonly IResourceGovernanceContext governance;
        private readonly DatasetOperationFixture operation;

        public NativeFamily(IServiceProvider host, TimeProvider clock, DatasetOperationFixture operation, bool loseAcknowledgement = false,
            Func<CancellationToken, Task>? duringValidation = null)
        {
            var store = host.GetRequiredService<IResourceStore>();
            var context = host.GetRequiredService<CurrentRequestContext>();
            governance = host.GetRequiredService<IResourceGovernanceContext>();
            var hierarchy = host.GetRequiredService<IResourceScopeResolver>();
            var use = new DescendantResourceUseAuthorizer(hierarchy);
            var operations = new ResourceScopeOperationService(context, context, Mock.Of<IAuthorizationService>(),
                Mock.Of<IPlatformAuthorizationService>(), host.GetRequiredService<IIdentityStore>(), hierarchy);
            var audit = new Mock<ISecurityAuditWriter>();
            if (loseAcknowledgement)
                audit.Setup(writer => writer.WriteAsync(It.Is<SecurityAuditWrite>(item => item.Action == SecurityAuditActions.DataSourceUpdated),
                    It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Injected acknowledgement loss after the native commit."));
            var formats = new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()]);
            schemas = new(store, operations, use, formats, audit.Object, clock);
            this.operation = operation;
            var flows = new Mock<IDataSourceAcquisitionCompositionResolver>(MockBehavior.Strict);
            flows.Setup(port => port.ResolveOperationAsync(Owner, It.IsAny<ConnectedServiceDiscoveryFlowReference>(),
                It.IsAny<CancellationToken>())).Returns(async (ResourceScopeRef _, ConnectedServiceDiscoveryFlowReference reference, CancellationToken ct) =>
                {
                    if (duringValidation is not null) await duringValidation(ct);
                    return new ResolvedDataSourceFlowBinding(reference.Flow.Name, ResourceNamespace.Default, reference.Version, false,
                        Schema, Schema, reference.Contract, reference.DefinitionHash);
                });
            var datasets = new DataSourceDatasetCompositionService(operation.Operations, Mock.Of<IStorageResolver>(MockBehavior.Strict), flows.Object,
                schemaBindings: new ManagementSchemaBindingResolver(schemas, use, formats));
            Service = new(store, null!, operation.Access.Object, operations, null!, flows.Object, context, audit.Object, datasets);
        }

        public DataSourceManagementService Service { get; }

        public async Task<DataSourceOutputSchemaPublication> PublishAsync(string name, Guid? application, CancellationToken ct)
        {
            var draft = await schemas.CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SchemaResourceKinds.Schema,
                ScopeRef = Owner,
                Metadata = new() { Name = name },
                Definition = new() { DisplayName = name, Format = SchemaFormatIds.JsonSchema, Content = Schema }
            }, ct);
            const string version = "1.0.0";
            var versionName = SchemaManagementService.VersionResourceName(name, version);
            using var approval = application is { } id ? governance.PushBootstrap(new("profile", "profile", version, id, Owner, "publish"),
                (kind, ns, resourceName, _) => kind == SchemaResourceKinds.SchemaVersion && ns == draft.Value.Namespace && resourceName == versionName,
                (_, _, _, _, _) => { }) : null;
            var publication = await schemas.PublishApprovedAsync(Owner, draft.Value.Namespace, name, version,
                draft.Value.Uid, draft.Value.Generation, draft.ETag, ct);
            return new(new(Owner, draft.Value.Namespace, draft.Value.Kind, name), draft.Value.Uid, draft.Value.Generation,
                publication.Value.Uid, version, publication.ETag, publication.Value.DefinitionHash);
        }

        public Task<StoredResource<DataSourceResource>> CreateSourceAsync(string name, DataSourceOutputSchemaPublication publication, CancellationToken ct) =>
            Service.CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSource,
                ScopeRef = Owner,
                Metadata = new() { Name = name },
                Definition = new()
                {
                    DisplayName = "Dataset",
                    Configuration = Empty,
                    Dataset = new(null, new(), operation.Acquisition)
                    { Lifecycle = new() { AllowDirect = true }, OutputSchemaBinding = publication.Binding() }
                }
            }, ct);
    }
}
