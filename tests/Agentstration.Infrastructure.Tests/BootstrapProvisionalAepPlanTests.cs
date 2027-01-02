using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapProvisionalAepPlanTests
{
    [TestMethod]
    public void RestartKeepsBothApprovedEnrollmentsAndTheirExactDependencies()
    {
        var now = new DateTimeOffset(2026, 6, 11, 12, 0, 0, TimeSpan.Zero);
        var scope = ResourceScopeRef.Instance;
        var actor = Guid.NewGuid();
        var digest = "sha256:" + new string('b', 64);
        var first = Stage(new Guid("00000000-0000-0000-0000-000000000001"), "first.fixture");
        var second = Stage(new Guid("00000000-0000-0000-0000-000000000002"), "second.fixture");
        var firstProfile = Profile(first, "first");
        var secondProfile = Profile(second, "second");
        var evidence = new[] { Evidence(firstProfile), Evidence(secondProfile) };
        var composition = new BootstrapVersionedComposition(BootstrapCompositionContract.Format, BootstrapProfileScope.Instance,
            [new(firstProfile.Version, digest) { ProvisionalAep = firstProfile }, new(secondProfile.Version, digest) { ProvisionalAep = secondProfile }], []);
        var address = new ScopedResourceAddress(scope, ResourceNamespace.Default, "Parameter", "caption");
        var create = new BootstrapDeclarativePlanAction("caption", BootstrapDeclarativeActionKind.Create, address.Address, scope,
            new(address, digest), null, ResourceGovernance.User, [], ["profile:first", "profile:second"]);
        var approved = Plan(evidence);
        var enrollments = approved.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Enroll).ToArray();
        Assert.HasCount(2, enrollments);
        CollectionAssert.AreEquivalent(enrollments.Select(action => action.Id).ToArray(), approved.Actions[^1].DependsOn.ToArray());

        var execution = BootstrapDeclarativeJournal.Approve(Guid.NewGuid(), approved, approved.Fingerprint, actor);
        execution = BootstrapDeclarativeJournal.Claim(execution, "worker-1", now, TimeSpan.FromSeconds(30));
        var lease = execution.Lease!;
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.Begin(execution, lease, create.Id, now));

        var firstInstalled = Installed(first);
        var firstMap = new Dictionary<Guid, BootstrapAepInstallationPin> { [first.StageId] = firstInstalled };
        var bound = BootstrapProvisionalAepPlan.Bind(composition, firstMap);
        Assert.AreEqual(firstInstalled, bound.Profiles[0].Aep?.Catalogue.Installation);
        Assert.AreEqual(secondProfile, bound.Profiles[1].ProvisionalAep);
        var partial = Plan([Mapped(evidence[0], bound.Profiles[0].Aep!), evidence[1]]);
        Assert.IsTrue(BootstrapProvisionalAepPlan.Equivalent(approved, partial, firstMap));
        Assert.IsFalse(BootstrapProvisionalAepPlan.Equivalent(approved, Plan([Mapped(evidence[0], bound.Profiles[0].Aep!)]), firstMap));
        execution = BootstrapDeclarativeJournal.Begin(execution, lease, enrollments[0].Id, now);
        execution = BootstrapDeclarativeJournal.Commit(execution, lease, enrollments[0].Id, new(execution.Steps[0].Key, null, null)
        { AepEnrollment = new(firstInstalled, bound, partial) }, now);

        now = now.AddSeconds(31);
        execution = BootstrapDeclarativeJournal.Claim(execution, "worker-2", now, TimeSpan.FromSeconds(30));
        lease = execution.Lease!;
        Assert.AreEqual(firstInstalled, BootstrapProvisionalAepPlan.ConfirmedInstallations(execution).Single().Value);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.Begin(execution, lease, create.Id, now));
        var secondInstalled = Installed(second);
        var finalMap = new Dictionary<Guid, BootstrapAepInstallationPin>(firstMap) { [second.StageId] = secondInstalled };
        bound = BootstrapProvisionalAepPlan.Bind(composition, finalMap);
        var final = Plan([Mapped(evidence[0], bound.Profiles[0].Aep!), Mapped(evidence[1], bound.Profiles[1].Aep!)]);
        execution = BootstrapDeclarativeJournal.Begin(execution, lease, enrollments[1].Id, now);
        var secondReceipt = new BootstrapDeclarativeEffectReceipt(execution.Steps[1].Key, null, null)
        { AepEnrollment = new(secondInstalled, bound, final) };
        var changed = final with { Actions = [create with { Manifest = create.Manifest! with { ContentDigest = "changed" } }] };
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.Commit(execution, lease, enrollments[1].Id,
            secondReceipt with { AepEnrollment = secondReceipt.AepEnrollment! with { Plan = changed } }, now));
        execution = BootstrapDeclarativeJournal.Commit(execution, lease, enrollments[1].Id, secondReceipt, now);
        Assert.HasCount(2, BootstrapProvisionalAepPlan.ConfirmedInstallations(execution));
        Assert.AreEqual(BootstrapDeclarativeStepState.Running, BootstrapDeclarativeJournal.Begin(execution, lease, create.Id, now).Steps[^1].State);

        AepProvisionalInstallationPin Stage(Guid id, string extension) => new(id, Guid.NewGuid(), Guid.NewGuid(), 3, "staged",
            scope, AepEnrollmentMode.SharedKeyFile, extension, "1.2.0", now.AddMinutes(2));
        BootstrapProvisionalAepProfilePin Profile(AepProvisionalInstallationPin pin, string name) =>
            new(new(pin, "samples", "1.0.0", digest), name, "1.0.0", "neutral", digest);
        BootstrapProfileRevisionEvidence Evidence(BootstrapProvisionalAepProfilePin pin) => new(pin.Name, pin.Version, digest, "staged", null, [])
        { ProvisionalAep = new(pin, [new("profile.yaml", 20, digest)]) };
        BootstrapProfileRevisionEvidence Mapped(BootstrapProfileRevisionEvidence prior, BootstrapAepProfilePin pin) => prior with
        { ProvisionalAep = null, Aep = new(pin, prior.ProvisionalAep!.Files), CompositionDigest = "installed" };
        BootstrapAepInstallationPin Installed(AepProvisionalInstallationPin pin) => new(pin.ExtensionId, pin.ExtensionVersion, pin.RequestId,
            new(Guid.NewGuid(), 1, "registered"), new(pin.EnrollmentUid, 5, "available"));
        BootstrapDeclarativePlan Plan(IReadOnlyList<BootstrapProfileRevisionEvidence> revisions) => BootstrapDeclarativePlanBuilder.Build(actor,
            new(BootstrapDeclarativeSelectionMode.Explicit, 3), new(BootstrapProfileScope.Instance, scope, null), null,
            revisions, [create], [], default, digest);
    }

    [TestMethod]
    public void ApprovedEnrollmentOnlyBindsTheExactInstallationAndUnchangedBusinessEffects()
    {
        var scope = ResourceScopeRef.Instance;
        var actor = Guid.NewGuid();
        var digest = "sha256:" + new string('b', 64);
        var stage = new AepProvisionalInstallationPin(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 3, "staged",
            scope, AepEnrollmentMode.PairingCode, "qualified.fixture", "1.2.0", DateTimeOffset.UtcNow.AddMinutes(2));
        var catalogue = new BootstrapProvisionalAepCataloguePin(stage, "samples", "1.0.0", digest);
        var origin = new BootstrapProvisionalAepProfilePin(catalogue, "seed", "1.0.0", "en-US", digest);
        var evidence = new BootstrapProfileRevisionEvidence(origin.Name, origin.Version, origin.Digest, "provisional", null, [])
        { ProvisionalAep = new(origin, [new("profile.yaml", 32, digest)]) };
        var address = new ScopedResourceAddress(scope, ResourceNamespace.Default, "Parameter", "caption");
        var action = new BootstrapDeclarativePlanAction("caption", BootstrapDeclarativeActionKind.Create, address.Address, scope,
            new(address, digest), null, ResourceGovernance.User, [], ["profile:seed"]);
        var target = new BootstrapDeclarativePlanTarget(BootstrapProfileScope.Instance, scope, null);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 2);
        var approved = BootstrapDeclarativePlanBuilder.Build(actor, options, target, null, [evidence], [action], [], default, digest);
        var enroll = approved.Actions[0];

        Assert.AreEqual(BootstrapDeclarativeActionKind.Enroll, enroll.Kind);
        Assert.AreEqual(catalogue, enroll.ProvisionalCatalogues!.Single());
        CollectionAssert.Contains(approved.Actions[1].DependsOn.ToArray(), enroll.Id);

        var installed = new BootstrapAepInstallationPin(stage.ExtensionId, stage.ExtensionVersion, stage.RequestId,
            new(Guid.NewGuid(), 1, "registered"), new(stage.EnrollmentUid, 5, "available"));
        var composition = new BootstrapVersionedComposition(BootstrapCompositionContract.Format, BootstrapProfileScope.Instance,
            [new(origin.Version, origin.Digest) { ProvisionalAep = origin }], []);
        var bound = BootstrapProvisionalAepPlan.Bind(composition, installed);
        Assert.IsNull(bound.Profiles.Single().ProvisionalAep);
        Assert.AreEqual(installed, bound.Profiles.Single().Aep?.Catalogue.Installation);
        var installedEvidence = evidence with
        {
            ProvisionalAep = null,
            Aep = new(bound.Profiles.Single().Aep!, evidence.ProvisionalAep.Files),
            CompositionDigest = "installed"
        };
        var sameEffects = BootstrapDeclarativePlanBuilder.Build(actor, options, target, null, [installedEvidence], [action], [], default, digest);
        Assert.IsTrue(BootstrapProvisionalAepPlan.Equivalent(approved, sameEffects, enroll.Id, installed));
        Assert.IsFalse(BootstrapProvisionalAepPlan.Equivalent(approved, sameEffects with { NativeEvidenceDigest = "different" }, enroll.Id, installed));
        Assert.IsFalse(BootstrapProvisionalAepPlan.Equivalent(approved,
            sameEffects with { Actions = [action with { Resource = new(ResourceNamespace.Default, "Parameter", "other") }] }, enroll.Id, installed));

        var execution = BootstrapDeclarativeJournal.Approve(Guid.NewGuid(), approved, approved.Fingerprint, actor);
        BootstrapDeclarativeJournal.ValidateReceipt(execution, enroll, new("receipt", null, null)
        { AepEnrollment = new(installed, bound, sameEffects) });
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() =>
            BootstrapDeclarativeJournal.ValidateReceipt(execution, enroll, new("receipt", null, null)
            { AepEnrollment = new(installed with { InstanceId = Guid.NewGuid() }, bound, sameEffects) }));
    }
}
