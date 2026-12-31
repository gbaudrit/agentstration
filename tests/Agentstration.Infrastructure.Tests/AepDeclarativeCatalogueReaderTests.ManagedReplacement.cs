using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.SystemGraph;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class AepDeclarativeCatalogueReaderTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task ManagedReplacementPreservesPinnedServiceAndRejectsChangedPredecessor(bool drift, bool loseReceipt)
    {
        var actor = Guid.NewGuid();
        var clock = new FakeTimeProvider();
        var ns = ResourceNamespace.Parse(ExtensionId);
        var kind = ConnectedServiceResourceKinds.ConnectedServiceType;
        var address = new ScopedResourceAddress(Scope, ns, kind, "unit");
        var successorAddress = address with { Name = "successor" };
        var schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        var schemaDigest = AepSchemaDigest.Compute(schema);
        var definition = new ConnectedServiceTypeProperties
        { DisplayName = "Fixture service", PreferredVersion = "1.0.0", Versions = [new("1.0.0", schemaDigest, schema, [], [])] };
        using var aep = new Fixture(ProfileUnit.None, new ConnectedServiceTypeManifestDefinitionValidator(), definition, managed: true, splitTypeReleases: true);
        var (predecessor, _) = await VerifiedPinsAsync(aep);
        var (successor, _) = await VerifiedPinsAsync(aep, "successor", "8.0.0");
        Assert.AreNotEqual(predecessor.IndexDigest, successor.IndexDigest);
        var root = Directory.CreateTempSubdirectory("bootstrap-managed-replacement-");
        var connection = $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
        var writes = 0;
        try
        {
            string application;
            string fingerprint;
            ResourceLifecycleTarget target;
            StoredResource<ConnectedServiceTypeResource> original;
            StoredResource<ConnectedServiceResource> consumer;
            await using (var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock))
            {
                var context = host.GetRequiredService<CurrentRequestContext>();
                using var system = context.PushSystem();
                var store = host.GetRequiredService<IResourceStore>();
                await store.InitializeAsync(default);
                var identities = host.GetRequiredService<IIdentityStore>();
                await identities.AddTenantAsync(new(Target.TenantId!.Value, "managed-replace", "Managed replace", TenantStatus.Active, clock.GetUtcNow()), default);
                await identities.AddWorkspaceAsync(new(Scope.TargetId!.Value, Target.TenantId.Value, "managed-replace", "Managed replace", WorkspaceStatus.Active, clock.GetUtcNow()), default);
                var (worker, services, _, _, composition) = Build(host, loseReceipt);
                using var local = composition;
                var creationSelection = Select([], [predecessor]) with
                { DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 1) };
                var existing = await worker.PreviewAsync(creationSelection, actor, default);
                Assert.IsTrue(existing.CanApply);
                var creation = await StartAsync(worker, creationSelection, existing.Digest);
                Assert.IsTrue(await worker.ProcessNextAsync(default));
                Assert.AreEqual(BootstrapApplicationStatus.Succeeded, (await worker.GetApplicationAsync(creation, actor, default))!.Definition.Status);
                original = (await store.GetExactAsync<ConnectedServiceTypeResource>(address, default))!;
                target = new(original.Value.Uid, address);
                consumer = await services.CreateAsync(new()
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ConnectedServiceResourceKinds.ConnectedService,
                    ScopeRef = Scope,
                    Metadata = new() { Name = "pinned-consumer" },
                    Definition = new()
                    {
                        DisplayName = "Pinned consumer",
                        Type = new() { Type = new(address.Name, Scope, ns), TypeUid = target.Uid, SchemaDigest = schemaDigest, Version = "1.0.0" },
                        Options = JsonSerializer.SerializeToElement(new { })
                    }
                }, default);

                var approval = new BootstrapReplacementRequest(target) { AepPredecessor = predecessor };
                var selection = Select([], [successor]) with
                { DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 2) { Replace = approval } };
                var provider = predecessor.Aep!;
                var installation = provider.Installation with { InstanceId = Guid.NewGuid() };
                var foreign = selection with
                {
                    DeclarativePlanOptions = selection.DeclarativePlanOptions! with
                    { Replace = approval with { AepPredecessor = predecessor with { Aep = provider with { Installation = installation } } } }
                };
                var rejection = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => worker.PreviewAsync(foreign, actor, default));
                Assert.AreEqual("bootstrap_aep_replacement_selection_invalid", rejection.Message);
                Assert.IsNull(await store.GetExactAsync<ConnectedServiceTypeResource>(successorAddress, default));

                var preview = await worker.PreviewAsync(selection, actor, default);
                var plan = preview.DeclarativePlan!;
                Assert.IsTrue(plan.CanApprove, string.Join(", ", plan.Issues.Select(issue => issue.Code)));
                CollectionAssert.AreEqual(new[] { BootstrapDeclarativeActionKind.Create, BootstrapDeclarativeActionKind.Unlist }, plan.Actions.Select(action => action.Kind).ToArray());
                var withdrawal = plan.Actions[1];
                Assert.AreEqual(original.ETag, withdrawal.ExpectedRevision?.ETag);
                Assert.AreEqual(predecessor, withdrawal.Unlist?.AepPredecessor);
                Assert.AreEqual(plan.Actions[0].Id, withdrawal.Unlist?.SuccessorActionId);
                Assert.IsTrue(withdrawal.Unlist!.Impact.Paths.Any(path => path.Nodes.Contains(SystemGraphIds.Definition(consumer.Value.Uid), StringComparer.Ordinal)));
                fingerprint = preview.Digest;
                application = await StartAsync(worker, selection, fingerprint);
                if (drift)
                {
                    var governance = host.GetRequiredService<IResourceGovernanceContext>();
                    using (governance.PushExact(original.Value.Governance with { AppliedBy = null }, address))
                    {
                        var edited = await store.PutExactAsync(Scope, original.Value with
                        { Generation = original.Value.Generation + 1 }, original.ETag, false, default);
                        Assert.AreNotEqual(original.ETag, edited.ETag);
                    }
                    Assert.IsTrue(await worker.ProcessNextAsync(default));
                    var stopped = (await worker.GetApplicationAsync(application, actor, default))!.Definition.DeclarativeExecution!;
                    Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, stopped.Steps[0].State);
                    Assert.IsNull(await store.GetExactAsync<ConnectedServiceTypeResource>(successorAddress, default));
                    Assert.IsNull(await host.GetRequiredService<IResourceLifecycleStore>().GetAsync(target, default));
                    Assert.AreEqual(0, writes);
                    return;
                }
                Assert.IsTrue(await worker.ProcessNextAsync(default));
                Assert.IsTrue(await worker.ProcessNextAsync(default));
                Assert.AreEqual(loseReceipt ? BootstrapApplicationStatus.Interrupted : BootstrapApplicationStatus.Succeeded,
                    (await worker.GetApplicationAsync(application, actor, default))!.Definition.Status);
            }

            await using var reopened = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock);
            using var caller = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
            var (resumed, resolver, types, lifecycle, nextComposition) = Build(reopened, lose: false);
            using var nextLocal = nextComposition;
            if (loseReceipt)
            {
                Assert.IsNotNull(await resumed.ResumeDeclarativeAsync(application, new(fingerprint), actor, default));
                Assert.IsTrue(await resumed.ProcessNextAsync(default));
            }
            var result = (await resumed.GetApplicationAsync(application, actor, default))!.Definition;
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, result.Status);
            var steps = result.DeclarativeExecution!.Steps;
            Assert.AreEqual(1, writes);
            var newType = (await types.GetExactAsync(Scope, ns, successorAddress.Name, default))!;
            Assert.AreEqual(newType.Value.Uid, steps[0].Receipt?.Revision?.Uid);
            Assert.AreNotEqual(original.Value.Uid, newType.Value.Uid);
            Assert.AreEqual(original.Value.Governance.ManagedBy, newType.Value.Governance.ManagedBy);
            Assert.AreEqual(target.Address, steps[1].Receipt?.Address);
            Assert.AreEqual(original.ETag, steps[1].Receipt?.Revision?.ETag);
            Assert.AreEqual(loseReceipt, steps[1].Receipt?.Unlist?.Observed);
            Assert.IsFalse((await lifecycle.GetAsync(target, default))!.State.IsListed);
            CollectionAssert.AreEqual(new[] { newType.Value.Uid }, (await types.ListAsync(default)).Select(type => type.Value.Uid).ToArray());
            Assert.AreEqual(original.ETag, (await types.GetExactAsync(Scope, ns, address.Name, default))!.ETag);
            var pinned = await resolver.AuthorizeAsync(new(consumer.Value.Address, Scope),
                new(Scope, new(ResourceNamespace.Default, "FixtureResource", "consumer")), default);
            Assert.AreEqual(consumer.Value.Uid, pinned?.Uid);
            Assert.AreEqual(consumer.Value.Definition.Type, pinned?.Definition.Type);
        }
        finally { root.Delete(recursive: true); }

        async Task<string> StartAsync(BootstrapProfileManagementService worker, BootstrapProfileSelection selection, string fingerprint) =>
            (await worker.StartAsync(new([], fingerprint, Target, RequestId: Guid.NewGuid())
            { Composition = selection.Composition, DeclarativePlanOptions = selection.DeclarativePlanOptions }, actor, default)).Name;

        (BootstrapProfileManagementService Worker, ConnectedServiceManagementService Services, ConnectedServiceTypeManagementService Types,
            IResourceLifecycleStore Lifecycle, CompositionFixture Composition) Build(IServiceProvider host, bool lose)
        {
            var context = host.GetRequiredService<CurrentRequestContext>();
            var store = host.GetRequiredService<IResourceStore>();
            var scopes = host.GetRequiredService<IResourceScopeResolver>();
            var identity = host.GetRequiredService<IIdentityStore>();
            var governance = host.GetRequiredService<IResourceGovernanceContext>();
            var platform = new Mock<IPlatformAuthorizationService>();
            platform.Setup(value => value.IsPlatformAdministratorAsync(actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var permissions = new Mock<IAuthorizationService>(MockBehavior.Strict);
            permissions.Setup(value => value.EnsurePermissionAsync(It.Is<RequestContext>(request => request.PrincipalId == actor
                && request.WorkspaceId == Scope.TargetId), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            var operations = new ResourceScopeOperationService(context, context, permissions.Object, platform.Object, identity, scopes);
            var useAuthority = new DescendantResourceUseAuthorizer(scopes);
            var access = new Mock<IResourceAccessPolicyService>(MockBehavior.Strict);
            access.Setup(value => value.EvaluateAsync(It.IsAny<ResourceAccessIdentity>(), Scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceAccessDecision(true, "fixture"));
            var resolver = new BootstrapExistingDependencyResolver(store, access.Object, useAuthority,
                Mock.Of<IResourceManifestBindingReferenceResolver>(MockBehavior.Strict), host.GetRequiredService<Agentstration.Agents.IAgentResourceQueries>());
            var managed = new BootstrapAepManagedTypes(aep.Reader, store);
            var composition = new CompositionFixture(aep, dependencies: new(scopes, resolver));
            var lifecycle = new ManagedReplacementLifecycleStore(host.GetRequiredService<IResourceLifecycleStore>(), lose, () => writes++);
            var native = new ResourceIdentityCatalog(store, []);
            var audit = Mock.Of<ISecurityAuditWriter>();
            var lifecycleService = new ResourceLifecycleService(native, lifecycle, operations, access.Object, governance, audit);
            var authorization = new Mock<ISystemGraphAuthorization>(MockBehavior.Strict);
            authorization.Setup(value => value.GetContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new SystemGraphReadContext("workspace-fixture", [Scope]));
            authorization.Setup(value => value.EvaluateAsync(It.IsAny<SystemGraphIdentity>(), It.IsAny<SystemGraphReadContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SystemGraphAccess(true, true));
            var graph = new SystemGraphQueryService([new ConnectedServiceSystemGraphContributor(store, native)], authorization.Object, clock, new SystemGraphReadScope(context));
            var types = new ConnectedServiceTypeManagementService(store, operations, useAuthority, governance, lifecycle);
            var services = new ConnectedServiceManagementService(store, operations, useAuthority, [], null!, null!, access.Object, clock, context);
            var bootstrap = new DeclarativeBootstrapService(new ConfigurationBuilder().Build(), composition.Catalog,
                [new ConnectedServiceTypeBootstrapResourceHandler(types)], NullLogger<DeclarativeBootstrapService>.Instance,
                governance: governance, compositions: composition.Loader, managedTypes: managed);
            return (new(composition.Catalog, null!, bootstrap, identity, platform.Object, context, store, audit, clock, new(),
                planDependencyReader: resolver, managedTypes: managed, resourceLifecycle: lifecycleService, lifecycleState: lifecycle,
                lifecycleIdentities: native, lifecycleImpact: graph, planGovernance: governance), services, types, lifecycle, composition);
        }
    }

    private sealed class ManagedReplacementLifecycleStore(IResourceLifecycleStore inner, bool lose, Action written) : IResourceLifecycleStore
    {
        public Task<ResourceLifecycleSnapshot?> GetAsync(ResourceLifecycleTarget target, CancellationToken ct) => inner.GetAsync(target, ct);

        public async Task<ResourceLifecycleSnapshot> PutAsync(ResourceLifecycleState state, string? ifMatch, CancellationToken ct)
        {
            var result = await inner.PutAsync(state, ifMatch, ct);
            written();
            if (lose) throw new ResourceConcurrencyException("Injected loss of acknowledgement after lifecycle commit.");
            return result;
        }

        public Task<IReadOnlySet<Guid>> FindUnlistedAsync(IReadOnlyCollection<Guid> candidates, CancellationToken ct) => inner.FindUnlistedAsync(candidates, ct);
        public Task<IReadOnlySet<ResourceLifecycleTarget>> FindUnlistedTargetsAsync(IReadOnlyCollection<ResourceLifecycleTarget> candidates, CancellationToken ct) =>
            inner.FindUnlistedTargetsAsync(candidates, ct);
        public Task<IReadOnlyList<ResourceLifecycleSnapshot>> ListAsync(ResourceScopeRef scopeRef, int skip, int take, CancellationToken ct) => inner.ListAsync(scopeRef, skip, take, ct);
    }
}
