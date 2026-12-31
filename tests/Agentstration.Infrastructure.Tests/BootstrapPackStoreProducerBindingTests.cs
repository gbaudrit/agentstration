using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapPackStoreProducerBindingTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Guid.Parse("26b85fc8-5af5-4db4-b156-045531668d2c"));
    private static readonly PackIdentity Identity = new("agentstration", "store-fixture");
    private static readonly string Digest = "sha256:" + new string('a', 64);
    private static readonly BootstrapPackProfilePin Pack = new(new(new(Identity, "1.0.0", Digest),
        new(Identity.Namespace, "fixture", "1.0.0"), "profiles/fixture.yaml"));
    private static readonly ScopedResourceAddress Store = new(Scope, Identity.Namespace, StoreResourceKinds.Store, "store");
    private static readonly ScopedResourceAddress Declaration = new(Scope, Identity.Namespace, StoreProducerBootstrapResourceHandler.ResourceKind, "producer");
    private static readonly Guid Actor = Guid.Parse("053694bb-1d62-47fb-a175-64c1dba84a19");

    [TestMethod]
    public void PlanRequiresOneStoreRootFromTheSamePackProfileAndTheSameOperation()
    {
        var (store, binding) = Actions();
        Assert.IsTrue(Build(store, binding).CanApprove);
        var retained = store with { Kind = BootstrapDeclarativeActionKind.Retain };
        Assert.IsTrue(Build(retained, binding with { Kind = BootstrapDeclarativeActionKind.Retain }).CanApprove);

        var differentPack = Pack with
        {
            Selection = Pack.Selection with
            { Archive = Pack.Selection.Archive with { Version = "2.0.0" } }
        };
        var differentProfile = Pack with { Selection = Pack.Selection with { Identity = Pack.Selection.Identity with { Name = "other" } } };
        foreach (var unqualified in new[] { store with { ExpectedPack = null, Manifest = null }, store with { ExpectedPack = differentPack },
                     store with { ExpectedPack = differentProfile }, retained })
            Assert.AreEqual("bootstrap_plan_store_producer_store_authority_required", Build(unqualified, binding).Issues.Single().Code);

        var twoBindings = Build(store, binding, binding with { Id = "other", Resource = Declaration.Address with { Name = "other" } });
        Assert.HasCount(2, twoBindings.Issues);
        Assert.IsTrue(twoBindings.Issues.All(issue => issue.Code == "bootstrap_plan_store_producer_store_conflict"));
    }

    [TestMethod]
    public void RecoveredStoreStateMustEqualItsBaselineWithExactlyOneNewBinding()
    {
        var id = Guid.NewGuid();
        var input = new StoreProducerBindingInput(new(new(Scope, Identity.Namespace, "DataSource", "feed"), Guid.NewGuid(), 1),
            new(Guid.NewGuid()), new(TimeSpan.FromMinutes(10), true));
        var before = new StoreResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = Store.Kind,
            Metadata = new() { Name = Store.Name, Namespace = Store.Namespace },
            ScopeRef = Store.ScopeRef,
            Uid = Guid.NewGuid(),
            Definition = new("Fixture", new(new(Scope, Identity.Namespace, "Storage", "storage"), Guid.NewGuid(), 1, Digest)),
            Generation = 1,
            ETag = "before"
        };
        var proof = BootstrapPackStoreProducerBinding.StateDigest(before);
        var expectedBinding = new StoreProducerBinding(id, input);
        var after = before with { Producers = [expectedBinding], ETag = "after", Status = before.Status with { ResourceVersion = "after" } };
        Assert.IsTrue(BootstrapPackStoreProducerBinding.MatchesBoundState(after, id, input, proof));
        Assert.IsFalse(BootstrapPackStoreProducerBinding.MatchesBoundState(after with { RequiresExplicitProducerBinding = true }, id, input, proof));
        Assert.IsFalse(BootstrapPackStoreProducerBinding.MatchesBoundState(after with { Producers = [expectedBinding with { Failure = "changed" }] }, id, input, proof));
        Assert.IsFalse(BootstrapPackStoreProducerBinding.MatchesBoundState(after with { Producers = [expectedBinding, expectedBinding with { Uid = Guid.NewGuid() }] }, id, input, proof));
    }

    [TestMethod]
    public void JournalAcceptsOnlyTheApprovedStoreAndDeterministicBindingUid()
    {
        var (store, binding) = Actions();
        var plan = Build(store, binding);
        var execution = BootstrapDeclarativeJournal.Approve(Guid.NewGuid(), plan, plan.Fingerprint, Actor);
        var now = DateTimeOffset.UnixEpoch;
        execution = BootstrapDeclarativeJournal.Claim(execution, "worker", now, TimeSpan.FromMinutes(1));
        var lease = execution.Lease!;
        execution = BootstrapDeclarativeJournal.Begin(execution, lease, store.Id, now);
        var prior = new BootstrapCompositionDependencyRevision(Guid.NewGuid(), 1, "before", null);
        var storeReceipt = new BootstrapDeclarativeEffectReceipt(execution.Steps[0].Key, Store, prior) { NativeStateDigest = Digest };
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.ValidateReceipt(execution, store,
            storeReceipt with { NativeStateDigest = null }));
        execution = BootstrapDeclarativeJournal.Commit(execution, lease, store.Id, storeReceipt, now);
        execution = BootstrapDeclarativeJournal.Begin(execution, lease, binding.Id, now);
        var key = execution.Steps[1].Key;
        var uid = StoreProducerBootstrapResourceHandler.BindingId(Declaration, prior.Uid);
        var final = prior with { ETag = "after" };
        var evidence = new BootstrapDerivedEffectReceipt(Declaration.Kind, key, uid, null, [new(Store, final)]);
        var receipt = new BootstrapDeclarativeEffectReceipt(key, Declaration, null) { Derived = evidence };

        foreach (var altered in new[] { evidence with { OperationUid = Guid.NewGuid() },
                     evidence with { Outputs = [new(Store with { Name = "different" }, final)] },
                     evidence with { Outputs = [new(Store, final with { Generation = 2 })] }, evidence with { Outputs = [new(Store, prior)] } })
            Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.ValidateReceipt(execution, binding, receipt with { Derived = altered }));
        Assert.IsFalse(BootstrapPackStoreProducerBinding.MatchesCommittedBindingRevision(execution, store, new(Store, final)));
        var completed = BootstrapDeclarativeJournal.Commit(execution, lease, binding.Id, receipt, now);
        Assert.AreEqual(storeReceipt, completed.Steps[0].Receipt);
        Assert.AreEqual(receipt, completed.Steps[1].Receipt);
        Assert.IsTrue(BootstrapPackStoreProducerBinding.MatchesCommittedBindingRevision(completed, store, new(Store, final)));
        Assert.IsFalse(BootstrapPackStoreProducerBinding.MatchesCommittedBindingRevision(completed, store,
            new(Store, final with { ETag = "unrelated-write" })));
        Assert.IsFalse(BootstrapPackStoreProducerBinding.MatchesCommittedBindingRevision(completed, store,
            new(Store with { Name = "different" }, final)));
    }

    private static (BootstrapDeclarativePlanAction Store, BootstrapDeclarativePlanAction Binding) Actions() =>
        (new("store", BootstrapDeclarativeActionKind.Create, Store.Address, Scope, new(Store, Digest), null, null, [], []) { ExpectedPack = Pack },
         new("binding", BootstrapDeclarativeActionKind.Create, Declaration.Address, Scope, new(Declaration, Digest), null, null, ["store"], [])
         { ExpectedPack = Pack });

    private static BootstrapDeclarativePlan Build(params BootstrapDeclarativePlanAction[] actions) => BootstrapDeclarativePlanBuilder.Build(Actor,
        new(BootstrapDeclarativeSelectionMode.Explicit, 3), new(BootstrapProfileScope.Workspace, Scope, null), null, [], actions, [], default);
}
