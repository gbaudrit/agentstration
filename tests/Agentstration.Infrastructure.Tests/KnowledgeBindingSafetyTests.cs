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
public sealed partial class KnowledgeBindingSafetyTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Instance;
    private static readonly ResourceNamespace Namespace = ResourceNamespace.Default;
    private static readonly StoreBindingPolicy Shared = new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None);

    [TestMethod]
    public async Task TwoInitiatorsShareOnlyBorrowedDocumentationAndKeepTheirOwnPreferences()
    {
        var fixture = new Fixture();
        var profile = await fixture.PublishAsync("1.0.0");
        var common = await fixture.Allocations.ResolveManualAsync(new(Guid.NewGuid(), "Common", Profile: profile, ScopeRef: Scope), default);
        var target = new BorrowedStoreReference(new(Scope, Namespace, common.Kind, common.Name), common.Uid);
        fixture.Provider.Invocations.Clear();
        var policy = Shared with { Isolation = InitiatorIsolationMode.PerInitiatorIdentity };
        var definition = await fixture.Definitions.CreateAsync(new("guide", new("Guide",
            [new("docs", "Documentation", true, new([])), new("prefs", "Preferences", true, new([], policy.Isolation))]), Scope), default);
        var version = (await fixture.Definitions.PublishAsync(new(Scope, Namespace, KnowledgeKinds.Knowledge, "guide"),
            "1.0.0", definition.ETag, default)).Value;
        var docs = new KnowledgeUnitBinding(version.Units[0].Uid, [], ExistingStore: target, StorePolicy: Shared);
        var prefs = new KnowledgeUnitBinding(version.Units[1].Uid, [], StoreProfile: profile, StorePolicy: policy);
        var selection = new KnowledgeBindingDefinition(KnowledgeDefinitionService.Reference(version), policy, [docs, prefs]);
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() => fixture.Bindings.CreateAsync(new("invalid",
            selection with { Units = [docs, docs with { UnitUid = prefs.UnitUid }] }, Scope), default));
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() => fixture.Bindings.CreateAsync(new("private",
            selection with { Policy = policy with { Visibility = StoreVisibility.Private } }, Scope), default));
        fixture.Provider.VerifyNoOtherCalls();

        var binding = (await fixture.Bindings.CreateAsync(new("guide-local", selection, Scope), default)).Value;
        var alice = new InitiatorIdentity(InitiatorKind.User, Guid.NewGuid());
        var first = await ResolveAsync(alice);
        var second = await ResolveAsync(new(InitiatorKind.User, Guid.NewGuid()));
        var again = await ResolveAsync(alice);
        Assert.AreEqual(first.Uid, again.Uid);
        Assert.AreNotEqual(first.Uid, second.Uid);
        foreach (var instance in new[] { first, second, again })
        {
            Assert.AreEqual(ProvisioningState.Succeeded, instance.Status.ProvisioningState);
            Assert.AreEqual(target, instance.Units.Single(unit => unit.UnitUid == docs.UnitUid).Store);
            Assert.IsNotNull(Preferences(instance));
        }
        Assert.AreNotEqual(Preferences(first), Preferences(second));
        Assert.AreEqual(Preferences(first), Preferences(again));
        fixture.Provider.Verify(provider => provider.EnsureAsync(It.IsAny<InstallationUid>(),
            It.Is<StoreResource>(store => store.Uid != common.Uid), It.IsAny<StoreProfileSnapshot>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
        fixture.Provider.VerifyNoOtherCalls();

        BorrowedStoreReference? Preferences(KnowledgeInstanceResource instance) =>
            instance.Units.Single(unit => unit.UnitUid == prefs.UnitUid).Store;

        Task<KnowledgeInstanceResource> ResolveAsync(InitiatorIdentity user) =>
            fixture.Instances.ResolveAsync(binding, Scope, user, new(InitiatorKind.User, Guid.NewGuid()), [], false, default);
    }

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
    [DataRow(true)]
    [DataRow(false)]
    public async Task BorrowedProfileAdoptionRequiresAnExplicitDecisionAndUpdatesTheExactEvidence(bool byInstance)
    {
        var fixture = new Fixture();
        var initial = await fixture.PublishAsync("1.0.0");
        var next = await fixture.PublishAsync("2.0.0");
        var common = await fixture.Allocations.ResolveManualAsync(new(Guid.NewGuid(), "Common", Profile: initial, ScopeRef: Scope), default);
        var target = new BorrowedStoreReference(new(Scope, Namespace, common.Kind, common.Name), common.Uid);
        var binding = (await fixture.BindAsync(null, target)).Value;
        var initiator = new InitiatorIdentity(InitiatorKind.User, Guid.NewGuid());
        var occurrence = new InitiatorRun(InitiatorKind.User, Guid.NewGuid());
        var borrowed = await fixture.Instances.ResolveAsync(binding, Scope, initiator, occurrence, [], false, default);
        Assert.AreEqual(initial, borrowed.Units.Single().StoreProfile);
        var store = await fixture.Stores.GetAsync(Scope, Namespace, common.Name, default);
        await fixture.Stores.AdoptProfileAsync(Scope, Namespace, common.Name, next, store.ETag, default);
        var failure = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            fixture.Instances.ResolveAsync(binding, Scope, initiator, occurrence, [], false, default));
        Assert.AreEqual("knowledge_instance_adoption_required", failure.Code);
        var before = await fixture.Instances.GetForAdoptionAsync(borrowed.Binding, borrowed.Name, default);
        var adopted = byInstance
            ? (await fixture.Instances.AdoptAsync(borrowed.Binding, borrowed.Name, before.ETag, default)).Value
            : await fixture.Instances.ResolveAsync(binding, Scope, initiator, occurrence, [], true, default);
        Assert.AreEqual(borrowed.Uid, adopted.Uid);
        Assert.AreEqual(target, adopted.Units.Single().Store);
        Assert.AreEqual(next, KnowledgeInstanceService.View(adopted).Units.Single().StoreProfile);
        var again = await fixture.Instances.ResolveAsync(binding, Scope, initiator, occurrence, [], false, default);
        Assert.AreEqual(next, again.Units.Single().StoreProfile);
        Assert.AreEqual(1, (await fixture.Retirement.PreviewAsync(target.Address, default)).ActiveReferences);
    }

    [TestMethod]
    public async Task InterruptedAdoptionRetainsTheOldStoreUntilTheReplacementIsReadyAndReleasesItOnRetry()
    {
        var fixture = new Fixture();
        var profile = await fixture.PublishAsync("1.0.0");
        var common = await fixture.Allocations.ResolveManualAsync(new(Guid.NewGuid(), "Common", Profile: profile, ScopeRef: Scope), default);
        var target = new BorrowedStoreReference(new(Scope, Namespace, common.Kind, common.Name), common.Uid);
        var original = await fixture.BindAsync(null, target);
        var initiator = new InitiatorIdentity(InitiatorKind.User, Guid.NewGuid());
        var occurrence = new InitiatorRun(InitiatorKind.User, Guid.NewGuid());
        var instance = await fixture.Instances.ResolveAsync(original.Value, Scope, initiator, occurrence, [], false, default);
        var address = new ScopedResourceAddress(Scope, Namespace, KnowledgeKinds.Knowledge, "notes");
        var old = await fixture.Definitions.GetAsync(address, default);
        var edited = await fixture.Definitions.UpdateAsync(address,
            new("Next", [new("newdocs", "Replacement", true, new([]))]), old.ETag, default);
        var next = (await fixture.Definitions.PublishAsync(address, "2.0.0", edited.ETag, default)).Value;
        var changed = await fixture.Bindings.UpdateAsync(instance.Binding,
            new(KnowledgeDefinitionService.Reference(next), original.Value.Definition.Policy,
                [new(next.Units.Single().Uid, [], StoreProfile: profile, StorePolicy: Shared)]), original.ETag, default);
        fixture.Provider.SetupSequence(provider => provider.EnsureAsync(It.IsAny<InstallationUid>(), It.IsAny<StoreResource>(),
            It.IsAny<StoreProfileSnapshot>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException()).ReturnsAsync(StoreAllocationObservation.Ready);
        await Assert.ThrowsExactlyAsync<TimeoutException>(() =>
            fixture.Instances.ResolveAsync(changed.Value, Scope, initiator, occurrence, [], true, default));
        var pending = await fixture.Instances.ResolveAsync(changed.Value, Scope, initiator, occurrence, [], false, default);
        Assert.AreEqual(ProvisioningState.Accepted, pending.Status.ProvisioningState);
        Assert.AreEqual(target, pending.PendingReferenceReleases.Single());
        Assert.AreEqual(1, (await fixture.Retirement.PreviewAsync(target.Address, default)).ActiveReferences);

        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        var again = await fixture.Instances.ResolveAsync(changed.Value, Scope, initiator, occurrence, [], false, default);
        Assert.AreEqual(instance.Uid, again.Uid);
        Assert.AreEqual(ProvisioningState.Succeeded, again.Status.ProvisioningState);
        Assert.AreNotEqual(target, again.Units.Single().Store);
        Assert.IsEmpty(again.PendingReferenceReleases);
        Assert.AreEqual(0, (await fixture.Retirement.PreviewAsync(target.Address, default)).ActiveReferences);

        // A delayed cleanup from the same retry must not withdraw a reference established later.
        await fixture.Retirement.RetainReferenceAsync(target, Scope,
            new(again.Uid, null) { BindingGeneration = again.BindingGeneration + 1 }, default);
        await fixture.Retirement.ReleaseReferenceAsync(target, again.Uid, again.BindingGeneration, default);
        Assert.AreEqual(1, (await fixture.Retirement.PreviewAsync(target.Address, default)).ActiveReferences);
    }

    [TestMethod]
    public async Task ExpiryRejectsPrivateAdmissionsAndPreservesOnlyTheAlreadyAdmittedExecution()
    {
        var fixture = new Fixture();
        var profile = await fixture.PublishAsync("1.0.0");
        var policy = Shared with
        {
            Visibility = StoreVisibility.Private,
            RetireOnExpiry = true,
            RetainUntil = fixture.Clock.GetUtcNow().AddMinutes(1),
            MinimumRemoval = StoreDeletionGuarantee.ActiveData
        };
        var binding = new StoreBindingSelection(null, profile, policy);
        var owner = new StoreBindingResolutionContext(new(AgentResourceKinds.Agent, Guid.NewGuid()), Guid.NewGuid(), [],
            new(InitiatorKind.User, Guid.NewGuid()), new(InitiatorKind.User, Guid.NewGuid()));
        var store = await fixture.Allocations.ResolveAsync(binding, Scope, Namespace, owner, "Private", default);
        var target = new BorrowedStoreReference(new(Scope, Namespace, store.Kind, store.Name), store.Uid);
        var admitted = new StoreUseLease(Guid.NewGuid(), null) { ExecutionScope = Scope };
        await fixture.Retirement.AcquireUseAsync(target, Scope, admitted, default);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        var later = admitted with { GrantUid = Guid.NewGuid() };
        await Assert.ThrowsExactlyAsync<StoreException>(() => fixture.Allocations.PreviewAsync(binding, Scope, Namespace, owner, default));
        await Assert.ThrowsExactlyAsync<StoreException>(() => fixture.Allocations.ResolveAsync(binding, Scope, Namespace, owner, "Private", default));
        var failure = await Assert.ThrowsExactlyAsync<StoreException>(() => fixture.Retirement.AcquireUseAsync(target, Scope, later, default));
        Assert.AreEqual("store_retention_expired", failure.Code);
        var read = new StoreUseLease(Guid.NewGuid(), fixture.Clock.GetUtcNow().AddMinutes(1));
        await Assert.ThrowsExactlyAsync<StoreException>(() => fixture.Retirement.AcquireUseAsync(target, Scope, read, later, default));

        await fixture.Allocations.PreviewAsync(binding, Scope, Namespace, owner, admitted, default);
        await fixture.Retirement.AcquireUseAsync(target, Scope, admitted, default);
        await fixture.Retirement.AcquireUseAsync(target, Scope, read, admitted, default);
        Assert.AreEqual(2, (await fixture.Retirement.PreviewAsync(target.Address, default)).ActiveReferences);
        await fixture.Retirement.ReleaseUseAsync(target, read.GrantUid, default);
        await fixture.Retirement.ReleaseUseAsync(target, admitted.GrantUid, default);
        await Assert.ThrowsExactlyAsync<StoreException>(() => fixture.Retirement.AcquireUseAsync(target, Scope, read, admitted, default));
        Assert.IsTrue((await fixture.Retirement.PreviewAsync(target.Address, default)).CanRetire);
    }

    [TestMethod]
    public async Task SharedStoreExpiryBoundsBorrowersAndRejectsAnIndefiniteReferenceAfterExpiry()
    {
        var fixture = new Fixture();
        var profile = await fixture.PublishAsync("1.0.0");
        var policy = Shared with
        {
            RetireOnExpiry = true,
            RetainUntil = fixture.Clock.GetUtcNow().AddMinutes(1),
            MinimumRemoval = StoreDeletionGuarantee.ActiveData
        };
        var owner = new StoreBindingResolutionContext(new(KnowledgeKinds.Binding, Guid.NewGuid()), Guid.NewGuid(), [],
            new(InitiatorKind.User, Guid.NewGuid()), new(InitiatorKind.User, Guid.NewGuid()));
        var store = await fixture.Allocations.ResolveAsync(new(null, profile, policy), Scope, Namespace, owner, "Shared", default);
        var target = new BorrowedStoreReference(new(Scope, Namespace, store.Kind, store.Name), store.Uid);
        var binding = (await fixture.BindAsync(null, target)).Value;
        var initiator = new InitiatorIdentity(InitiatorKind.User, Guid.NewGuid());
        await fixture.Instances.ResolveAsync(binding, Scope, initiator, new(InitiatorKind.User, Guid.NewGuid()), [], false, default);
        var held = (await fixture.Stores.GetAsync(Scope, Namespace, store.Name, default)).Value;
        Assert.AreEqual(policy.RetainUntil, held.Provisioning!.RetainedReferences.Single().ExpiresAt);
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        var refused = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            fixture.Instances.ResolveAsync(binding, Scope, initiator, new(InitiatorKind.User, Guid.NewGuid()), [], false, default));
        Assert.AreEqual("store_retention_expired", refused.Code);
        await Assert.ThrowsExactlyAsync<StoreException>(() =>
            fixture.Retirement.RetainReferenceAsync(target, Scope, new(Guid.NewGuid(), null), default));
        Assert.IsTrue((await fixture.Retirement.PreviewAsync(target.Address, default)).CanRetire);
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
    public async Task PrivateTriggerMemoryPartitionsOccurrencesAndRequiresExplicitProfileAdoption()
    {
        var fixture = new Fixture();
        var profile = await fixture.PublishAsync("1.0.0");
        var next = await fixture.PublishAsync("2.0.0");
        var trigger = new InitiatorIdentity(InitiatorKind.Trigger, Guid.NewGuid());
        var first = new StoreBindingResolutionContext(new(AgentResourceKinds.Agent, Guid.NewGuid()), Guid.NewGuid(), [],
            trigger, new(InitiatorKind.Trigger, Guid.NewGuid()));
        var other = first with { Occurrence = new(InitiatorKind.Trigger, Guid.NewGuid()) };
        var durable = new StoreBindingSelection(null, profile,
            new(StoreVisibility.Private, StoreLifetime.Durable, InitiatorIsolationMode.PerInitiatorIdentity));
        var independent = durable with { Policy = durable.Policy with { Isolation = InitiatorIsolationMode.PerInitiatorRun } };
        var shared = await ResolveAsync(durable, first);
        Assert.AreEqual(shared.Uid, (await ResolveAsync(durable, other)).Uid);
        var original = await ResolveAsync(independent, first);
        var separate = await ResolveAsync(independent, other);
        Assert.AreNotEqual(original.Uid, separate.Uid);
        Assert.AreEqual(original.Uid, (await ResolveAsync(independent, first)).Uid);
        var borrowed = new BorrowedStoreReference(new(Scope, Namespace, original.Kind, original.Name), original.Uid);
        var mismatch = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            ResolveAsync(new(borrowed, null, independent.Policy), other));
        Assert.AreEqual("store_binding_partition_mismatch", mismatch.Code);
        var updated = durable with { Profile = next };
        var conflict = await Assert.ThrowsExactlyAsync<StoreException>(() => ResolveAsync(updated, first));
        Assert.AreEqual("store_binding_conflict", conflict.Code);
        var stored = await fixture.Stores.GetAsync(Scope, Namespace, shared.Name, default);
        await fixture.Stores.AdoptProfileAsync(Scope, Namespace, shared.Name, next, stored.ETag, default);
        Assert.AreEqual(shared.Uid, (await ResolveAsync(updated, other)).Uid);
        fixture.Provider.Verify(provider => provider.EnsureAsync(It.IsAny<InstallationUid>(), It.IsAny<StoreResource>(),
            It.IsAny<StoreProfileSnapshot>(), It.IsAny<CancellationToken>()), Times.Exactly(3));

        Task<StoreResource> ResolveAsync(StoreBindingSelection selection, StoreBindingResolutionContext context) =>
            fixture.Allocations.ResolveAsync(selection, Scope, Namespace, context, "Notes", default);
    }

    [TestMethod]
    public async Task UnboundOptionalKnowledgeContributesNothingAndCannotCarryASelection()
    {
        var fixture = new Fixture();
        var optional = new RuntimeKnowledgeRequirement("support", false, null);
        var preview = await PreviewAsync(optional);
        Assert.IsEmpty(preview.KnowledgeTools);
        Assert.IsEmpty(preview.MandatoryContextProviders);
        foreach (var invalid in new[]
        {
            optional with { Required = true },
            optional with { Operations = [new(Guid.NewGuid(), "recall")] },
            optional with { ContextProviders = ["context"] }
        })
        {
            var failure = await Assert.ThrowsExactlyAsync<AgentDefinitionValidationException>(() => PreviewAsync(invalid));
            Assert.AreEqual("agent_knowledge_invalid", failure.Code);
        }
        fixture.Provider.VerifyNoOtherCalls();

        Task<AgentKnowledgePreview> PreviewAsync(RuntimeKnowledgeRequirement requirement) =>
            fixture.Planning.PreviewAsync(Agent([requirement], []), Scope, [], default);
    }

    private static KnowledgeUnitToolContract Recall(StoreProfileVersionReference profile) =>
        new(
            new(new(Scope, Namespace, "Tool", "recall"), Guid.NewGuid(), 1,
                new(Scope, Namespace, "ToolProvider", "memory"), Guid.NewGuid(), 1, "recall"),
            "mapping", JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false }),
            JsonSerializer.SerializeToElement(new { type = "object", properties = new { text = new { type = "string" } } }),
            "Recall", "Read notes", true, profile, new(false, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)));

    [TestMethod]
    public async Task UnitQualifiedPreviewRejectsCollisionsBeforePublishingAndPreservesTheReviewedSuffix()
    {
        var operation = new StoreOperationRequirement("recall");
        var fixture = new Fixture(operation);
        var profile = await fixture.PublishAsync("1.0.0");
        var stored = await fixture.BindAsync(profile, unitCount: 2);
        var address = new ScopedResourceAddress(Scope, Namespace, stored.Value.Kind, stored.Value.Name);
        var source = new Mock<IKnowledgeUnitOperationTools>(MockBehavior.Strict);
        source.Setup(value => value.DescribeAsync(It.IsAny<KnowledgeBindingResource>(), It.IsAny<KnowledgeUnitBinding>(),
            operation, It.IsAny<CancellationToken>())).ReturnsAsync(Recall(profile));
        var offers = new KnowledgeToolOfferService(fixture.Bindings, source.Object, fixture, fixture.Resources, fixture.Clock);
        var proposal = await offers.PreviewAsync(address, default);
        var first = proposal.Operations.Single(item => item.UnitKey == "docs");
        var second = proposal.Operations.Single(item => item.UnitKey == "docs-area-1");
        Assert.AreEqual("docs_recall", first.QualifiedName);
        Assert.AreEqual("docs_area_1_recall", second.QualifiedName);
        Assert.AreNotEqual(first.UnitUid, second.UnitUid);
        Assert.IsFalse(KnowledgeToolNames.ValidSelection([("first-unit", "recall"), ("first.unit", "recall")]));

        var conflict = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            offers.PublishAsync(address, new(proposal.Digest,
                [new(first.UnitUid, operation, "AREA_1_recall"), new(second.UnitUid, operation)]), stored.ETag, default));
        Assert.AreEqual("knowledge_tool_offer_invalid", conflict.Code);
        Assert.IsEmpty((await fixture.Bindings.GetAsync(address, default)).Value.ToolOfferPublications);

        var publication = await offers.PublishAsync(address, new(proposal.Digest,
            [new(first.UnitUid, operation), new(second.UnitUid, operation)]), stored.ETag, default);
        Assert.IsTrue(publication.Operations.All(item => item.Name == "recall" && item.QualifiedName is null));
        var requirement = new RuntimeKnowledgeRequirement("support", true, new(address, stored.Value.Uid),
            ToolOfferDigest: publication.Digest, Operations: [new(first.UnitUid, "recall"), new(second.UnitUid, "recall")]);
        var preview = await fixture.Planning.PreviewAsync(Agent([requirement], []), Scope, [], default);
        CollectionAssert.AreEquivalent(new[] { "support_docs_recall", "support_docs_area_1_recall" },
            preview.KnowledgeTools.Select(tool => tool.Name).ToArray());
        fixture.Provider.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task OptionalKnowledgeRequiresItsSelectedContextWithoutGrantingTheSourceTool()
    {
        var fixture = new Fixture(new StoreOperationRequirement("recall"));
        var profile = await fixture.PublishAsync("1.0.0");
        var stored = await fixture.BindAsync(profile);
        var address = new ScopedResourceAddress(Scope, Namespace, stored.Value.Kind, stored.Value.Name);
        var unit = stored.Value.Definition.Units.Single();
        var operation = unit.Operations.Single();
        var contract = Recall(profile);
        var source = new Mock<IKnowledgeUnitOperationTools>(MockBehavior.Strict);
        source.Setup(value => value.DescribeAsync(It.IsAny<KnowledgeBindingResource>(), unit, operation, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => contract);
        var contexts = new KnowledgeContextProviderService(fixture.Bindings, source.Object, fixture, fixture.Resources, fixture.Clock);
        var definition = new KnowledgeContextProviderDefinition("notes", unit.UnitUid, operation,
            JsonSerializer.SerializeToElement(new { }), "/text", 20);
        foreach (var invalid in new[]
        {
            definition with { Operation = new("store.ensure", "asc.store/1", "1.0.0") },
            definition with { Operation = new("retain") },
            definition with { UnitUid = Guid.NewGuid() },
            definition with { MaximumBytes = 0 },
            definition with { MaximumBytes = 65_537 }
        })
        {
            var rejected = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
                contexts.PublishAsync(address, invalid, stored.ETag, default));
            Assert.AreEqual("knowledge_context_provider_invalid", rejected.Code);
        }
        source.VerifyNoOtherCalls();
        var context = await contexts.PublishAsync(address, definition, stored.ETag, default);
        var published = (await fixture.Bindings.GetAsync(address, default)).Value;
        Assert.AreEqual(context, await contexts.ResolveAsync(published, context.Digest, default));
        Assert.IsTrue(context.Source.RequiresApproval);
        var selected = new RuntimeKnowledgeRequirement("support", false, new(address, published.Uid), ContextProviders: [context.Digest]);
        var preview = await fixture.Planning.PreviewAsync(Agent([selected], []), Scope, [], default);
        Assert.AreEqual("support/notes", preview.MandatoryContextProviders.Single());
        Assert.IsEmpty(preview.KnowledgeTools);

        var offers = new KnowledgeToolOfferService(fixture.Bindings, source.Object, fixture, fixture.Resources, fixture.Clock);
        var proposal = await offers.PreviewAsync(address, default);
        var offer = await offers.PublishAsync(address, new(proposal.Digest, [new(unit.UnitUid, operation)]),
            (await fixture.Bindings.GetAsync(address, default)).ETag, default);
        var unchanged = await fixture.Planning.PreviewAsync(Agent([selected], []), Scope, [], default);
        Assert.IsEmpty(unchanged.KnowledgeTools);
        var callable = selected with { ToolOfferDigest = offer.Digest, Operations = [new(unit.UnitUid, "recall")] };
        var agent = Agent([callable], []);
        var expanded = await fixture.Planning.PreviewAsync(agent, Scope, [], default);
        Assert.AreEqual("support_docs_recall", expanded.KnowledgeTools.Single().Name);
        var collision = await Assert.ThrowsExactlyAsync<AgentDefinitionValidationException>(() =>
            fixture.Planning.PreviewAsync(agent, Scope, ["SUPPORT_docs_recall"], default));
        Assert.AreEqual("agent_tool_name_collision", collision.Code);

        var duplicate = selected with { ContextProviders = [context.Digest, context.Digest] };
        await Assert.ThrowsExactlyAsync<AgentDefinitionValidationException>(() =>
            fixture.Planning.PreviewAsync(Agent([duplicate], []), Scope, [], default));
        contract = contract with { MappingDigest = "revised" };
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            contexts.ResolveAsync(published, context.Digest, default));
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
        var handler = new KnowledgeBindingBootstrapResourceHandler(fixture.Definitions, fixture.Bindings, null!, fixture.Profiles, fixture.Resources, null!, null!, null!, null!, null!);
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

    [TestMethod]
    [DataRow(null, InitiatorIsolationMode.None)]
    [DataRow(null, InitiatorIsolationMode.PerInitiatorIdentity)]
    [DataRow(null, InitiatorIsolationMode.PerInitiatorRun)]
    [DataRow(LogicalContextKind.Interaction, InitiatorIsolationMode.None)]
    [DataRow(LogicalContextKind.Interaction, InitiatorIsolationMode.PerInitiatorIdentity)]
    [DataRow(LogicalContextKind.Interaction, InitiatorIsolationMode.PerInitiatorRun)]
    [DataRow(LogicalContextKind.Work, InitiatorIsolationMode.None)]
    [DataRow(LogicalContextKind.Work, InitiatorIsolationMode.PerInitiatorIdentity)]
    [DataRow(LogicalContextKind.Work, InitiatorIsolationMode.PerInitiatorRun)]
    [DataRow(LogicalContextKind.FlowRun, InitiatorIsolationMode.None)]
    [DataRow(LogicalContextKind.FlowRun, InitiatorIsolationMode.PerInitiatorIdentity)]
    [DataRow(LogicalContextKind.FlowRun, InitiatorIsolationMode.PerInitiatorRun)]
    [DataRow(LogicalContextKind.RuntimeRun, InitiatorIsolationMode.None)]
    [DataRow(LogicalContextKind.RuntimeRun, InitiatorIsolationMode.PerInitiatorIdentity)]
    [DataRow(LogicalContextKind.RuntimeRun, InitiatorIsolationMode.PerInitiatorRun)]
    public async Task SharedKnowledgeAndItsStoreResolveOnlyTheSelectedPartition(
        LogicalContextKind? kind, InitiatorIsolationMode isolation)
    {
        var fixture = new Fixture();
        var profile = await fixture.PublishAsync("1.0.0");
        var policy = Shared with
        {
            Lifetime = kind is null ? StoreLifetime.Durable : StoreLifetime.Contextual,
            ContextScope = kind,
            Isolation = isolation
        };
        var binding = (await fixture.BindAsync(profile, instancePolicy: policy)).Value;
        var initiator = new InitiatorIdentity(InitiatorKind.User, Guid.NewGuid());
        var occurrence = new InitiatorRun(InitiatorKind.User, Guid.NewGuid());
        LogicalContextIdentity[] context = kind is { } contextual ? [new(contextual, Guid.NewGuid())] : [];

        var original = await fixture.Instances.ResolveAsync(binding, Scope, initiator, occurrence, context, false, default);
        var repeated = await fixture.Instances.ResolveAsync(binding, Scope, initiator, occurrence, context, false, default);
        Assert.AreEqual(ProvisioningState.Succeeded, original.Status.ProvisioningState);
        Assert.AreEqual(original.Uid, repeated.Uid);
        Assert.AreEqual(original.Units.Single().Store, repeated.Units.Single().Store);
        Assert.IsNotNull(original.Units.Single().Store);

        var changedInitiator = await fixture.Instances.ResolveAsync(binding, Scope, initiator with { Uid = Guid.NewGuid() },
            occurrence, context, false, default);
        var changedRun = await fixture.Instances.ResolveAsync(binding, Scope, initiator,
            occurrence with { Uid = Guid.NewGuid() }, context, false, default);
        AssertPartition(changedInitiator, isolation == InitiatorIsolationMode.PerInitiatorIdentity);
        AssertPartition(changedRun, isolation == InitiatorIsolationMode.PerInitiatorRun);
        if (kind is { } contextKind)
        {
            var changedContext = await fixture.Instances.ResolveAsync(binding, Scope, initiator, occurrence,
                [new(contextKind, Guid.NewGuid())], false, default);
            AssertPartition(changedContext, separate: true);
        }

        void AssertPartition(KnowledgeInstanceResource resolved, bool separate)
        {
            Assert.AreEqual(separate, resolved.Uid != original.Uid);
            Assert.AreEqual(separate, resolved.Units.Single().Store != original.Units.Single().Store);
        }
    }

    [TestMethod]
    public async Task RequiredUnitsReuseReservationsAfterOneProviderReplyIsLost()
    {
        var fixture = new Fixture();
        var profile = await fixture.PublishAsync("1.0.0");
        var binding = (await fixture.BindAsync(profile, unitCount: 2)).Value;
        var attempts = new List<Guid>();
        fixture.Provider.Setup(provider => provider.EnsureAsync(It.IsAny<InstallationUid>(), It.IsAny<StoreResource>(),
            It.IsAny<StoreProfileSnapshot>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InstallationUid _, StoreResource store, StoreProfileSnapshot _, CancellationToken _) =>
            {
                attempts.Add(store.Uid);
                return attempts.Count == 2 ? StoreAllocationObservation.Uncertain : StoreAllocationObservation.Ready;
            });
        var initiator = new InitiatorIdentity(InitiatorKind.User, Guid.NewGuid());
        var occurrence = new InitiatorRun(InitiatorKind.User, Guid.NewGuid());

        var partial = await fixture.Instances.ResolveAsync(binding, Scope, initiator, occurrence, [], false, default);
        Assert.AreEqual(ProvisioningState.Accepted, partial.Status.ProvisioningState);
        Assert.HasCount(1, partial.Units.Where(unit => unit.Ready).ToArray());
        var ready = partial.Units.Single(unit => unit.Ready).Store;
        var pending = partial.Units.Single(unit => !unit.Ready).Store;
        Assert.IsNotNull(ready);
        Assert.IsNotNull(pending);
        Assert.AreNotEqual(ready.Uid, pending.Uid);
        fixture.Clock.Advance(TimeSpan.FromSeconds(3));

        var completed = await fixture.Instances.ResolveAsync(binding, Scope, initiator, occurrence, [], false, default);
        Assert.AreEqual(partial.Uid, completed.Uid);
        Assert.AreEqual(ProvisioningState.Succeeded, completed.Status.ProvisioningState);
        Assert.IsTrue(completed.Units.All(unit => unit.Ready));
        CollectionAssert.AreEqual(new[] { ready.Uid, pending.Uid, pending.Uid }, attempts);
        CollectionAssert.AreEqual(partial.Units.Select(unit => unit.Store).ToArray(), completed.Units.Select(unit => unit.Store).ToArray());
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
        public CurrentRequestContext Context { get; } = new();
        public IInstallationIdentity Installation { get; }
        public IResourceAccessPolicyService Access { get; }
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
        private readonly StoreOperationRequirement[] operations;
        private readonly StoreOperationRequirement[] selected;

        public Fixture(params StoreOperationRequirement[] unitOperations)
        {
            selected = unitOperations;
            operations = [new("store.ensure", "asc.store/1", "1.0.0"), new("store.delete", "asc.store/1", "1.0.0"), .. selected];
            var context = Context;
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
            Retirement = new(Stores, Profiles, identities.Object, this, access.Object, Resources, context, Provider.Object, Clock,
                new ResourceGovernanceContext());
            Access = access.Object;
            Installation = identities.Object;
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

        public async Task<StoredResource<KnowledgeBindingResource>> BindAsync(StoreProfileVersionReference? profile,
            BorrowedStoreReference? existing = null, StoreBindingPolicy? instancePolicy = null, int unitCount = 1)
        {
            var policy = instancePolicy ?? Shared with
            { Isolation = existing is null ? InitiatorIsolationMode.PerInitiatorIdentity : InitiatorIsolationMode.PerInitiatorRun };
            var units = Enumerable.Range(0, unitCount).Select(index => new KnowledgeUnitDefinition(
                index == 0 ? "docs" : $"docs-area-{index}", "Documents", true, new(selected))).ToArray();
            var knowledge = await Definitions.CreateAsync(new("notes", new("Notes", units), Scope), default);
            var version = (await Definitions.PublishAsync(new(Scope, Namespace, KnowledgeKinds.Knowledge, "notes"), "1.0.0", knowledge.ETag, default)).Value;
            return await Bindings.CreateAsync(new("notes", new(KnowledgeDefinitionService.Reference(version), policy,
                version.Units.Select(unit => new KnowledgeUnitBinding(unit.Uid, selected, ExistingStore: existing, StoreProfile: profile,
                    StorePolicy: existing is null ? policy : Shared)).ToArray()), Scope), default);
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
