using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    [TestMethod]
    [DataRow("local", "remote")]
    [DataRow("local", null)]
    [DataRow(null, "remote")]
    public async Task PackVariantChangeRequiresAnExplicitReconfigurationBeforeAdmission(string? activeVariant, string? requestedVariant)
    {
        using var root = new UpgradeDirectory();
        var connection = $"Data Source={Path.Combine(root.Path, "management.db")};Pooling=False";
        var actor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var otherActor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var workspace = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var otherWorkspace = ResourceScopeRef.Workspace(otherActor.WorkspaceId);
        var clock = new TestClock();
        var ct = TestContext.CancellationToken;
        var pack = new PackIdentity("fixture", "variant-guard");
        var release = new PackDeploymentRelease("1.0.0", new string('a', 64));
        var archive = new PackArchivePin(pack, release.Version, $"sha256:{release.ArchiveSha256}");
        var pin = new BootstrapPackProfilePin(new(archive, new(pack.Namespace, "notes", "1.0.0"), "profiles/notes/profile.yaml"));
        var content = "sha256:" + new string('c', 64);
        var profile = new BootstrapProfileRevisionEvidence("notes", "1.0.0", content, content, null, []) { Pack = pin };
        var role = BootstrapModelRole.JsonClassification;
        var modelProfile = new ResourceReference("classify", workspace, pack.Namespace);
        var localProvider = new ResourceReference("fixture-local", ResourceScopeRef.Instance, pack.Namespace);
        var remoteProvider = new ResourceReference("fixture-remote", ResourceScopeRef.Instance, pack.Namespace);
        BootstrapProfileSummary summary = new("notes", "Notes", null, BootstrapProfileScope.Workspace, 1, 1, content, [])
        {
            Infrastructure = new([new("local", [], [new(role, modelProfile)]), new("remote", [], [new(role, modelProfile)])]),
            InfrastructureModelInputs = [new("local", role, localProvider, null, "fixed-classifier", null, "json"),
                new("remote", role, remoteProvider, "RemoteModel", null, "remote-default", "json")]
        };
        var target = new BootstrapDeclarativePlanTarget(BootstrapProfileScope.Workspace, workspace, null);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1);
        StoredResource<PackDeploymentResource> retained;
        StoredResource<PackDeploymentResource> untouched;
        await using (var host = CreateHost(connection, false, actor, otherActor, clock))
        {
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(ct);
            var identity = host.GetRequiredService<IIdentityStore>();
            await SeedWorkspaceAsync(identity, actor, ct);
            await SeedWorkspaceAsync(identity, otherActor, ct);
            var context = host.GetRequiredService<CurrentRequestContext>();
            var service = host.GetRequiredService<PackDeploymentService>();
            var application = new BootstrapPackApplication(service, null!);
            const string blocked = PackDeploymentService.VariantReconfigurationRequired;
            using (context.Push(otherActor))
                untouched = await ActivateAsync(otherWorkspace, "independent");
            using (context.Push(actor))
            {
                var prior = await ActivateAsync(workspace, activeVariant);
                var requested = new PackDeploymentAdmission(Guid.NewGuid(), release, ["notes"]) { Variant = requestedVariant };
                var action = new BootstrapDeclarativePlanAction("create", BootstrapDeclarativeActionKind.Create,
                    new ResourceAddress(pack.Namespace, ParameterResourceKinds.Parameter, "new-notes"), workspace, null, null, null, [], ["selected"])
                { ExpectedPack = pin };
                var issues = new List<BootstrapDeclarativePlanIssue>();
                var facts = (await application.DescribeAsync([profile], workspace, requestedVariant, issues, ct, profileSummaries: [summary]))!.Single();
                Assert.AreEqual(prior.Value.Uid, facts.DeploymentUid);
                Assert.AreEqual(prior.ETag, facts.ETag);
                var comparison = facts.VariantComparison!;
                Assert.AreEqual(prior.Value.Definition.Active!.ApplicationId, comparison.ActiveApplicationUid);
                Assert.AreEqual(activeVariant, comparison.ActiveVariant);
                Assert.AreEqual(requestedVariant, comparison.RequestedVariant);
                Assert.AreEqual(new BootstrapPackVariantModelChange("notes", role,
                    activeVariant is null ? null : new(modelProfile, localProvider, null, "fixed-classifier", null, "json"),
                    requestedVariant is null ? null : new(modelProfile, remoteProvider, "RemoteModel", null, "remote-default", "json")),
                    comparison.ModelChanges!.Single());
                var plan = BootstrapDeclarativePlanBuilder.Build(actor.PrincipalId, options, target, requestedVariant,
                    [profile], [action], issues, ct, packDeployments: [facts]);
                Assert.IsFalse(plan.CanApprove);
                Assert.AreEqual(blocked, plan.Issues.Single(issue => issue.BlocksApproval).Code);
                await AssertIssueAsync(blocked, () => service.BeginAsync(workspace, pack, requested, prior.ETag, ct));

                // An outstanding approval from before variant comparison still meets the new native guard.
                var legacyPlan = BootstrapDeclarativePlanBuilder.Build(actor.PrincipalId, options, target, requestedVariant,
                    [profile], [action], [], ct, packDeployments: [facts with { VariantComparison = null }]);
                var legacyApproval = BootstrapDeclarativeJournal.Approve(requested.ApplicationId, legacyPlan, legacyPlan.Fingerprint, actor.PrincipalId);
                var refused = await Assert.ThrowsExactlyAsync<BootstrapApprovedPreflightException>(() => application.AdmitAsync(legacyApproval, action, workspace, ct));
                Assert.AreEqual(blocked, refused.Code);
                Assert.AreEqual(prior.ETag, (await service.GetAsync(workspace, pack, ct))?.ETag);

                issues.Clear();
                var otherArchive = archive with { ArchiveDigest = "sha256:" + new string('b', 64) };
                var otherProfile = profile with { Pack = pin with { Selection = pin.Selection with { Archive = otherArchive } } };
                var otherRelease = (await application.DescribeAsync([otherProfile], workspace, requestedVariant, issues, ct,
                    profileSummaries: [summary]))!.Single();
                Assert.IsNull(otherRelease.VariantComparison!.ModelChanges);
                Assert.AreEqual(blocked, issues.Single().Code);

                issues.Clear();
                var repeated = (await application.DescribeAsync([profile], workspace, activeVariant, issues, ct, profileSummaries: [summary]))!.Single();
                Assert.IsEmpty(issues);
                Assert.AreEqual(activeVariant, repeated.VariantComparison!.ActiveVariant);
                Assert.IsNull(repeated.VariantComparison.ModelChanges);
                retained = await ActivateAsync(workspace, activeVariant, prior.ETag);
                Assert.AreEqual(prior.Value.Uid, retained.Value.Uid);
                Assert.AreEqual(prior.Value.Definition.Active!.Profiles.Single().Deployment, retained.Value.Definition.Active!.Profiles.Single().Deployment);
            }

            async Task<StoredResource<PackDeploymentResource>> ActivateAsync(ResourceScopeRef owner, string? variant, string? etag = null)
            {
                var admission = new PackDeploymentAdmission(Guid.NewGuid(), release, ["notes"]) { Variant = variant };
                var started = await service.BeginAsync(owner, pack, admission, etag, ct);
                return await service.FinishAsync(owner, pack, admission.ApplicationId, PackDeploymentAttemptStatus.Succeeded, started.ETag, ct);
            }
        }
        await using var reopened = CreateHost(connection, false, actor, otherActor, clock);
        var reopenedContext = reopened.GetRequiredService<CurrentRequestContext>();
        var deployments = reopened.GetRequiredService<PackDeploymentService>();
        using (reopenedContext.Push(actor))
        {
            var after = (await deployments.GetAsync(workspace, pack, ct))!;
            Assert.AreEqual(retained.ETag, after.ETag);
            Assert.AreEqual(activeVariant, after.Value.Definition.Active!.Variant);
            Assert.AreEqual(release, after.Value.Definition.Active.Release);
        }
        using (reopenedContext.Push(otherActor))
        {
            var after = (await deployments.GetAsync(otherWorkspace, pack, ct))!;
            Assert.AreEqual(untouched.Value.Uid, after.Value.Uid);
            Assert.AreEqual(untouched.ETag, after.ETag);
            Assert.AreEqual("independent", after.Value.Definition.Active!.Variant);
            Assert.AreEqual(untouched.Value.Definition.Active!.Profiles.Single().Deployment, after.Value.Definition.Active.Profiles.Single().Deployment);
        }
    }

    [TestMethod]
    public async Task APreexistingImplicitVariantAttemptCanFailButCannotWriteOrActivate()
    {
        using var root = new UpgradeDirectory();
        var connection = $"Data Source={Path.Combine(root.Path, "management.db")};Pooling=False";
        var actor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var workspace = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var ct = TestContext.CancellationToken;
        var pack = new PackIdentity("fixture", "variant-replay");
        var release = new PackDeploymentRelease("1.0.0", new string('a', 64));
        var archive = new PackArchivePin(pack, release.Version, $"sha256:{release.ArchiveSha256}");
        var clock = new TestClock();
        await using var host = CreateHost(connection, false, actor, actor, clock);
        var store = host.GetRequiredService<IResourceStore>();
        await store.InitializeAsync(ct);
        await SeedWorkspaceAsync(host.GetRequiredService<IIdentityStore>(), actor, ct);
        var context = host.GetRequiredService<CurrentRequestContext>();
        var deployment = host.GetRequiredService<PackDeploymentService>();
        var governance = host.GetRequiredService<IResourceGovernanceContext>();
        var readable = await SeedParameterAsync(host, workspace, "notes", pack.Namespace, ct);
        using var caller = context.Push(actor);
        var admitted = new PackDeploymentAdmission(Guid.NewGuid(), release, ["notes"]) { Variant = "local" };
        var first = await deployment.BeginAsync(workspace, pack, admitted, null, ct);
        var active = await deployment.FinishAsync(workspace, pack, admitted.ApplicationId, PackDeploymentAttemptStatus.Succeeded, first.ETag, ct);
        var legacy = admitted with { ApplicationId = Guid.NewGuid(), Variant = "remote" };
        var interrupted = active.Value.Definition.LatestAttempt with
        { ApplicationId = legacy.ApplicationId, Variant = legacy.Variant, Status = PackDeploymentAttemptStatus.Running, CompletedAt = null };
        StoredResource<PackDeploymentResource> oldState;
        using (context.PushSystem())
        using (governance.PushExact(active.Value.Governance, new(workspace, active.Value.Namespace, active.Value.Kind, active.Value.Name)))
            oldState = await store.PutExactAsync(workspace, active.Value with
            { Definition = active.Value.Definition with { LatestAttempt = interrupted } }, active.ETag, false, ct);

        const string blocked = PackDeploymentService.VariantReconfigurationRequired;
        await AssertIssueAsync(blocked, () => deployment.BeginAsync(workspace, pack, legacy, oldState.ETag, ct));
        var operation = new ResourceBootstrapApplication("profile", "notes", "1.0.0", legacy.ApplicationId, workspace, "notes.yaml");
        var address = new ScopedResourceAddress(workspace, pack.Namespace, ParameterResourceKinds.Parameter, "notes");
        await AssertIssueAsync(blocked, () => deployment.ReconcileVerifiedProfileResourceAsync(archive, operation, address, null, legacy.Variant, DoNotWrite, ct));
        await AssertIssueAsync(blocked, () => deployment.RecordEffectAsync(workspace, pack, legacy.ApplicationId,
            Effect(interrupted.Profiles.Single(), PackDeploymentEffectKind.Borrowed, readable), oldState.ETag, ct));
        await AssertIssueAsync(blocked, () => deployment.FinishAsync(workspace, pack, legacy.ApplicationId, PackDeploymentAttemptStatus.Succeeded, oldState.ETag, ct));
        Assert.AreEqual(oldState.ETag, (await deployment.GetAsync(workspace, pack, ct))?.ETag);

        var settled = await deployment.FinishAsync(workspace, pack, legacy.ApplicationId, PackDeploymentAttemptStatus.Failed, oldState.ETag, ct);
        Assert.AreEqual(PackDeploymentAttemptStatus.Failed, settled.Value.Definition.LatestAttempt.Status);
        Assert.AreEqual("remote", settled.Value.Definition.LatestAttempt.Variant);
        Assert.AreEqual(admitted.ApplicationId, settled.Value.Definition.Active!.ApplicationId);
        Assert.AreEqual("local", settled.Value.Definition.Active.Variant);
        Assert.AreEqual(readable.ETag, (await store.GetExactAsync<ParameterResource>(address, ct))?.ETag);
    }
}
