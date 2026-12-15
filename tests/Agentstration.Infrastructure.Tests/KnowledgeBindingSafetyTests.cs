using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Identity;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class KnowledgeBindingSafetyTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Instance;
    private static readonly ResourceNamespace Namespace = ResourceNamespace.Default;
    private static readonly StoreBindingPolicy Shared = new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);

    [TestMethod]
    public async Task RetainedBorrowersLeaveUseSlotsAvailableAndProtectTheStoreAlongsideSuspendedRuns()
    {
        var fixture = new Fixture();
        var profile = await fixture.PublishAsync("1.0.0");
        var store = await fixture.Allocations.ResolveManualAsync(new(Guid.NewGuid(), "Common", Profile: profile, ScopeRef: Scope), default);
        var target = new BorrowedStoreReference(new(Scope, Namespace, store.Kind, store.Name), store.Uid);
        var references = Enumerable.Range(0, 511).Select(_ => new StoreUseReference(Guid.NewGuid(), null)).ToArray();
        foreach (var reference in references)
            await fixture.Retirement.RetainReferenceAsync(target, Scope, reference, default);
        await fixture.Retirement.RetainReferenceAsync(target, Scope, references[0], default);
        var binding = (await fixture.BindAsync(null, target)).Value;
        var borrower = await fixture.Instances.ResolveAsync(binding, Scope, new(InitiatorKind.User, Guid.NewGuid()),
            new(InitiatorKind.User, Guid.NewGuid()), [], false, default);
        Assert.AreEqual(target, borrower.Units.Single().Store);
        var read = new StoreUseLease(borrower.Uid, fixture.Clock.GetUtcNow().AddMinutes(1));
        await fixture.Retirement.AcquireUseAsync(target, Scope, read, default);
        var suspended = new StoreUseLease(Guid.NewGuid(), null) { ExecutionScope = ResourceScopeRef.Workspace(Guid.NewGuid()) };
        await fixture.Retirement.AcquireUseAsync(target, Scope, suspended, default);
        Assert.AreEqual(514, (await fixture.Retirement.PreviewAsync(target.Address, default)).ActiveReferences);
        await fixture.Retirement.ReleaseUseAsync(target, read.GrantUid, default);
        Assert.AreEqual(513, (await fixture.Retirement.PreviewAsync(target.Address, default)).ActiveReferences);
        var retained = await fixture.Stores.GetAsync(Scope, Namespace, store.Name, default);
        var refused = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            fixture.Retirement.RetireAsync(target.Address, retained.ETag, default));
        Assert.AreEqual("store_retirement_referenced", refused.Code);
        foreach (var reference in references)
            await fixture.Retirement.ReleaseReferenceAsync(target, reference.GrantUid, default);
        await fixture.Retirement.ReleaseReferenceAsync(target, borrower.Uid, default);
        var blocked = await fixture.Retirement.PreviewAsync(target.Address, default);
        Assert.AreEqual(1, blocked.ActiveReferences);
        Assert.IsFalse(blocked.CanRetire);
        await fixture.Retirement.ReleaseUseAsync(target, suspended.GrantUid, default);
        Assert.IsTrue((await fixture.Retirement.PreviewAsync(target.Address, default)).CanRetire);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TriggerAdoptionFollowsOnlyTheExistingStoresExplicitProfileAdoption(bool byInstance)
    {
        var fixture = new Fixture();
        var initial = await fixture.PublishAsync("1.0.0");
        var next = await fixture.PublishAsync("2.0.0");
        var trigger = new InitiatorIdentity(InitiatorKind.Trigger, Guid.NewGuid());
        var occurrence = new InitiatorRun(InitiatorKind.Trigger, Guid.NewGuid());
        var binding = await fixture.BindAsync(initial);
        var owner = new ScopedResourceAddress(Scope, Namespace, binding.Value.Kind, binding.Value.Name);
        var instance = await fixture.Instances.ResolveAsync(binding.Value, Scope, trigger, occurrence, [], false, default);
        var original = instance.Units.Single().Store!;
        var changed = await fixture.Bindings.UpdateAsync(owner, binding.Value.Definition with
        {
            Units = [binding.Value.Definition.Units.Single() with { StoreProfile = next }]
        }, binding.ETag, default);
        var before = await fixture.Instances.GetForAdoptionAsync(owner, instance.Name, default);
        var refused = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            fixture.Instances.AdoptAsync(owner, instance.Name, before.ETag, default));
        Assert.AreEqual("knowledge_instance_conflict", refused.Code);
        var store = await fixture.Stores.GetAsync(Scope, Namespace, original.Address.Name, default);
        var adopted = await fixture.Stores.AdoptProfileAsync(Scope, Namespace, store.Value.Name, next, store.ETag, default);

        // A replacement under the same name must not satisfy the existing reservation.
        fixture.Resources.Add(adopted.Value with { Uid = Guid.NewGuid() });
        var redirected = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(AdoptAsync);
        Assert.AreEqual("knowledge_instance_conflict", redirected.Code);
        fixture.Resources.Add(adopted.Value);
        var updated = await AdoptAsync();
        Assert.AreEqual(instance.Uid, updated.Uid);
        Assert.AreEqual(original, updated.Units.Single().Store);
        Assert.AreEqual(next, updated.Units.Single().StoreProfile);
        var again = await fixture.Instances.ResolveAsync(changed.Value, Scope, trigger, new(InitiatorKind.Trigger, Guid.NewGuid()), [], false, default);
        Assert.AreEqual(updated.Uid, again.Uid);
        Assert.AreEqual(original, again.Units.Single().Store);
        fixture.Provider.Verify(provider => provider.EnsureAsync(It.IsAny<InstallationUid>(), It.IsAny<StoreResource>(),
            It.IsAny<StoreProfileSnapshot>(), It.IsAny<CancellationToken>()), Times.Once());

        async Task<KnowledgeInstanceResource> AdoptAsync() => byInstance
            ? (await fixture.Instances.AdoptAsync(owner, instance.Name, before.ETag, default)).Value
            : await fixture.Instances.ResolveAsync(changed.Value, Scope, trigger, occurrence, [], true, default);
    }

    [TestMethod]
    public async Task OptionalUnboundKnowledgeCannotAnchorPrivateMemoryInPreview()
    {
        var fixture = new Fixture();
        var profile = await fixture.PublishAsync("1.0.0");
        var requirement = new AgentPrivateStoreRequirement(Guid.NewGuid(), "notes",
            new(null, profile, Shared with { Visibility = StoreVisibility.Private }), [], "support");
        var agent = Agent([new("support", false, null)], [requirement]);
        var failure = await Assert.ThrowsExactlyAsync<AgentDefinitionValidationException>(() =>
            fixture.Planning.PreviewAsync(agent, Scope, [], default));
        Assert.AreEqual("agent_private_store_invalid", failure.Code);
        var standalone = Agent(agent.Definition.Knowledge, [requirement with { KnowledgeKey = null }]);
        var preview = await fixture.Planning.PreviewAsync(standalone, Scope, [], default);
        Assert.IsEmpty(preview.KnowledgeTools);
        fixture.Provider.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task ProviderLimitAppliesToTheCombinedPlanBeforeProvisioning()
    {
        var fixture = new Fixture();
        var binding = (await fixture.BindAsync(await fixture.PublishAsync("1.0.0"))).Value;
        var unit = binding.Definition.Units.Single();
        var providers = Enumerable.Range(1, 11).Select(index => new KnowledgeContextProviderPublication(
            $"digest-{index}", binding.Generation, binding.Definition.Version,
            new($"context-{index}", unit.UnitUid, new("recall"), JsonSerializer.SerializeToElement(new { }), "/text", 256),
            null!, fixture.Clock.GetUtcNow())).ToArray();
        fixture.Resources.Add(binding with { ContextProviderPublications = providers });
        var target = new RuntimeBoundResourceReference(new(Scope, Namespace, binding.Kind, binding.Name), binding.Uid);
        var digests = providers.Select(item => item.Digest).ToArray();
        var selected = new RuntimeKnowledgeRequirement("first", true, target, ContextProviders: digests);
        var second = selected with { Key = "second" };
        var third = selected with { Key = "third" };
        var withinLimit = Agent([selected, second, third with { ContextProviders = digests[..10] }], []);
        var preview = await fixture.Planning.PreviewAsync(withinLimit, Scope, [], default);
        Assert.HasCount(RuntimeDeferredToolProtocol.MaximumCalls, preview.MandatoryContextProviders);
        var excessive = Agent([selected, second, third], []);
        var failure = await Assert.ThrowsExactlyAsync<AgentDefinitionValidationException>(() =>
            fixture.Planning.PreviewAsync(excessive, Scope, [], default));
        Assert.AreEqual("agent_knowledge_invalid", failure.Code);
        await Assert.ThrowsExactlyAsync<AgentDefinitionValidationException>(() =>
            fixture.Planning.PlanAsync(excessive.Definition.Knowledge, Scope, [], default));
        fixture.Provider.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("bad alias")]
    [DataRow("list")]
    public async Task BootstrapRejectsInvalidOrCollidingUnitAliasesBeforeCreatingABinding(string alias)
    {
        var fixture = new Fixture();
        var handler = new KnowledgeBindingBootstrapResourceHandler(fixture.Definitions, fixture.Bindings, null!, fixture.Profiles, fixture.Resources);
        var read = new StoreOperationRequirement("read_text", "asc.content/1", "1.0.0");
        var list = new StoreOperationRequirement("list", "asc.content/1", "1.0.0");
        var document = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Binding,
            Metadata = new() { Name = "project" },
            Definition = JsonSerializer.SerializeToElement(new
            {
                knowledge = new { name = "project" },
                version = "1.0.0",
                policy = Shared,
                units = new[] { new { unit = "docs", operations = new[] { read, list }, storePolicy = Shared, existingStore = new { name = "documents" } } },
                toolOffers = new object[] { new { unit = "docs", operation = read, name = alias }, new { unit = "docs", operation = list } }
            }, JsonSerializerOptions.Web)
        };
        var operation = new BootstrapResourceOperationContext("knowledge", ".", BootstrapProfileScope.Instance);
        var planning = new BootstrapPlanningContext();
        var planError = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => handler.PlanAsync(document, operation, planning, default));
        var applyError = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => handler.ApplyAsync(document, operation, default));
        Assert.AreEqual("bootstrap_knowledge_binding_offered_name_invalid", planError.Message);
        Assert.AreEqual(planError.Message, applyError.Message);
        Assert.IsFalse(planning.Contains(document.Kind, document.Metadata.Name, Namespace.Value));
        Assert.AreEqual(0, fixture.Resources.Writes);
    }

    private static AgentResource Agent(IReadOnlyList<RuntimeKnowledgeRequirement> knowledge,
        IReadOnlyList<AgentPrivateStoreRequirement> stores) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            ScopeRef = Scope,
            Metadata = new() { Name = "helper" },
            Uid = Guid.NewGuid(),
            Definition = new() { DisplayName = "Helper", Instructions = "Use selected targets.", ModelProfile = new("test"), Knowledge = knowledge, PrivateStores = stores }
        };

    private sealed class Fixture : IResourceScopeOperations
    {
        public FakeTimeProvider Clock { get; } = new();
        public MemoryResourceStore Resources { get; }
        public Mock<IStoreAllocation> Provider { get; } = new(MockBehavior.Strict);
        public StoreProfileManagementService Profiles { get; }
        public StoreService Stores { get; }
        public StoreBindingService Allocations { get; }
        public StoreRetirementService Retirement { get; }
        public KnowledgeDefinitionService Definitions { get; }
        public KnowledgeBindingService Bindings { get; }
        public KnowledgeInstanceService Instances { get; }
        public AgentKnowledgeBindings Planning { get; }
        private readonly StorageRevisionReference storage = new(new(Scope, Namespace, StorageResourceKinds.Storage, "docs"), Guid.NewGuid(), 1, "digest");
        private readonly StoreTypeVersionReference storeType = new("test", "1.0.0", "version");
        private readonly StoreOperationRequirement[] operations = [new("store.ensure", "asc.store/1", "1.0.0"), new("store.delete", "asc.store/1", "1.0.0")];

        public Fixture()
        {
            var context = new CurrentRequestContext();
            Resources = new(context);
            var installation = new InstallationUid(Guid.NewGuid());
            var identities = new Mock<IInstallationIdentity>();
            identities.Setup(item => item.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(installation);
            var access = new Mock<IResourceAccessPolicyService>(MockBehavior.Strict);
            access.Setup(policy => policy.EvaluateAsync(It.IsAny<ResourceAccessIdentity>(), Scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
            var resolver = new Mock<IStorageResolver>(MockBehavior.Strict);
            var type = new StorageTypeReference
            {
                Type = new("local"),
                TypeUid = Guid.NewGuid(),
                Version = "1.0.0",
                SchemaDigest = "schema",
                ContractDigest = "contract"
            };
            var resolved = new ProtectedStorageContext(storage, type, null, null, default, default, [], new(), new(100, 100, 100));
            resolver.Setup(item => item.ResolveAsync(storage, It.IsAny<StorageResolutionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(resolved);
            var implementations = new Mock<IStoreProfileImplementationResolver>(MockBehavior.Strict);
            implementations.Setup(item => item.ValidateAsync(resolved, storeType, It.IsAny<JsonElement>(),
                It.IsAny<IReadOnlyList<StoreOperationRequirement>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StoreProfileImplementation(type, null, "schema", operations, StoreDeletionGuarantee.ActiveData));
            Provider.Setup(item => item.EnsureAsync(installation, It.IsAny<StoreResource>(), It.IsAny<StoreProfileSnapshot>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(StoreAllocationObservation.Ready);
            Profiles = new(Resources, this, access.Object, resolver.Object, null!, implementations.Object, Clock);
            Stores = new(Resources, this, null!, resolver.Object, access.Object, null!, [], Clock, profiles: Profiles);
            Allocations = new(identities.Object, Stores, Profiles, Resources, this, access.Object, Provider.Object, Clock);
            Retirement = new(Stores, Profiles, identities.Object, this, access.Object, Resources, context, Provider.Object, Clock);
            Definitions = new(Resources, this, access.Object, Clock);
            Bindings = new(Resources, this, access.Object, Definitions, Profiles);
            Instances = new(identities.Object, Resources, this, access.Object, context, Bindings, Allocations, Retirement, Clock);
            Planning = new(Bindings, access.Object, new(Profiles, Stores, access.Object, null!));
        }

        public async Task<StoreProfileVersionReference> PublishAsync(string version)
        {
            var saved = await Resources.GetExactAsync<StoreProfileDefinitionResource>(new(Scope, Namespace, StoreProfileKinds.Definition, "profile"), default)
                ?? await Profiles.CreateAsync(new("profile", new("Notes", storage, storeType, JsonSerializer.SerializeToElement(new { }), operations), Scope), default);
            var publication = await Profiles.PublishAsync(Scope, Namespace, saved.Value.Name, version, saved.ETag, default);
            return StoreProfileManagementService.Reference(publication.Value);
        }

        public async Task<StoredResource<KnowledgeBindingResource>> BindAsync(StoreProfileVersionReference? profile, BorrowedStoreReference? existing = null)
        {
            var policy = Shared with { Isolation = existing is null ? InitiatorIsolationMode.PerInitiatorIdentity : InitiatorIsolationMode.PerInitiatorRun };
            var knowledge = await Definitions.CreateAsync(new("notes", new("Notes", [new("docs", "Documents", true, new([]))]), Scope), default);
            var version = (await Definitions.PublishAsync(new(Scope, Namespace, KnowledgeKinds.Knowledge, "notes"), "1.0.0", knowledge.ETag, default)).Value;
            return await Bindings.CreateAsync(new("notes", new(KnowledgeDefinitionService.Reference(version), policy,
                [new(version.Units.Single().Uid, [], ExistingStore: existing, StoreProfile: profile, StorePolicy: existing is null ? policy : Shared)]), Scope), default);
        }

        public Task<T> WriteAsync<T>(Resource resource, ResourceScopeRef scopeRef, string permission,
            Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken) => operation(cancellationToken);
        public Task<T> WriteAsync<T>(string kind, ResourceScopeRef scopeRef, string permission,
            Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken) => operation(cancellationToken);
        public ResourceScopeRef DefaultScopeRef(string kind) => Scope;
        public ResourceScopeRef TargetScopeRef(ResourceScopeKind kind) => throw new NotSupportedException();
        public Task<IReadOnlyList<ResourceScopeTarget>> ListTargetsAsync(string kind, string permission,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
