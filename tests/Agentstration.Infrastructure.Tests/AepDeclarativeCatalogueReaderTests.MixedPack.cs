using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class AepDeclarativeCatalogueReaderTests
{
    [TestMethod]
    public async Task VerifiedAepAndPackPinsSurviveASqliteJournalRestart()
    {
        using var aep = new Fixture(ProfileUnit.SameRelease);
        using var pack = new BootstrapBundledPackTests.Fixture(Target.TenantId, Target.WorkspaceId);
        using var mixture = new CompositionFixture(aep, pack.Reader);
        var (unit, aepProfile) = await VerifiedPinsAsync(aep);
        await pack.WritePackAsync("Parameter", "caption");
        var packProfile = await ReadBundledPackPinAsync(pack);
        var packPin = packProfile.Pack!;
        var localProfile = await mixture.AddProfileAsync("local-mixed", "local-entry");
        var sourceProfile = await mixture.AddProfileAsync("source-mixed", "source-entry", source: true);

        var actor = Guid.NewGuid();
        var selection = Select([localProfile, aepProfile, sourceProfile, packProfile], []);
        var plan = await ReadPlanAsync(selection);
        var permuted = await ReadPlanAsync(Select([packProfile, sourceProfile, aepProfile, localProfile], []));
        Assert.IsTrue(plan.CanApprove);
        Assert.AreEqual(plan.Fingerprint, permuted.Fingerprint);
        Assert.HasCount(5, plan.Actions);
        Assert.AreEqual(unit, plan.Actions.Single(action => action.Resource?.Name == "unit").Manifest?.Catalog);
        var plannedPack = plan.Actions.Single(action => action.Resource?.Name == "caption").ExpectedPack;
        Assert.AreEqual(packPin, plannedPack);

        var applicationId = Guid.NewGuid();
        var address = new ScopedResourceAddress(Scope, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, applicationId.ToString("N"));
        var clock = new FakeTimeProvider();
        var database = Directory.CreateTempSubdirectory("bootstrap-mixed-origin-");
        try
        {
            var connection = $"Data Source={Path.Combine(database.FullName, "management.db")};Pooling=False";
            await using (var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock))
            {
                using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
                var store = host.GetRequiredService<IResourceStore>();
                await store.InitializeAsync(default);
                var identity = host.GetRequiredService<IIdentityStore>();
                await identity.AddTenantAsync(new(pack.Tenant, "mixed", "Mixed", TenantStatus.Active, clock.GetUtcNow()), default);
                await identity.AddWorkspaceAsync(new(pack.Workspace, pack.Tenant, "mixed", "Mixed", WorkspaceStatus.Active, clock.GetUtcNow()), default);

                var approved = BootstrapDeclarativeJournal.Approve(applicationId, plan, plan.Fingerprint, actor);
                var claimed = BootstrapDeclarativeJournal.Claim(approved, "departed", clock.GetUtcNow(), TimeSpan.FromSeconds(30));
                var running = BootstrapDeclarativeJournal.Begin(claimed, claimed.Lease!, plan.Actions[0].Id, clock.GetUtcNow());
                await store.PutExactAsync(Scope, new BootstrapApplicationResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = BootstrapKinds.BootstrapApplication,
                    ScopeRef = Scope,
                    Generation = 1,
                    Metadata = new() { Name = address.Name },
                    Definition = new()
                    {
                        ActorPrincipalId = actor,
                        Scope = BootstrapProfileScope.Workspace,
                        StartedAt = clock.GetUtcNow(),
                        Digest = plan.Fingerprint,
                        Selection = selection,
                        DeclarativeExecution = running
                    }
                }, null, true, default);
            }

            clock.Advance(TimeSpan.FromSeconds(31));
            await using var reopened = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock);
            using var caller = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
            var resources = reopened.GetRequiredService<IResourceStore>();
            var saved = await resources.GetExactAsync<BootstrapApplicationResource>(address, default);
            Assert.IsNotNull(saved);
            var recorded = saved.Value.Definition.DeclarativeExecution!;
            Assert.AreEqual(plan.Fingerprint, recorded.ApprovedPlan.Fingerprint);
            Assert.AreEqual(aepProfile.Aep, recorded.ApprovedPlan.Profiles.Single(profile => profile.Aep is not null).Aep!.Pin);
            Assert.AreEqual(packPin, recorded.ApprovedPlan.Profiles.Single(profile => profile.Pack is not null).Pack);
            var recordedSource = recorded.ApprovedPlan.Profiles.Single(profile => profile.Source is not null).Source!;
            Assert.AreEqual(sourceProfile.Source!.SnapshotUid, recordedSource.SnapshotUid);
            Assert.AreEqual(sourceProfile.Source.SourceVersionUid, recordedSource.SourceVersionUid);
            Assert.AreEqual(localProfile.Digest, recorded.ApprovedPlan.Profiles.Single(profile => profile.Profile == "local-mixed").ContentDigest);
            var resumed = BootstrapDeclarativeJournal.Claim(recorded, "reopened", clock.GetUtcNow(), TimeSpan.FromSeconds(30));
            Assert.AreEqual(recorded.Fence + 1, resumed.Fence);
            Assert.AreEqual(BootstrapDeclarativeStepState.Uncertain, resumed.Steps[0].State);
            Assert.ThrowsExactly<DeclarativeBootstrapException>(() =>
                BootstrapDeclarativeJournal.Begin(resumed, recorded.Lease!, resumed.Steps[0].Id, clock.GetUtcNow()));
            Assert.IsTrue(resumed.Steps.Skip(1).All(step => step.State == BootstrapDeclarativeStepState.Pending));
            var savedSelection = saved.Value.Definition.Selection!;
            Assert.AreEqual(plan.Fingerprint, (await ReadPlanAsync(savedSelection)).Fingerprint);

            aep.Transport.Available = false;
            await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => ReadPlanAsync(savedSelection));
            Assert.AreEqual(saved.ETag, (await resources.GetExactAsync<BootstrapApplicationResource>(address, default))?.ETag);
            aep.Transport.Available = true;
            Assert.AreEqual(plan.Fingerprint, (await ReadPlanAsync(savedSelection)).Fingerprint);

            aep.RegistrationRevision = "changed";
            await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => ReadPlanAsync(savedSelection));
            aep.RegistrationRevision = "registration";
            await pack.WritePackAsync("Parameter", "changed");
            await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => ReadPlanAsync(savedSelection));
            Assert.AreEqual(saved.ETag, (await resources.GetExactAsync<BootstrapApplicationResource>(address, default))?.ETag);
        }
        finally { database.Delete(recursive: true); }

        async Task<BootstrapDeclarativePlan> ReadPlanAsync(BootstrapProfileSelection requested)
        {
            await using var loaded = await mixture.Loader.LoadAsync(requested.Composition!, requested.Target, default);
            var evidence = loaded.Composition!;
            var actions = evidence.Roots.Select(root => new BootstrapDeclarativePlanAction(root.Target.ToString(),
                BootstrapDeclarativeActionKind.Create, root.Target.Address, root.Target.ScopeRef, root, null, null, [], ["selected"])
            { ExpectedPack = root.Target.Namespace == packPin.Selection.Archive.Identity.Namespace ? packPin : null }).ToArray();
            return BootstrapDeclarativePlanBuilder.Build(actor, new(BootstrapDeclarativeSelectionMode.Explicit, evidence.Roots.Count),
                new(BootstrapProfileScope.Workspace, Scope, null), null, evidence.Profiles, actions, [], default);
        }
    }

    private static async Task<BootstrapPinnedProfile> ReadBundledPackPinAsync(BootstrapBundledPackTests.Fixture pack)
    {
        var bundled = await pack.ReadProfileAsync();
        var wrapper = Select([new(bundled.Summary.Version, bundled.Summary.Digest, LocalProfile: pack.Profile)], []);
        await using var loaded = await pack.Loader.LoadAsync(wrapper.Composition!, new(pack.Tenant, pack.Workspace), default);
        var revision = loaded.Profiles.Single(item => item.CompositionRevision?.Pack is not null).CompositionRevision!;
        return new(revision.Version, revision.ContentDigest) { Pack = revision.Pack };
    }
}
