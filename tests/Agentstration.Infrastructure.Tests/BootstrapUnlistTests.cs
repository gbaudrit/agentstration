using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.SystemGraph;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Security.Contracts;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed partial class BootstrapUnlistTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ApprovedUnlistConfirmsItsWriteOrObservesExactConvergenceWithoutRepeatingIt(bool loseReceipt, bool lifecycleDrift)
    {
        using var root = new TestDatabase();
        string applicationId;
        string fingerprint;
        string nativeETag;
        ResourceLifecycleTarget target;
        await using (var host = root.Open())
        {
            (target, nativeETag) = await SeedAsync(host);
            var service = root.CreateWorker(host, loseReceipt, nativeGraph: true);
            var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1) { Unlist = new(target) };
            var preview = await service.PreviewAsync(new([]) { DeclarativePlanOptions = options }, root.Actor, default);
            var action = preview.DeclarativePlan!.Actions.Single();
            Assert.AreEqual(BootstrapDeclarativeActionKind.Unlist, action.Kind);
            Assert.AreEqual(nativeETag, action.ExpectedRevision?.ETag);
            Assert.IsFalse(action.Unlist!.Impact.GloballyComplete);
            Assert.AreEqual("historical-publication", action.Unlist.Impact.Paths.Single().Assessment);
            Assert.IsNull(await host.GetRequiredService<IResourceLifecycleStore>().GetAsync(target, default));
            root.Clock.Advance(TimeSpan.FromSeconds(1));
            fingerprint = (await service.PreviewAsync(new([]) { DeclarativePlanOptions = options }, root.Actor, default)).Digest;
            Assert.AreEqual(preview.Digest, fingerprint);
            var request = new ApplyBootstrapProfilesRequest([], fingerprint, RequestId: Guid.NewGuid()) { DeclarativePlanOptions = options };
            applicationId = (await service.StartAsync(request, root.Actor, default)).Name;
            Assert.IsTrue(await service.ProcessNextAsync(default));
            var status = (await service.GetApplicationAsync(applicationId, root.Actor, default))!.Definition.Status;
            Assert.AreEqual(loseReceipt ? BootstrapApplicationStatus.Interrupted : BootstrapApplicationStatus.Succeeded, status);
            Assert.AreEqual(1, root.Writes);
        }

        var graphReads = root.GraphReads;
        await using var reopened = root.Open();
        var resumed = root.CreateWorker(reopened, nativeGraph: true);
        if (lifecycleDrift)
        {
            var lifecycle = reopened.GetRequiredService<IResourceLifecycleStore>();
            var observed = (await lifecycle.GetAsync(target, default))!;
            await lifecycle.PutAsync(observed.State with { IsDeprecated = true }, observed.ETag, default);
            var error = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => resumed.ResumeDeclarativeAsync(
                applicationId, new(fingerprint), root.Actor, default));
            Assert.AreEqual("bootstrap_execution_reconciliation_required", error.Message);
            Assert.IsFalse(await resumed.ProcessNextAsync(default));
            var stopped = (await resumed.GetApplicationAsync(applicationId, root.Actor, default))!.Definition;
            Assert.IsNull(stopped.DeclarativeExecution!.Steps.Single().Receipt);
            Assert.AreEqual(1, root.Writes);
            Assert.AreEqual(graphReads, root.GraphReads);
            return;
        }
        Assert.IsNotNull(await resumed.ResumeDeclarativeAsync(applicationId, new(fingerprint), root.Actor, default));
        if (loseReceipt) Assert.IsTrue(await resumed.ProcessNextAsync(default));
        Assert.IsFalse(await resumed.ProcessNextAsync(default));
        var application = (await resumed.GetApplicationAsync(applicationId, root.Actor, default))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, application.Status);
        var step = application.DeclarativeExecution!.Steps.Single();
        Assert.AreEqual(1, step.Attempts);
        Assert.AreEqual(target.Address, step.Receipt?.Address);
        Assert.AreEqual(nativeETag, step.Receipt?.Revision?.ETag);
        Assert.AreEqual(loseReceipt, step.Receipt?.Unlist?.Observed);
        using var system = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
        var current = await reopened.GetRequiredService<IResourceLifecycleStore>().GetAsync(target, default);
        Assert.IsFalse(current!.State.IsListed);
        Assert.AreEqual(current.ETag, step.Receipt?.Unlist?.LifecycleETag);
        Assert.AreEqual(nativeETag, (await reopened.GetRequiredService<IResourceStore>()
            .GetExactAsync<SchemaResource>(target.Address, default))?.ETag);
        Assert.AreEqual(1, root.Writes);
        Assert.AreEqual(graphReads, root.GraphReads);
    }

    [TestMethod]
    public async Task LegacyFlowPublicationUnlistRequiresItsOwnImpactAndPreservesNeighborVersions()
    {
        using var root = new TestDatabase();
        await using var host = root.Open();
        await host.GetRequiredService<IResourceStore>().InitializeAsync(default);
        await using var flowHost = root.OpenFlows();
        var flows = flowHost.GetRequiredService<IFlowRepository>();
        await flows.InitializeAsync(default);
        var owner = ResourceScopeRef.Instance;
        var id = new FlowId("unlist-flow", new("test"));
        var definition = new DirectFlowDefinition(new(FlowTargetKind.Agent, "fixture"));
        var metadata = new Dictionary<string, string>();
        var now = root.Clock.GetUtcNow();
        var flow = await flows.CreateAsync(new(owner, id, id.Value, null, "2.0.0", true, "2.0.0", definition, metadata, now, now), default);
        var publication = await flows.CreateVersionAsync(new(owner, id, "1.0.0", null, definition, metadata, now), default);
        var sibling = await flows.CreateVersionAsync(new(owner, id, "2.0.0", null, definition, metadata, now) { ResourceUid = flow.Value.Uid }, default);
        Assert.IsNull(publication.Value.ResourceUid);

        var target = new ResourceLifecycleTarget(flow.Value.Uid, new(owner, id.Namespace, ResourceLifecycleKinds.FlowVersion, id.Value), publication.Value.Version);
        var nativeRoot = SystemGraphIds.Publication(flow.Value.Uid, publication.Value.Version);
        var definitionTarget = new ResourceLifecycleTarget(flow.Value.Uid, target.Address with { Kind = FlowResourceKinds.Flow });
        root.SetImpact(definitionTarget, nativeRoot);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1) { Unlist = new(target) };
        var selection = new BootstrapProfileSelection([]) { DeclarativePlanOptions = options };
        var missingRoot = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => root.CreateWorker(host, flows: flows)
            .PreviewAsync(selection, root.Actor, default));
        Assert.AreEqual("bootstrap_unlist_impact_unavailable", missingRoot.Message);

        var service = root.CreateWorker(host, nativeGraph: true, flows: flows);
        var preview = await service.PreviewAsync(selection, root.Actor, default);
        var action = preview.DeclarativePlan!.Actions.Single();
        Assert.AreEqual(nativeRoot, action.Unlist?.Impact.Root);
        Assert.AreEqual(flow.Value.Uid, action.ExpectedRevision?.Uid);
        Assert.AreEqual(0L, action.ExpectedRevision?.Generation);
        Assert.AreEqual(publication.ETag, action.ExpectedRevision?.ETag);
        Assert.AreEqual(publication.Value.Version, action.ExpectedRevision?.Version);
        var application = await service.StartAsync(new([], preview.Digest, RequestId: Guid.NewGuid()) { DeclarativePlanOptions = options }, root.Actor, default);
        Assert.IsTrue(await service.ProcessNextAsync(default));
        var completed = (await service.GetApplicationAsync(application.Name, root.Actor, default))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, completed.Status);
        var receipt = completed.DeclarativeExecution!.Steps.Single().Receipt;
        Assert.AreEqual(target.Address, receipt?.Address);
        Assert.AreEqual(action.ExpectedRevision, receipt?.Revision);
        Assert.AreEqual(false, receipt?.Unlist?.Observed);

        var lifecycle = host.GetRequiredService<IResourceLifecycleStore>();
        var neighbor = target with { Version = sibling.Value.Version };
        var unlisted = await lifecycle.FindUnlistedTargetsAsync([definitionTarget, target, neighbor], default);
        CollectionAssert.AreEquivalent(new[] { target }, unlisted.ToArray());
        Assert.AreEqual(flow.ETag, (await flows.GetExactAsync(owner, id, default))?.ETag);
        Assert.AreEqual(publication.ETag, (await flows.GetVersionExactAsync(owner, id, publication.Value.Version, default))?.ETag);
        Assert.AreEqual(sibling.ETag, (await flows.GetVersionExactAsync(owner, id, sibling.Value.Version, default))?.ETag);
        Assert.AreEqual(1, root.Writes);
    }

    [TestMethod]
    public async Task HiddenGraphTargetCannotBeApprovedForUnlist()
    {
        using var root = new TestDatabase { CanDiscoverGraphTarget = false };
        await using var host = root.Open();
        var (target, _) = await SeedAsync(host);
        var service = root.CreateWorker(host, nativeGraph: true);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1) { Unlist = new(target) };
        var error = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.PreviewAsync(
            new([]) { DeclarativePlanOptions = options }, root.Actor, default));
        Assert.AreEqual("bootstrap_unlist_impact_unavailable", error.Message);
        Assert.IsTrue(root.GraphReads > 0);
        Assert.AreEqual(0, root.Writes);
    }

    [TestMethod]
    public async Task ChangedImpactBlocksTheApprovedUnlistBeforeTheNativeWriter()
    {
        using var root = new TestDatabase();
        await using var host = root.Open();
        var (target, _) = await SeedAsync(host);
        root.SetImpact(target);
        var service = root.CreateWorker(host);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1) { Unlist = new(target) };
        var preview = await service.PreviewAsync(new([]) { DeclarativePlanOptions = options }, root.Actor, default);
        var application = await service.StartAsync(new([], preview.Digest, RequestId: Guid.NewGuid()) { DeclarativePlanOptions = options }, root.Actor, default);
        root.ImpactClassification = "changed";
        Assert.IsTrue(await service.ProcessNextAsync(default));
        var recorded = (await service.GetApplicationAsync(application.Name, root.Actor, default))!.Definition;
        Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, recorded.DeclarativeExecution?.Steps.Single().State);
        Assert.AreEqual("bootstrap_unlist_impact_changed", recorded.DeclarativeExecution?.Steps.Single().Code);
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.ResumeDeclarativeAsync(application.Name, new(preview.Digest), root.Actor, default));
        Assert.AreEqual(0, root.Writes);
        Assert.IsNull(await host.GetRequiredService<IResourceLifecycleStore>().GetAsync(target, default));
    }

    [TestMethod]
    public async Task ManagedTargetsAndAnEmptyOrdinaryCompositionAreRefused()
    {
        using var root = new TestDatabase();
        await using var host = root.Open();
        var (target, _) = await SeedAsync(host, ResourceGovernance.Pack("fixture-manager", "fixture.pack", "1.0.0"));
        var service = root.CreateWorker(host);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1);
        var managed = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.PreviewAsync(
            new([]) { DeclarativePlanOptions = options with { Unlist = new(target) } }, root.Actor, default));
        Assert.AreEqual("bootstrap_unlist_authority_required", managed.Message);
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.PreviewAsync(
            new([]) { DeclarativePlanOptions = options }, root.Actor, default));
        Assert.AreEqual(0, root.GraphReads);
        Assert.AreEqual(0, root.Writes);
    }

    private static async Task<(ResourceLifecycleTarget Target, string ETag)> SeedAsync(IServiceProvider host, ResourceGovernance? managed = null)
    {
        var store = host.GetRequiredService<IResourceStore>();
        using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
        await store.InitializeAsync(default);
        using var authority = managed is null ? null : host.GetRequiredService<IResourceGovernanceContext>().Push(managed);
        var content = JsonSerializer.SerializeToElement(new { type = "object" });
        var created = await store.PutExactAsync(ResourceScopeRef.Instance, new SchemaResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SchemaResourceKinds.Schema,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "unlist-fixture" },
            Generation = 1,
            Definition = new() { DisplayName = "Fixture", Format = SchemaFormatIds.JsonSchema, Content = content }
        }, null, true, default);
        await store.CreateImmutableAsync(new SchemaVersionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SchemaResourceKinds.SchemaVersion,
            ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = "unlist-fixture-v1" },
            Generation = 1,
            SchemaUid = created.Value.Uid,
            SchemaName = created.Value.Name,
            SchemaNamespace = created.Value.Namespace,
            SchemaGeneration = created.Value.Generation,
            Version = "1.0.0",
            Format = SchemaFormatIds.JsonSchema,
            Content = content,
            DefinitionHash = ResourceManifestCatalogReader.CanonicalDigest(content),
            PublishedAt = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
        }, default);
        return (new(created.Value.Uid, new(ResourceScopeRef.Instance, created.Value.Namespace, created.Value.Kind, created.Value.Name)), created.ETag);
    }

    private sealed partial class TestDatabase : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("bootstrap-unlist-");
        private readonly Mock<ISystemGraphImpactService> graph = new(MockBehavior.Strict);
        private CurrentRequestContext? graphScopes;
        public FakeTimeProvider Clock { get; } = new();
        public Guid Actor { get; } = Guid.NewGuid();
        public int Writes { get; private set; }
        public int GraphReads { get; private set; }
        public bool CanDiscoverGraphTarget { get; init; } = true;
        public string ImpactClassification { get; set; } = "observed";

        public ServiceProvider Open() => BootstrapDeclarativeRecoveryTests.CreateHost($"Data Source={Path.Combine(root.FullName, "app.db")};Pooling=False", postgres: false, Clock);
        public ServiceProvider OpenFlows() => new ServiceCollection().AddSingleton<TimeProvider>(Clock)
            .AddSqliteFlowStorage($"Data Source={Path.Combine(root.FullName, "flow.db")};Pooling=False").BuildServiceProvider();

        public void SetImpact(ResourceLifecycleTarget target, string? requestedRoot = null)
        {
            var id = SystemGraphIds.Definition(target.Uid);
            var identity = new SystemGraphIdentity(target.Uid, target.Address.ScopeRef, target.Address.Namespace, target.Address.Kind, target.Address.Name);
            graph.Setup(value => value.AnalyzeAsync(It.Is<SystemGraphImpactQuery>(query => query.Root == (requestedRoot ?? id)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    ObserveGraphScope();
                    return new SystemGraphImpactResult([new(id, identity, ImpactClassification)], [], "snapshot", Clock.GetUtcNow(),
                        false, false, false, ["authorized-partial-observation"]);
                });
        }

        public BootstrapProfileManagementService CreateWorker(IServiceProvider host, bool loseReceipt = false, bool nativeGraph = false,
            IFlowRepository? flows = null, bool replacement = false, bool loseCreationReceipt = false, bool losePublicationReceipt = false,
            bool loseMigrationReceipt = false)
        {
            var scopes = host.GetRequiredService<CurrentRequestContext>();
            graphScopes = scopes;
            var identities = host.GetRequiredService<IIdentityStore>();
            var store = host.GetRequiredService<IResourceStore>();
            var platform = new Mock<IPlatformAuthorizationService>();
            platform.Setup(value => value.IsPlatformAdministratorAsync(Actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var operations = new ResourceScopeOperationService(scopes, scopes, Mock.Of<IAuthorizationService>(), platform.Object,
                identities, host.GetRequiredService<IResourceScopeResolver>());
            var lifecycle = new CountingStore(host.GetRequiredService<IResourceLifecycleStore>(), loseReceipt, () => Writes++);
            var native = new ResourceIdentityCatalog(store, flows is null ? [] : [new FlowResourceIdentityContributor(flows)]);
            var audit = new Mock<ISecurityAuditWriter>();
            audit.Setup(value => value.WriteAsync(It.Is<SecurityAuditWrite>(entry => entry.Action == SecurityAuditActions.SchemaCreated), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    SchemaCreates++;
                    return loseCreationReceipt ? Task.FromException(new ResourceConcurrencyException("Injected loss of acknowledgement after Schema commit."))
                        : Task.CompletedTask;
                });
            audit.Setup(value => value.WriteAsync(It.Is<SecurityAuditWrite>(entry => entry.Action == SecurityAuditActions.SchemaVersionPublished),
                It.IsAny<CancellationToken>())).Returns(() =>
                {
                    SchemaPublications++;
                    return losePublicationReceipt ? Task.FromException(new ResourceConcurrencyException("Injected loss of acknowledgement after Schema publication."))
                        : Task.CompletedTask;
                });
            var access = Mock.Of<IResourceAccessPolicyService>(MockBehavior.Strict);
            var service = new ResourceLifecycleService(native, lifecycle, operations, access,
                host.GetRequiredService<IResourceGovernanceContext>(), audit.Object);
            var (catalog, bootstrap, schema) = replacement ? CreateReplacementBootstrap(host, operations, audit.Object, access) : default;
            var sourceManagement = schema is not null && ApplyDataSourceMigration
                ? CreateMigrationDataSourceService(host, schema, operations, loseMigrationReceipt) : null;
            return new(catalog!, null!, bootstrap!, identities, platform.Object, scopes, store, audit.Object, Clock, new(),
                resourceLifecycle: service, lifecycleState: lifecycle, lifecycleIdentities: native,
                lifecycleImpact: nativeGraph ? CreateNativeGraph(store, scopes, flows) : graph.Object,
                planGovernance: host.GetRequiredService<IResourceGovernanceContext>(), planSchemas: schema, planDataSources: sourceManagement);
        }

        private ISystemGraphImpactService CreateNativeGraph(IResourceStore store, CurrentRequestContext scopes, IFlowRepository? flows)
        {
            var authorization = new Mock<ISystemGraphAuthorization>(MockBehavior.Strict);
            authorization.Setup(value => value.GetContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                ObserveGraphScope();
                return new SystemGraphReadContext("instance-fixture", [ResourceScopeRef.Instance]);
            });
            authorization.Setup(value => value.EvaluateAsync(It.IsAny<SystemGraphIdentity>(), It.IsAny<SystemGraphReadContext>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(new SystemGraphAccess(CanDiscoverGraphTarget, CanDiscoverGraphTarget));
            ISystemGraphContributor contributor = flows is null ? new SchemaSystemGraphContributor(store) : new FlowSystemGraphContributor(flows);
            ISystemGraphContributor[] contributors = IncludeDataSourceGraph
                ? [contributor, new DataSourceSystemGraphContributor(store, new ResourceIdentityCatalog(store, []), null!)]
                : [contributor];
            return new SystemGraphQueryService(contributors, authorization.Object, Clock, new SystemGraphReadScope(scopes));
        }

        private void ObserveGraphScope()
        {
            Assert.AreEqual(ControlPlaneAccessMode.Instance, graphScopes?.AccessMode);
            Assert.AreEqual(Actor, graphScopes?.ActorPrincipalId);
            GraphReads++;
        }

        public void Dispose() => root.Delete(recursive: true);
    }

    private sealed class CountingStore(IResourceLifecycleStore inner, bool loseReceipt, Action written) : IResourceLifecycleStore
    {
        public Task<ResourceLifecycleSnapshot?> GetAsync(ResourceLifecycleTarget target, CancellationToken ct) => inner.GetAsync(target, ct);

        public async Task<ResourceLifecycleSnapshot> PutAsync(ResourceLifecycleState state, string? ifMatch, CancellationToken ct)
        {
            var result = await inner.PutAsync(state, ifMatch, ct);
            written();
            if (loseReceipt) throw new ResourceConcurrencyException("Injected loss of acknowledgement after lifecycle commit.");
            return result;
        }

        public Task<IReadOnlySet<Guid>> FindUnlistedAsync(IReadOnlyCollection<Guid> candidates, CancellationToken ct) => inner.FindUnlistedAsync(candidates, ct);
        public Task<IReadOnlySet<ResourceLifecycleTarget>> FindUnlistedTargetsAsync(IReadOnlyCollection<ResourceLifecycleTarget> candidates, CancellationToken ct) =>
            inner.FindUnlistedTargetsAsync(candidates, ct);
        public Task<IReadOnlyList<ResourceLifecycleSnapshot>> ListAsync(ResourceScopeRef scopeRef, int skip, int take, CancellationToken ct) => inner.ListAsync(scopeRef, skip, take, ct);
    }
}
