using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Infrastructure.Schemas;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Security.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class BootstrapUnlistTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ApprovedSchemaMigrationUpdatesExactlyOnceBeforeRetirement(bool loseMigrationReceipt, bool unlistSuccessor)
    {
        using var root = new TestDatabase { IncludeDataSourceGraph = true, ApplyDataSourceMigration = true };
        string applicationId;
        string fingerprint;
        BootstrapSchemaMigrationRequest migration;
        ResourceLifecycleTarget predecessor;
        StoredResource<DataSourceResource> updated;
        StoredResource<DataSourceQueryVersionResource> query;
        await using (var host = root.Open())
        {
            var fixture = await SeedApprovedSchemaMigrationAsync(root, host);
            (predecessor, migration, query) = (fixture.Predecessor, fixture.Migration, fixture.Query);
            var worker = root.CreateWorker(host, nativeGraph: true, replacement: true, loseMigrationReceipt: loseMigrationReceipt);
            var selection = await SchemaMigrationSelectionAsync(root, predecessor, migration);
            var plan = (await worker.PreviewAsync(selection, root.Actor, default)).DeclarativePlan!;
            Assert.IsTrue(plan.CanApprove, $"{plan.Actions.Last().Unlist?.SchemaMigration?.Status}: {string.Join(", ", plan.Issues.Select(issue => issue.Code))}");
            CollectionAssert.AreEqual(new[] { BootstrapDeclarativeActionKind.Create, BootstrapDeclarativeActionKind.Create,
                BootstrapDeclarativeActionKind.Update, BootstrapDeclarativeActionKind.Unlist }, plan.Actions.Select(action => action.Kind).ToArray());
            Assert.AreEqual(plan.Actions[1].Id, plan.Actions[2].DependsOn.Single());
            Assert.AreEqual(plan.Actions[2].Id, plan.Actions[3].DependsOn.Single());
            Assert.IsNotNull(plan.Actions[2].SchemaMigration);
            var otherPlan = Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativePlanBuilder.Build(root.Actor,
                new(BootstrapDeclarativeSelectionMode.Explicit, 4), plan.Target, null, [], [plan.Actions[2]], [], default));
            Assert.AreEqual("bootstrap_replacement_selection_invalid", otherPlan.Message);
            var overBudget = await worker.PreviewAsync(selection with
            { DeclarativePlanOptions = selection.DeclarativePlanOptions! with { MaximumEffects = 3 } }, root.Actor, default);
            Assert.IsFalse(overBudget.DeclarativePlan!.CanApprove);
            Assert.IsTrue(overBudget.DeclarativePlan.Issues.Any(issue => issue.Code == "bootstrap_plan_effect_budget_exceeded"));

            fingerprint = plan.Fingerprint;
            applicationId = (await worker.StartAsync(ReplacementRequest(selection, fingerprint), root.Actor, default)).Name;
            for (var index = 0; index < 3; index++) Assert.IsTrue(await worker.ProcessNextAsync(default));
            Assert.IsTrue(await IsListedAsync(host, predecessor));
            updated = await ReadMigrationSourceAsync(host, migration.Consumer.Address);
            Assert.AreEqual("3.0.0", updated.Value.Definition.Dataset?.OutputSchemaSnapshot?.Source?.Version);
            Assert.AreEqual(fixture.Source.Value.Generation + 1, updated.Value.Generation);
            Assert.AreNotEqual(fixture.Source.ETag, updated.ETag);
            var update = (await ReadExecutionAsync(worker, applicationId, root.Actor)).Steps[2];
            Assert.AreEqual(loseMigrationReceipt ? BootstrapDeclarativeStepState.Uncertain : BootstrapDeclarativeStepState.Committed, update.State);

            if (!loseMigrationReceipt)
            {
                Assert.IsTrue(await worker.ProcessNextAsync(default));
                Assert.IsFalse(await IsListedAsync(host, predecessor));
                Assert.AreEqual(updated.ETag, update.Receipt?.Revision?.ETag);
                Assert.AreEqual(1, root.MigrationWrites);
                return;
            }
        }

        await using var reopened = root.Open();
        var resumed = root.CreateWorker(reopened, nativeGraph: true, replacement: true);
        if (unlistSuccessor)
        {
            var publication = (await ReadExecutionAsync(resumed, applicationId, root.Actor)).Steps[1].Receipt!;
            using var owner = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
            var target = new ResourceLifecycleTarget(publication.Revision!.Uid, publication.Address!.Value, publication.Revision.Version);
            await reopened.GetRequiredService<IResourceLifecycleStore>().PutAsync(new(target, IsListed: false), null, default);
        }
        Assert.IsNotNull(await resumed.ResumeDeclarativeAsync(applicationId, new(fingerprint), root.Actor, default));
        Assert.IsTrue(await resumed.ProcessNextAsync(default));
        var afterResume = await ReadExecutionAsync(resumed, applicationId, root.Actor);
        var recovered = afterResume.Steps[2];
        if (unlistSuccessor)
        {
            Assert.AreEqual(BootstrapDeclarativeStepState.Uncertain, recovered.State);
            Assert.IsNull(recovered.Receipt);
            Assert.AreEqual(1, recovered.Attempts);
            Assert.AreEqual(BootstrapDeclarativeStepState.Pending, afterResume.Steps[3].State);
            Assert.IsTrue(await IsListedAsync(reopened, predecessor));
            Assert.AreEqual(updated.ETag, (await ReadMigrationSourceAsync(reopened, migration.Consumer.Address)).ETag);
            Assert.AreEqual(1, root.MigrationWrites);
            Assert.AreEqual(0, root.Writes);
            return;
        }
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, recovered.State);
        Assert.AreEqual(1, recovered.Attempts);
        Assert.AreEqual(updated.ETag, recovered.Receipt?.Revision?.ETag);
        Assert.IsTrue(await IsListedAsync(reopened, predecessor));
        Assert.IsTrue(await resumed.ProcessNextAsync(default));
        Assert.IsFalse(await IsListedAsync(reopened, predecessor));
        Assert.AreEqual(1, root.MigrationWrites);
        Assert.AreEqual(1, root.Writes);
        using var system = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
        var store = reopened.GetRequiredService<IResourceStore>();
        var retained = await store.GetExactAsync<DataSourceQueryVersionResource>(new(query.Value.ScopeRef!.Value,
            query.Value.Namespace, query.Value.Kind, query.Value.Name), default);
        Assert.AreEqual(query.ETag, retained?.ETag);
        Assert.AreEqual(predecessor.Uid, retained?.Value.Definition.Selection.Contract?.SchemaUid);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task SchemaMigrationWithGraphDriftStopsBeforeTheNextEffect(int committedEffects)
    {
        using var root = new TestDatabase { IncludeDataSourceGraph = true, ApplyDataSourceMigration = true };
        await using var host = root.Open();
        var fixture = await SeedApprovedSchemaMigrationAsync(root, host);
        var worker = root.CreateWorker(host, nativeGraph: true, replacement: true);
        var selection = await SchemaMigrationSelectionAsync(root, fixture.Predecessor, fixture.Migration);
        var preview = await worker.PreviewAsync(selection, root.Actor, default);
        var application = await worker.StartAsync(ReplacementRequest(selection, preview.Digest), root.Actor, default);
        for (var index = 0; index < committedEffects; index++) Assert.IsTrue(await worker.ProcessNextAsync(default));

        // Add a new observer of the Data Source without introducing a fresh pin to the predecessor.
        using (host.GetRequiredService<CurrentRequestContext>().PushSystem())
            await host.GetRequiredService<IResourceStore>().CreateImmutableAsync(fixture.Query.Value with
            {
                Uid = Guid.Empty,
                Metadata = new() { Name = "unplanned-observer" },
                QueryUid = Guid.NewGuid(),
                QueryName = "unplanned-observer",
                Definition = fixture.Query.Value.Definition with
                {
                    Selection = fixture.Query.Value.Definition.Selection with
                    { Contract = fixture.Query.Value.Definition.Selection.Contract with { SchemaUid = null, SchemaReference = null } }
                }
            }, default);

        Assert.IsTrue(await worker.ProcessNextAsync(default));
        var stopped = await ReadExecutionAsync(worker, application.Name, root.Actor);
        Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, stopped.Steps[committedEffects].State);
        Assert.AreEqual(0, root.Writes);
        Assert.AreEqual(committedEffects >= 1 ? 1 : 0, root.SchemaCreates);
        Assert.AreEqual(committedEffects >= 2 ? 1 : 0, root.SchemaPublications);
        Assert.AreEqual(committedEffects >= 3 ? 1 : 0, root.MigrationWrites);
        Assert.IsTrue(await IsListedAsync(host, fixture.Predecessor));
    }

    private static async Task<(ResourceLifecycleTarget Predecessor, BootstrapSchemaMigrationRequest Migration,
        StoredResource<DataSourceResource> Source, StoredResource<DataSourceQueryVersionResource> Query)>
        SeedApprovedSchemaMigrationAsync(TestDatabase root, ServiceProvider host)
    {
        var (schemas, schema, publication, _) = await root.SeedSchemaVersionsAsync(host);
        var (source, query) = await SeedSchemaMigrationConsumersAsync(host, schemas, publication.Value, false, root.MigrationOperation);
        var owner = publication.Value.ScopeRef!.Value;
        return (new(schema.Value.Uid, new(owner, schema.Value.Namespace, schema.Value.Kind, schema.Value.Name)),
            new(SchemaPublicationTarget(publication.Value), new(source.Value.Uid, new(owner, source.Value.Namespace, source.Value.Kind, source.Value.Name)))
            { ApplyRebind = true }, source, query);
    }

    private static async Task<BootstrapProfileSelection> SchemaMigrationSelectionAsync(TestDatabase root, ResourceLifecycleTarget predecessor,
        BootstrapSchemaMigrationRequest migration)
    {
        var selection = await root.ReplacementAsync(predecessor, successorPublicationVersion: "3.0.0");
        return selection with
        {
            DeclarativePlanOptions = selection.DeclarativePlanOptions! with
            { MaximumEffects = 4, Replace = selection.DeclarativePlanOptions!.Replace! with { SchemaMigration = migration } }
        };
    }

    private static async Task<StoredResource<DataSourceResource>> ReadMigrationSourceAsync(IServiceProvider host, ScopedResourceAddress address)
    {
        using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
        return (await host.GetRequiredService<IResourceStore>().GetExactAsync<DataSourceResource>(address, default))!;
    }

    private sealed partial class TestDatabase
    {
        private readonly CurrentRequestContext migrationOperationScope = new();
        private DatasetOperationFixture? migrationOperation;
        public bool ApplyDataSourceMigration { get; init; }
        public int MigrationWrites { get; private set; }
        public DatasetOperationFixture MigrationOperation => migrationOperation ??= new(new MemoryResourceStore(migrationOperationScope),
            migrationOperationScope, ResourceScopeRef.Instance, Clock);

        private DataSourceManagementService CreateMigrationDataSourceService(IServiceProvider host, SchemaManagementService schemas,
            IResourceScopeOperations operations, bool loseMigrationReceipt)
        {
            var audit = new Mock<ISecurityAuditWriter>();
            audit.Setup(value => value.WriteAsync(It.Is<SecurityAuditWrite>(item => item.Action == SecurityAuditActions.DataSourceUpdated),
                It.IsAny<CancellationToken>())).Returns(() =>
                {
                    MigrationWrites++;
                    return loseMigrationReceipt ? Task.FromException(new IOException("Injected loss of acknowledgement after the Data Source write."))
                        : Task.CompletedTask;
                });
            var useAuthority = new DescendantResourceUseAuthorizer(host.GetRequiredService<IResourceScopeResolver>());
            var formats = new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()]);
            var flows = new Mock<IDataSourceAcquisitionCompositionResolver>(MockBehavior.Strict);
            var schema = JsonSerializer.SerializeToElement(new { type = "object" });
            flows.Setup(port => port.ResolveOperationAsync(ResourceScopeRef.Instance, It.IsAny<ConnectedServiceDiscoveryFlowReference>(),
                It.IsAny<CancellationToken>())).ReturnsAsync((ResourceScopeRef _, ConnectedServiceDiscoveryFlowReference reference, CancellationToken _) =>
                    new ResolvedDataSourceFlowBinding(reference.Flow.Name, ResourceNamespace.Default, reference.Version, false,
                        schema, schema, reference.Contract, reference.DefinitionHash));
            var datasets = new DataSourceDatasetCompositionService(MigrationOperation.Operations, Mock.Of<IStorageResolver>(MockBehavior.Strict), flows.Object,
                schemaBindings: new ManagementSchemaBindingResolver(schemas, useAuthority, formats));
            return new(host.GetRequiredService<IResourceStore>(), null!, MigrationOperation.Access.Object, operations, null!, flows.Object,
                host.GetRequiredService<CurrentRequestContext>(), audit.Object, datasets);
        }
    }
}
