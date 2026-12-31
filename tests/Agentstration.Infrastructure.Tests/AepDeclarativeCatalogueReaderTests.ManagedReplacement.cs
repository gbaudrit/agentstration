using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Storage;
using Agentstration.Infrastructure.SystemGraph;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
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
    [DataRow(false, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, false)]
    [DataRow(false, false, true)]
    public async Task ManagedReplacementPreservesPinnedConsumersAndRejectsChangedPredecessor(bool drift, bool loseReceipt, bool storage)
    {
        var actor = Guid.NewGuid();
        var clock = new FakeTimeProvider();
        var ns = ResourceNamespace.Parse(ExtensionId);
        var kind = storage ? StorageResourceKinds.StorageType : ConnectedServiceResourceKinds.ConnectedServiceType;
        var address = new ScopedResourceAddress(Scope, ns, kind, "unit");
        var successorAddress = address with { Name = "successor" };
        var schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        var schemaDigest = AepSchemaDigest.Compute(schema);
        var runtimeVersion = new AepStorageTypeVersion("1.0.0", schemaDigest, schema, schemaDigest, schema, false, [],
            new(false, false, false, false), new(10, 1024, 1024), null);
        var runtime = new AepStorageTypeContribution("unit", "Fixture storage", "1.0.0", [runtimeVersion]);
        var storageVersion = AepStorageTypeProvisioner.Map(runtimeVersion,
            new(Scope, ResourceNamespace.Default, "ExtensionRegistration", "fixture"), Guid.NewGuid(), 1, "unit") with
        { Contribution = null };
        object definition = storage
            ? new StorageTypeProperties { DisplayName = "Fixture storage", PreferredVersion = "1.0.0", Versions = [storageVersion] }
            : new ConnectedServiceTypeProperties { DisplayName = "Fixture service", PreferredVersion = "1.0.0", Versions = [new("1.0.0", schemaDigest, schema, [], [])] };
        IResourceManifestDefinitionValidator validator = storage ? new StorageTypeManifestDefinitionValidator() : new ConnectedServiceTypeManifestDefinitionValidator();
        using var aep = new Fixture(ProfileUnit.None, validator, definition, managed: true, splitTypeReleases: true);
        if (storage) aep.Transport.RuntimeStorageTypes = [runtime, runtime with { Id = successorAddress.Name }];
        var root = Directory.CreateTempSubdirectory("bootstrap-managed-replacement-");
        var connection = $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
        var writes = 0;
        try
        {
            string application;
            string fingerprint;
            ResourceLifecycleTarget target;
            (Resource Value, string ETag) original;
            Resource consumer;
            await using (var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock))
            {
                var context = host.GetRequiredService<CurrentRequestContext>();
                using var system = context.PushSystem();
                var store = host.GetRequiredService<IResourceStore>();
                await store.InitializeAsync(default);
                var identities = host.GetRequiredService<IIdentityStore>();
                await identities.AddTenantAsync(new(Target.TenantId!.Value, "managed-replace", "Managed replace", TenantStatus.Active, clock.GetUtcNow()), default);
                await identities.AddWorkspaceAsync(new(Scope.TargetId!.Value, Target.TenantId.Value, "managed-replace", "Managed replace", WorkspaceStatus.Active, clock.GetUtcNow()), default);
                if (storage)
                {
                    var registration = await store.PutExactAsync(Scope, aep.Registration, null, true, default);
                    aep.Registration = registration.Value;
                    aep.RegistrationRevision = registration.ETag;
                }
                var (predecessor, _) = await VerifiedPinsAsync(aep);
                var (successor, _) = await VerifiedPinsAsync(aep, "successor", "8.0.0");
                Assert.AreNotEqual(predecessor.IndexDigest, successor.IndexDigest);
                var (worker, services, _, storages, _, _, composition) = Build(host, loseReceipt);
                using var local = composition;
                var creationSelection = Select([], [predecessor]) with
                { DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 1) };
                var existing = await worker.PreviewAsync(creationSelection, actor, default);
                Assert.IsTrue(existing.CanApply);
                var creation = await StartAsync(worker, creationSelection, existing.Digest);
                Assert.IsTrue(await worker.ProcessNextAsync(default));
                Assert.AreEqual(BootstrapApplicationStatus.Succeeded, (await worker.GetApplicationAsync(creation, actor, default))!.Definition.Status);
                original = (await ReadTypeAsync(store, address))!.Value;
                target = new(original.Value.Uid, address);
                consumer = original.Value is StorageTypeResource oldStorage
                    ? (await CreateStorageAsync(storages, oldStorage)).Value
                    : (await services.CreateAsync(new()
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
                    }, default)).Value;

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
                Assert.IsNull(await ReadTypeAsync(store, successorAddress));

                if (storage)
                {
                    aep.Transport.RuntimeStorageTypes = [runtime with { Id = successorAddress.Name }];
                    var missing = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => worker.PreviewAsync(selection, actor, default));
                    Assert.AreEqual("bootstrap_plan_managed_authority_required", missing.Message);
                    Assert.IsNull(await ReadTypeAsync(store, successorAddress));
                    Assert.IsNull(await host.GetRequiredService<IResourceLifecycleStore>().GetAsync(target, default));
                    aep.Transport.RuntimeStorageTypes = [runtime, runtime with { Id = successorAddress.Name }];
                }
                var preview = await worker.PreviewAsync(selection, actor, default);
                var plan = preview.DeclarativePlan!;
                Assert.IsTrue(plan.CanApprove, string.Join(", ", plan.Issues.Select(issue => issue.Code)));
                CollectionAssert.AreEqual(new[] { BootstrapDeclarativeActionKind.Create, BootstrapDeclarativeActionKind.Unlist }, plan.Actions.Select(action => action.Kind).ToArray());
                var withdrawal = plan.Actions[1];
                Assert.AreEqual(original.ETag, withdrawal.ExpectedRevision?.ETag);
                Assert.AreEqual(predecessor, withdrawal.Unlist?.AepPredecessor);
                Assert.AreEqual(plan.Actions[0].Id, withdrawal.Unlist?.SuccessorActionId);
                Assert.IsTrue(withdrawal.Unlist!.Impact.Paths.Any(path => path.Nodes.Contains(SystemGraphIds.Definition(consumer.Uid), StringComparer.Ordinal)));
                fingerprint = preview.Digest;
                application = await StartAsync(worker, selection, fingerprint);
                if (drift)
                {
                    var governance = host.GetRequiredService<IResourceGovernanceContext>();
                    using (governance.PushExact(original.Value.Governance with { AppliedBy = null }, address))
                    {
                        var oldService = (ConnectedServiceTypeResource)original.Value;
                        var edited = await store.PutExactAsync(Scope, oldService with
                        { Generation = original.Value.Generation + 1 }, original.ETag, false, default);
                        Assert.AreNotEqual(original.ETag, edited.ETag);
                    }
                    Assert.IsTrue(await worker.ProcessNextAsync(default));
                    var stopped = (await worker.GetApplicationAsync(application, actor, default))!.Definition.DeclarativeExecution!;
                    Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, stopped.Steps[0].State);
                    Assert.IsNull(await ReadTypeAsync(store, successorAddress));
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
            var (resumed, resolver, types, storageResolver, storageTypes, lifecycle, nextComposition) = Build(reopened, lose: false);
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
            var storeAfter = reopened.GetRequiredService<IResourceStore>();
            var newType = (await ReadTypeAsync(storeAfter, successorAddress))!.Value;
            Assert.AreEqual(newType.Value.Uid, steps[0].Receipt?.Revision?.Uid);
            Assert.AreNotEqual(original.Value.Uid, newType.Value.Uid);
            Assert.AreEqual(original.Value.Governance.ManagedBy, newType.Value.Governance.ManagedBy);
            Assert.AreEqual(target.Address, steps[1].Receipt?.Address);
            Assert.AreEqual(original.ETag, steps[1].Receipt?.Revision?.ETag);
            Assert.AreEqual(loseReceipt, steps[1].Receipt?.Unlist?.Observed);
            Assert.IsFalse((await lifecycle.GetAsync(target, default))!.State.IsListed);
            IReadOnlyList<Guid> listed = storage
                ? (await storageTypes.ListAsync(Scope, 0, 10, default)).Select(type => type.Value.Uid).ToArray()
                : (await types.ListAsync(default)).Select(type => type.Value.Uid).ToArray();
            CollectionAssert.AreEqual(new[] { newType.Value.Uid }, listed.ToArray());
            Assert.AreEqual(original.ETag, (await ReadTypeAsync(storeAfter, address))!.Value.ETag);
            if (consumer is StorageResource storageConsumer)
            {
                var precise = new StorageRevisionReference(new(Scope, storageConsumer.Namespace, storageConsumer.Kind, storageConsumer.Name),
                    storageConsumer.Uid, storageConsumer.Generation, StorageDigests.Binding(storageConsumer.Definition));
                var resolved = await storageResolver.ResolveAsync(precise, new(Scope, storageConsumer.Address), default);
                Assert.AreEqual(precise, resolved.Reference);
                Assert.AreEqual(storageConsumer.Definition.Type, resolved.Type);
                var oldType = (StorageTypeResource)original.Value;
                var newDescriptor = ((StorageTypeResource)newType.Value).Definition.Versions.Single();
                Assert.AreEqual(address.Name, oldType.Definition.Versions.Single().Contribution?.ContributionId);
                Assert.AreEqual(successorAddress.Name, newDescriptor.Contribution?.ContributionId);
                Assert.AreEqual(aep.Registration.Uid, newDescriptor.Contribution?.ProviderUid);
            }
            else
            {
                var pinned = await resolver.AuthorizeAsync(new(consumer.Address, Scope),
                    new(Scope, new(ResourceNamespace.Default, "FixtureResource", "consumer")), default);
                Assert.AreEqual(consumer.Uid, pinned?.Uid);
                Assert.AreEqual(((ConnectedServiceResource)consumer).Definition.Type, pinned?.Definition.Type);
            }
        }
        finally { root.Delete(recursive: true); }

        async Task<string> StartAsync(BootstrapProfileManagementService worker, BootstrapProfileSelection selection, string fingerprint) =>
            (await worker.StartAsync(new([], fingerprint, Target, RequestId: Guid.NewGuid())
            { Composition = selection.Composition, DeclarativePlanOptions = selection.DeclarativePlanOptions }, actor, default)).Name;

        async Task<(Resource Value, string ETag)?> ReadTypeAsync(IResourceStore store, ScopedResourceAddress target)
        {
            if (storage)
            {
                var found = await store.GetExactAsync<StorageTypeResource>(target, default);
                return found is null ? null : (found.Value, found.ETag);
            }
            var connected = await store.GetExactAsync<ConnectedServiceTypeResource>(target, default);
            return connected is null ? null : (connected.Value, connected.ETag);
        }

        Task<StoredResource<StorageResource>> CreateStorageAsync(StorageManagementService service, StorageTypeResource type)
        {
            var descriptor = type.Definition.Versions.Single();
            return service.CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StorageResourceKinds.Storage,
                ScopeRef = Scope,
                Metadata = new() { Name = "pinned-consumer" },
                Definition = new()
                {
                    DisplayName = "Pinned consumer",
                    Type = new()
                    {
                        Type = new(type.Name, Scope, type.Namespace),
                        TypeUid = type.Uid,
                        Version = descriptor.Version,
                        SchemaDigest = descriptor.SchemaDigest,
                        ContractDigest = descriptor.ContractDigest
                    },
                    Configuration = JsonSerializer.SerializeToElement(new { }),
                    Envelope = JsonSerializer.SerializeToElement(new { })
                }
            }, default);
        }

        (BootstrapProfileManagementService Worker, ConnectedServiceManagementService Services, ConnectedServiceTypeManagementService Types,
            StorageManagementService Storages, StorageTypeManagementService StorageTypes, IResourceLifecycleStore Lifecycle, CompositionFixture Composition) Build(IServiceProvider host, bool lose)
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
            ISystemGraphContributor contributor = storage ? new StorageSystemGraphContributor(store, native) : new ConnectedServiceSystemGraphContributor(store, native);
            var graph = new SystemGraphQueryService([contributor], authorization.Object, clock, new SystemGraphReadScope(context));
            var types = new ConnectedServiceTypeManagementService(store, operations, useAuthority, governance, lifecycle);
            var services = new ConnectedServiceManagementService(store, operations, useAuthority, [], null!, null!, access.Object, clock, context);
            var availability = new StorageTypeAvailabilityProvider(store, context);
            var storageTypes = new StorageTypeManagementService(store, operations, useAuthority, governance, availability, context, access.Object, context, lifecycle);
            var storages = new StorageManagementService(store, operations, useAuthority, access.Object, services, availability, [], context,
                permissions.Object, platform.Object, clock, lifecycle: lifecycle);
            IBootstrapResourceHandler handler = storage ? new StorageTypeBootstrapResourceHandler(storageTypes) : new ConnectedServiceTypeBootstrapResourceHandler(types);
            var bootstrap = new DeclarativeBootstrapService(new ConfigurationBuilder().Build(), composition.Catalog,
                [handler], NullLogger<DeclarativeBootstrapService>.Instance,
                governance: governance, compositions: composition.Loader, managedTypes: managed);
            return (new(composition.Catalog, null!, bootstrap, identity, platform.Object, context, store, audit, clock, new(),
                planDependencyReader: resolver, managedTypes: managed, resourceLifecycle: lifecycleService, lifecycleState: lifecycle,
                lifecycleIdentities: native, lifecycleImpact: graph, planGovernance: governance), services, types, storages, storageTypes, lifecycle, composition);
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
