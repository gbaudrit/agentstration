using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.PostgreSql;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PostgreSqlContext = Agentstration.ResourceManagement.Storage.PostgreSql.ResourceManagementDbContext;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed partial class PackDeploymentStorageTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Approved Pack activation on SQLite")]
    [DataRow(true, DisplayName = "Approved Pack activation on PostgreSQL")]
    public async Task ApprovedEffectsKeepThePreviousActivationUntilReceiptsHaveBeenCheckpointed(bool postgres)
    {
        var root = Directory.CreateTempSubdirectory("agentstration-pack-journal-");
        var token = TestContext.CancellationToken;
        try
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
            await CheckActivationAsync(connection, postgres, token);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckActivationAsync(string connection, bool postgres, CancellationToken token)
    {
        var actor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var owner = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var clock = new TestClock();
        var applicationId = Guid.NewGuid();
        var applicationName = applicationId.ToString("N");
        PackIdentity pack = new("fixtures", "nantes");
        var archive = new PackArchivePin(pack, "2.0.0", "sha256:" + new string('b', 64));
        var pin = new BootstrapPackProfilePin(new(archive, new(pack.Namespace, "notes", "1.0.0"), "profiles/notes/profile.yaml"));
        var content = "sha256:" + new string('c', 64);
        var profile = new BootstrapProfileRevisionEvidence("notes", "1.0.0", content, content, null, []) { Pack = pin };
        var address = new ScopedResourceAddress(owner, pack.Namespace, ParameterResourceKinds.Parameter, "notes");
        var priorId = Guid.NewGuid();
        Guid nativeUid;
        await using (var host = CreateHost(connection, postgres, actor, actor, clock))
        {
            if (postgres)
            {
                await using var db = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync(token);
                await db.Database.MigrateAsync(token);
            }
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            await SeedWorkspaceAsync(host.GetRequiredService<IIdentityStore>(), actor, token);
            var deployments = host.GetRequiredService<PackDeploymentService>();
            var coordinator = new BootstrapPackApplication(deployments, null!);
            var scopes = host.GetRequiredService<CurrentRequestContext>();
            using var caller = scopes.Push(actor);
            var previous = await deployments.BeginAsync(owner, pack,
                new(priorId, new("1.0.0", new string('a', 64)), ["notes"]) { Variant = "connected" }, null, token);
            previous = await deployments.FinishAsync(owner, pack, priorId, PackDeploymentAttemptStatus.Succeeded, previous.ETag, token);
            var issues = new List<BootstrapDeclarativePlanIssue>();
            var approvals = await coordinator.DescribeAsync([profile], owner, "connected", issues, token);
            Assert.IsNotNull(approvals);
            Assert.AreEqual(previous.ETag, approvals.Single().ETag);
            Assert.AreEqual(previous.ETag, (await deployments.GetAsync(owner, pack, token))?.ETag);
            var action = new BootstrapDeclarativePlanAction("create-notes", BootstrapDeclarativeActionKind.Create, address.Address, owner,
                new(address, content), null, null, [], ["selected"])
            { ExpectedPack = pin };
            var plan = BootstrapDeclarativePlanBuilder.Build(actor.PrincipalId, new(BootstrapDeclarativeSelectionMode.Explicit, 1),
                new(BootstrapProfileScope.Workspace, owner, null), "connected", [profile], [action], issues, token, packDeployments: approvals);
            var execution = BootstrapDeclarativeJournal.Approve(applicationId, plan, plan.Fingerprint, actor.PrincipalId);
            execution = BootstrapDeclarativeJournal.Claim(execution, "fixture", clock.GetUtcNow(), TimeSpan.FromMinutes(2));
            execution = BootstrapDeclarativeJournal.Begin(execution, execution.Lease!, action.Id, clock.GetUtcNow());
            await coordinator.AdmitAsync(execution, action, owner, token);
            var application = new ResourceBootstrapApplication("notes", profile.Profile, profile.Version, applicationId, owner, "notes.yaml");
            var created = await deployments.ReconcileVerifiedProfileResourceAsync(archive, application, address, null, "connected",
                actionToken => store.PutExactAsync(owner, Parameter(address), null, true, actionToken), token);
            nativeUid = created.Value.Uid;
            var receipt = new BootstrapDeclarativeEffectReceipt(execution.Steps.Single().Key, address,
                new(created.Value.Uid, created.Value.Generation, created.ETag, null));
            await coordinator.RecordAsync(execution, action, receipt, owner, created.Value.Governance, token);
            await coordinator.RecordAsync(execution, action, receipt, owner, created.Value.Governance, token);
            await Assert.ThrowsExactlyAsync<BootstrapApprovedPreflightException>(() => coordinator.FinishAsync(execution, owner, true, token));
            var observed = await deployments.GetAsync(owner, pack, token);
            Assert.AreEqual(priorId, observed?.Value.Definition.Active?.ApplicationId);
            Assert.HasCount(1, observed!.Value.Definition.LatestAttempt.Effects);
            execution = BootstrapDeclarativeJournal.Commit(execution, execution.Lease!, action.Id, receipt, clock.GetUtcNow());
            using var system = scopes.PushSystem();
            await store.PutExactAsync(owner, new BootstrapApplicationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = BootstrapKinds.BootstrapApplication,
                ScopeRef = owner,
                Generation = 1,
                Metadata = new() { Name = applicationName },
                Definition = new()
                {
                    Scope = BootstrapProfileScope.Workspace,
                    Digest = plan.Fingerprint,
                    Status = BootstrapApplicationStatus.Running,
                    StartedAt = clock.GetUtcNow(),
                    DeclarativeExecution = execution
                }
            }, null, true, token);
        }

        await using var reopened = CreateHost(connection, postgres, actor, actor, clock);
        var tracker = reopened.GetRequiredService<PackDeploymentService>();
        var restarted = new BootstrapPackApplication(tracker, null!);
        var context = reopened.GetRequiredService<CurrentRequestContext>();
        BootstrapDeclarativeExecution checkpoint;
        using (context.PushSystem())
        {
            var store = reopened.GetRequiredService<IResourceStore>();
            var saved = await store.GetExactAsync<BootstrapApplicationResource>(new(owner, ResourceNamespace.Default,
                BootstrapKinds.BootstrapApplication, applicationName), token);
            checkpoint = saved!.Value.Definition.DeclarativeExecution!;
        }
        using var request = context.Push(actor);
        await restarted.FinishAsync(checkpoint, owner, true, token);
        var active = await tracker.GetAsync(owner, pack, token);
        Assert.AreEqual("connected", active?.Value.Definition.Active?.Variant);
        Assert.AreEqual("2.0.0", active?.Value.Definition.Active?.Release.Version);
        Assert.AreEqual(nativeUid, active?.Value.Definition.Active?.Profiles.Single().ManagedInventory.Single().Native.Uid);
        await restarted.FinishAsync(checkpoint, owner, true, token);
        Assert.AreEqual(active?.ETag, (await tracker.GetAsync(owner, pack, token))?.ETag);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Pack profile authority and native writes on SQLite")]
    [DataRow(true, DisplayName = "Pack profile authority and native writes on PostgreSQL")]
    public async Task PackClaimsUseExactDeploymentAndKeepCreationProvenanceAcrossRevisions(bool postgres)
    {
        var root = Directory.CreateTempSubdirectory("agentstration-pack-authority-");
        var token = TestContext.CancellationToken;
        try
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");

            var actor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var scope = ResourceScopeRef.Workspace(actor.WorkspaceId);
            var tenant = ResourceScopeRef.Tenant(actor.TenantId);
            PackIdentity pack = new("fixtures", "field-notes");
            var release = new PackDeploymentRelease("1.0.0", new string('a', 64));
            var archive = new PackArchivePin(pack, release.Version, $"sha256:{release.ArchiveSha256}");
            var admission = new PackDeploymentAdmission(Guid.NewGuid(), release, ["notes", "search"]) { Variant = "local" };
            var application = new ResourceBootstrapApplication("registered-profile", "notes", "3.0.0", admission.ApplicationId,
                scope, "pack/notes/notes.yaml");
            var address = new ScopedResourceAddress(scope, pack.Namespace, ParameterResourceKinds.Parameter, "notes");
            var localAddress = address with { Name = "retained-local" };
            await using var host = CreateHost(connection, postgres, actor, actor, new TestClock());
            if (postgres)
            {
                await using var db = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync(token);
                await db.Database.MigrateAsync(token);
            }
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            await SeedWorkspaceAsync(host.GetRequiredService<IIdentityStore>(), actor, token);
            var context = host.GetRequiredService<CurrentRequestContext>();
            var deployments = host.GetRequiredService<PackDeploymentService>();
            var ancestor = await SeedParameterAsync(host, tenant, "parent-index", default, token);
            using (context.PushSystem())
            {
                var access = host.GetRequiredService<IResourceAccessPolicyStore>();
                await access.PutAsync(new(new(ancestor.Uid, tenant, ancestor.Namespace, ancestor.Kind, ancestor.Generation, ancestor.Version),
                    [new(scope, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, token);
            }
            using var caller = context.Push(actor);
            var local = await store.PutExactAsync(scope, Parameter(localAddress), null, true, token);

            await AssertIssueAsync("pack_deployment_authority_mismatch", () => deployments.ReconcileVerifiedProfileResourceAsync(archive,
                application, address, null, admission.Variant, DoNotWrite, token));
            var deployment = await deployments.BeginAsync(scope, pack, admission, null, token);
            var notes = deployment.Value.Definition.LatestAttempt.Profiles.Single(value => value.Profile == "notes");
            var search = deployment.Value.Definition.LatestAttempt.Profiles.Single(value => value.Profile == "search");
            await AssertIssueAsync("pack_deployment_authority_mismatch", () => deployments.ReconcileVerifiedProfileResourceAsync(archive,
                application, address with { Namespace = new ResourceNamespace("foreign.owner") }, null, admission.Variant, DoNotWrite, token));
            await AssertIssueAsync("pack_deployment_authority_mismatch", () => deployments.ReconcileVerifiedProfileResourceAsync(
                archive with { ArchiveDigest = "sha256:" + new string('b', 64) }, application, address, null, admission.Variant, DoNotWrite, token));
            await AssertIssueAsync("pack_deployment_authority_mismatch", () => deployments.ReconcileVerifiedProfileResourceAsync(archive,
                application, address, null, "remote", DoNotWrite, token));
            var adoption = await Assert.ThrowsExactlyAsync<ResourceGovernanceViolationException>(() => deployments.ReconcileVerifiedProfileResourceAsync(
                archive, application, localAddress, local.Value.Governance, admission.Variant, DoNotWrite, token));
            Assert.AreEqual("resource_governance_adoption_forbidden", adoption.Code);

            var ancillaryAddress = address with { Name = "handler-side-effect" };
            var otherClaim = address with { Name = "another-approved-claim" };
            var otherManaged = await deployments.ReconcileVerifiedProfileResourceAsync(archive, application, otherClaim, null, admission.Variant,
                actionToken => store.PutExactAsync(scope, Parameter(otherClaim), null, true, actionToken), token);
            var owned = await deployments.ReconcileVerifiedProfileResourceAsync(archive, application, address, null, admission.Variant,
                async actionToken =>
                {
                    var ancillary = await store.PutExactAsync(scope, Parameter(ancillaryAddress), null, true, actionToken);
                    Assert.AreEqual(ResourceGovernance.User, ancillary.Value.Governance);
                    await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
                        store.PutExactAsync(scope, otherManaged.Value with { Generation = 2 }, otherManaged.ETag, false, actionToken));
                    return await store.PutExactAsync(scope, Parameter(address), null, true, actionToken);
                }, token);
            var governance = owned.Value.Governance;
            Assert.AreEqual(ResourceOriginKind.Pack, governance.Origin.Kind);
            Assert.AreEqual(pack.ToString(), governance.Origin.Reference);
            Assert.AreEqual(release.Version, governance.Origin.Version);
            Assert.AreEqual(ResourceManagementAuthorityKind.PackInstallation, governance.ManagedBy?.Kind);
            Assert.AreEqual($"{scope.Value}/PackDeployment/{deployment.Value.Uid:N}/{notes.Uid:N}", governance.ManagedBy?.Reference);
            Assert.AreEqual(application, governance.AppliedBy);

            var direct = await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
                store.PutExactAsync(scope, owned.Value with { Generation = 2 }, owned.ETag, false, token));
            StringAssert.StartsWith(direct.Message, "resource_managed:");
            var unchanged = await store.GetExactAsync<ParameterResource>(address, token);
            Assert.AreEqual(owned.ETag, unchanged?.ETag);
            var editedLocal = await store.PutExactAsync(scope, local.Value with { Generation = 2 }, local.ETag, false, token);
            Assert.AreEqual(ResourceGovernance.User, editedLocal.Value.Governance);

            var native = await host.GetRequiredService<IResourceIdentityCatalog>().GetIdentityByUidAsync(owned.Value.Uid, token);
            Assert.IsNotNull(native);
            deployment = await deployments.RecordEffectAsync(scope, pack, admission.ApplicationId,
                Effect(notes, PackDeploymentEffectKind.Managed, native), deployment.ETag, token);
            await AssertIssueAsync("pack_deployment_supplier_conflict", () => deployments.RecordEffectAsync(scope, pack, admission.ApplicationId,
                Effect(search, PackDeploymentEffectKind.Managed, native), deployment.ETag, token));
            await AssertIssueAsync("pack_deployment_supplier_conflict", () => deployments.ReconcileVerifiedProfileResourceAsync(archive,
                application with { Profile = "search" }, address, governance, admission.Variant, DoNotWrite, token));
            deployment = await deployments.RecordEffectAsync(scope, pack, admission.ApplicationId,
                Effect(search, PackDeploymentEffectKind.Borrowed, native), deployment.ETag, token);
            deployment = await deployments.RecordEffectAsync(scope, pack, admission.ApplicationId,
                Effect(search, PackDeploymentEffectKind.Borrowed, ancestor), deployment.ETag, token);
            deployment = await deployments.FinishAsync(scope, pack, admission.ApplicationId, PackDeploymentAttemptStatus.Succeeded, deployment.ETag, token);
            var inventory = deployment.Value.Definition.Active!.Profiles.Single(value => value.Deployment == search);
            Assert.AreEqual(0, inventory.ManagedInventory.Count);
            CollectionAssert.AreEquivalent(new[] { owned.Value.Uid, ancestor.Uid }, inventory.BorrowedReferences.Select(value => value.Native.Uid).ToArray());
            var parent = await store.GetExactAsync<ParameterResource>(new(tenant, ancestor.Namespace, ancestor.Kind, ancestor.Name), token);
            Assert.IsNotNull(parent);
            Assert.AreEqual(ResourceGovernance.User, parent.Value.Governance);
            Assert.AreEqual(ancestor.ETag, parent.ETag);

            var upgrade = new PackDeploymentAdmission(Guid.NewGuid(), new("1.1.0", new string('c', 64)), ["notes"]) { Variant = "local" };
            deployment = await deployments.BeginAsync(scope, pack, upgrade, deployment.ETag, token);
            var updated = await deployments.ReconcileVerifiedProfileResourceAsync(new(pack, upgrade.Release.Version, $"sha256:{upgrade.Release.ArchiveSha256}"),
                application with { ApplicationId = upgrade.ApplicationId, Version = "3.1.0" }, address, governance, upgrade.Variant,
                actionToken => store.PutExactAsync(scope, owned.Value with { Generation = 2 }, owned.ETag, false, actionToken), token);
            Assert.AreEqual(owned.Value.Uid, updated.Value.Uid);
            Assert.AreEqual(governance.ManagedBy?.Reference, updated.Value.Governance.ManagedBy?.Reference);
            Assert.AreEqual(upgrade.Release.Version, updated.Value.Governance.Origin.Version);
            Assert.AreEqual(application, updated.Value.Governance.AppliedBy);
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Scoped Pack deployment admission and failed activation on SQLite")]
    [DataRow(true, DisplayName = "Scoped Pack deployment admission and failed activation on PostgreSQL")]
    public async Task PackDeploymentAdmitsConcurrentRequestsAndRetainsLastSuccessAfterReopeningAsync(bool postgres)
    {
        var root = Directory.CreateTempSubdirectory("agentstration-pack-deployment-");
        try
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
            await ExerciseAsync(connection, postgres, TestContext.CancellationToken);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task ExerciseAsync(string connection, bool postgres, CancellationToken token)
    {
        PackIdentity pack = new("fixtures", "field-notes");
        var first = new PackDeploymentAdmission(Guid.NewGuid(), new("1.0.0", new string('a', 64)), ["notes", "search"]) { Variant = "local" };
        var upgrade = new PackDeploymentAdmission(Guid.NewGuid(), new("2.0.0", new string('b', 64)), ["notes", "history"]) { Variant = "local" };
        PackIdentity secondPack = new("fixtures", "other-notes");
        var actorA = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var actorB = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var scopeA = ResourceScopeRef.Workspace(actorA.WorkspaceId);
        var scopeB = ResourceScopeRef.Workspace(actorB.WorkspaceId);
        var clock = new TestClock();
        PackDeploymentActivation original;
        PackDeploymentEffect partial;
        Guid uidA;
        Guid uidB;
        Guid historyProfile;
        StoredResource<PackDeploymentResource> retainedB;
        await using (var host = CreateHost(connection, postgres, actorA, actorB, clock))
        {
            if (postgres)
            {
                await using var db = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync(token);
                Assert.IsFalse(db.Database.HasPendingModelChanges());
                await db.Database.MigrateAsync(token);
            }
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            var identities = host.GetRequiredService<IIdentityStore>();
            await SeedWorkspaceAsync(identities, actorA, token);
            await SeedWorkspaceAsync(identities, actorB, token);
            var context = host.GetRequiredService<CurrentRequestContext>();
            var deployments = host.GetRequiredService<PackDeploymentService>();
            var ownedA = await SeedParameterAsync(host, scopeA, "notes", pack.Namespace, token);
            var borrowed = await SeedParameterAsync(host, ResourceScopeRef.Tenant(actorA.TenantId), "shared-index", default, token);
            var provisional = await SeedParameterAsync(host, scopeA, "trial-index", pack.Namespace, token);
            var foreignB = await SeedParameterAsync(host, scopeB, "notes", pack.Namespace, token);

            using (context.Push(actorA))
            {
                Assert.IsNull(await deployments.GetAsync(scopeA, pack, token));
                var concurrent = await Task.WhenAll(
                    Task.Run(() => deployments.BeginAsync(scopeA, pack, first, null, token), token),
                    Task.Run(() => deployments.BeginAsync(scopeA, pack, first with { EnabledProfiles = ["search", "notes"] }, null, token), token));
                var started = concurrent[0];
                uidA = started.Value.Uid;
                Assert.AreNotEqual(Guid.Empty, uidA);
                Assert.AreEqual(uidA, concurrent[1].Value.Uid);
                Assert.AreEqual(started.ETag, concurrent[1].ETag);
                Assert.AreEqual(1L, started.Value.Generation);
                Assert.IsNull(started.Value.Definition.Active);
                var profiles = started.Value.Definition.LatestAttempt.Profiles;
                var notes = profiles.Single(profile => profile.Profile == "notes");
                var search = profiles.Single(profile => profile.Profile == "search");
                Assert.AreNotEqual(notes.Uid, search.Uid);
                await AssertIssueAsync("pack_deployment_attempt_in_progress", () => deployments.BeginAsync(scopeA, pack, upgrade, started.ETag, token));
                await AssertIssueAsync("pack_deployment_admission_conflict", () => deployments.BeginAsync(scopeA, pack,
                    first with { EnabledProfiles = ["notes"] }, null, token));
                await AssertIssueAsync("pack_deployment_admission_conflict", () => deployments.BeginAsync(scopeA, pack,
                    first with { Variant = "Local" }, null, token));
                await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => deployments.GetAsync(scopeB, pack, token));
                await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => deployments.BeginAsync(scopeB, pack, first, null, token));

                var managed = Effect(notes, PackDeploymentEffectKind.Managed, ownedA);
                var shared = Effect(search, PackDeploymentEffectKind.Borrowed, borrowed);
                var observed = await deployments.RecordEffectAsync(scopeA, pack, first.ApplicationId, managed, started.ETag, token);
                await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => deployments.RecordEffectAsync(
                    scopeA, pack, first.ApplicationId, shared, started.ETag, token));
                Assert.AreEqual(observed.ETag, (await deployments.RecordEffectAsync(scopeA, pack, first.ApplicationId, managed, started.ETag, token)).ETag);
                await AssertIssueAsync("pack_deployment_effect_conflict", () => deployments.RecordEffectAsync(scopeA, pack,
                    first.ApplicationId, managed with { Resource = new(provisional) }, observed.ETag, token));
                await AssertIssueAsync("pack_deployment_effect_scope_mismatch", () => deployments.RecordEffectAsync(scopeA, pack,
                    first.ApplicationId, Effect(search, PackDeploymentEffectKind.Borrowed, foreignB), observed.ETag, token));
                observed = await deployments.RecordEffectAsync(scopeA, pack, first.ApplicationId, shared, observed.ETag, token);
                clock.Advance();
                var activated = await deployments.FinishAsync(scopeA, pack, first.ApplicationId, PackDeploymentAttemptStatus.Succeeded, observed.ETag, token);
                Assert.IsNotNull(activated.Value.Definition.Active);
                original = activated.Value.Definition.Active;
                Assert.AreEqual(first.Release, original.Release);
                Assert.AreEqual(first.Variant, original.Variant);
                Assert.AreEqual(first.ApplicationId, original.ApplicationId);
                Assert.AreEqual(clock.GetUtcNow(), original.ActivatedAt);
                Assert.AreEqual(ownedA, original.Profiles.Single(value => value.Deployment == notes).ManagedInventory.Single().Native);
                Assert.AreEqual(borrowed, original.Profiles.Single(value => value.Deployment == search).BorrowedReferences.Single().Native);
                Assert.AreEqual(activated.ETag, (await deployments.FinishAsync(scopeA, pack, first.ApplicationId,
                    PackDeploymentAttemptStatus.Succeeded, observed.ETag, token)).ETag);
                await AssertIssueAsync("pack_deployment_release_conflict", () => deployments.BeginAsync(scopeA, pack,
                    upgrade with { Release = first.Release with { ArchiveSha256 = new string('c', 64) } }, activated.ETag, token));
                var managedRecord = await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => store.PutExactAsync(scopeA,
                    activated.Value with { Generation = 99 }, activated.ETag, false, token));
                Assert.Contains("resource_managed", managedRecord.Message);

                clock.Advance();
                var upgrading = await deployments.BeginAsync(scopeA, pack, upgrade, activated.ETag, token);
                Assert.AreEqual(notes, upgrading.Value.Definition.LatestAttempt.Profiles.Single(value => value.Profile == "notes"));
                var history = upgrading.Value.Definition.LatestAttempt.Profiles.Single(value => value.Profile == "history");
                historyProfile = history.Uid;
                partial = Effect(history, PackDeploymentEffectKind.Managed, provisional);
                await AssertIssueAsync("pack_deployment_application_mismatch", () => deployments.RecordEffectAsync(scopeA, pack,
                    first.ApplicationId, partial, upgrading.ETag, token));
                var applied = await deployments.RecordEffectAsync(scopeA, pack, upgrade.ApplicationId, partial, upgrading.ETag, token);
                clock.Advance();
                var failed = await deployments.FinishAsync(scopeA, pack, upgrade.ApplicationId, PackDeploymentAttemptStatus.Failed, applied.ETag, token);
                Assert.AreEqual(PackDeploymentAttemptStatus.Failed, failed.Value.Definition.LatestAttempt.Status);
                Assert.AreEqual(upgrade.Release, failed.Value.Definition.LatestAttempt.Release);
                Assert.AreEqual(partial, failed.Value.Definition.LatestAttempt.Effects.Single());
                Assert.AreEqual(original.ApplicationId, failed.Value.Definition.Active?.ApplicationId);
                await AssertIssueAsync("pack_deployment_attempt_finished", () => deployments.FinishAsync(scopeA, pack,
                    upgrade.ApplicationId, PackDeploymentAttemptStatus.Succeeded, failed.ETag, token));
                var legacy = await deployments.BeginAsync(scopeA, secondPack,
                    first with { ApplicationId = Guid.NewGuid(), EnabledProfiles = ["notes"], Variant = null }, null, token);
                var legacyActive = await deployments.FinishAsync(scopeA, secondPack, legacy.Value.Definition.LatestAttempt.ApplicationId,
                    PackDeploymentAttemptStatus.Succeeded, legacy.ETag, token);
                var json = JsonSerializer.SerializeToElement(legacyActive.Value.Definition, JsonSerializerOptions.Web);
                Assert.IsFalse(json.GetProperty("latestAttempt").TryGetProperty("variant", out _));
                Assert.IsFalse(json.GetProperty("active").TryGetProperty("variant", out _));
            }

            using (context.Push(actorB))
            {
                var independent = first with { ApplicationId = Guid.NewGuid() };
                var admitted = await deployments.BeginAsync(scopeB, pack, independent, null, token);
                uidB = admitted.Value.Uid;
                Assert.AreNotEqual(uidA, uidB);
                var notes = admitted.Value.Definition.LatestAttempt.Profiles.Single(value => value.Profile == "notes");
                var observed = await deployments.RecordEffectAsync(scopeB, pack, independent.ApplicationId,
                    Effect(notes, PackDeploymentEffectKind.Managed, foreignB), admitted.ETag, token);
                retainedB = await deployments.FinishAsync(scopeB, pack, independent.ApplicationId,
                    PackDeploymentAttemptStatus.Succeeded, observed.ETag, token);
                Assert.AreEqual(first.Release, retainedB.Value.Definition.Active?.Release);
            }
        }

        await using var reopened = CreateHost(connection, postgres, actorA, actorB, clock);
        var reopenedContext = reopened.GetRequiredService<CurrentRequestContext>();
        var tracker = reopened.GetRequiredService<PackDeploymentService>();
        using (reopenedContext.Push(actorA))
        {
            var stored = await tracker.GetAsync(scopeA, pack, token);
            Assert.IsNotNull(stored);
            Assert.AreEqual(uidA, stored.Value.Uid);
            var active = stored.Value.Definition.Active;
            Assert.IsNotNull(active);
            Assert.AreEqual(original.Release, active.Release);
            Assert.AreEqual(original.ActivatedAt, active.ActivatedAt);
            Assert.AreEqual(original.ApplicationId, active.ApplicationId);
            CollectionAssert.AreEqual(original.Profiles.SelectMany(value => value.ManagedInventory).ToArray(), active.Profiles.SelectMany(value => value.ManagedInventory).ToArray());
            CollectionAssert.AreEqual(original.Profiles.SelectMany(value => value.BorrowedReferences).ToArray(), active.Profiles.SelectMany(value => value.BorrowedReferences).ToArray());
            Assert.AreEqual(upgrade.ApplicationId, stored.Value.Definition.LatestAttempt.ApplicationId);
            Assert.AreEqual(partial, stored.Value.Definition.LatestAttempt.Effects.Single());

            var historyPage = await tracker.ListInventoryAsync(scopeA, 1, null, token);
            var failedProfile = historyPage.Items.Single();
            Assert.AreEqual(historyProfile, failedProfile.Deployment.Uid);
            Assert.AreEqual(scopeA, failedProfile.Target);
            Assert.AreEqual(uidA, failedProfile.InstallationUid);
            Assert.IsNull(failedProfile.ActiveRelease);
            Assert.AreEqual(upgrade.Variant, failedProfile.LatestAttempt?.Variant);
            Assert.AreEqual(PackDeploymentAttemptStatus.Failed, failedProfile.LatestAttempt?.Status);
            Assert.IsNotNull(historyPage.Next);
            var notesPage = await tracker.ListInventoryAsync(scopeA, 2, historyPage.Next, token);
            CollectionAssert.AreEqual(new[] { "notes", "search" }, notesPage.Items.Select(row => row.Deployment.Profile).ToArray());
            Assert.IsTrue(notesPage.Items.All(row => row.InstallationUid == uidA && row.ActiveVariant == first.Variant));
            Assert.AreEqual(first.Release, notesPage.Items[0].ActiveRelease);
            Assert.AreEqual(upgrade.Release, notesPage.Items[0].LatestAttempt?.Release);
            Assert.IsNull(notesPage.Items[1].LatestAttempt);
            Assert.IsNotNull(notesPage.Next);
            var lastPage = await tracker.ListInventoryAsync(scopeA, 2, notesPage.Next, token);
            Assert.AreEqual(secondPack, lastPage.Items.Single().Identity);
            Assert.AreEqual(first.Release, lastPage.Items.Single().ActiveRelease);
            Assert.IsNull(lastPage.Items.Single().ActiveVariant);
            Assert.IsNull(lastPage.Items.Single().LatestAttempt?.Variant);
            Assert.IsNull(lastPage.Next);

            var partialInventory = await tracker.GetInventoryAsync(scopeA, pack, historyProfile, token);
            Assert.IsNotNull(partialInventory);
            Assert.AreEqual(partial.Resource.Native.Uid, partialInventory.PartialEffects.Single().Resource.Uid);
            Assert.IsEmpty(partialInventory.ManagedInventory);
            var managedInventory = await tracker.GetInventoryAsync(scopeA, pack, notesPage.Items[0].Deployment.Uid, token);
            Assert.IsNotNull(managedInventory);
            Assert.AreEqual(scopeA, managedInventory.ManagedInventory.Single().Owner);
            Assert.IsEmpty(managedInventory.PartialEffects);
            var inheritedInventory = await tracker.GetInventoryAsync(scopeA, pack, notesPage.Items[1].Deployment.Uid, token);
            Assert.IsNotNull(inheritedInventory);
            Assert.AreEqual(ResourceScopeRef.Tenant(actorA.TenantId), inheritedInventory.BorrowedReferences.Single().Owner);
            Assert.IsNull(await tracker.GetInventoryAsync(scopeA, secondPack, historyProfile, token));
            await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => tracker.ListInventoryAsync(scopeB, 20, null, token));
            await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => tracker.GetInventoryAsync(scopeB, pack, historyProfile, token));
            await AssertIssueAsync("pack_deployment_page_invalid", () => tracker.ListInventoryAsync(scopeA, 101, null, token));
            var retry = await tracker.BeginAsync(scopeA, pack, upgrade with { ApplicationId = Guid.NewGuid() }, stored.ETag, token);
            Assert.AreEqual(historyProfile, retry.Value.Definition.LatestAttempt.Profiles.Single(value => value.Profile == "history").Uid);
            Assert.IsEmpty(retry.Value.Definition.LatestAttempt.Effects);
            Assert.AreEqual(first.Release, retry.Value.Definition.Active?.Release);
            await AssertIssueAsync("pack_deployment_application_mismatch", () => tracker.FinishAsync(scopeA, pack,
                upgrade.ApplicationId, PackDeploymentAttemptStatus.Succeeded, retry.ETag, token));

            var nextAttempt = retry.Value.Definition.LatestAttempt;
            var retainedNotes = active.Profiles.Single(value => value.Deployment.Profile == "notes");
            var observed = await tracker.RecordEffectAsync(scopeA, pack, nextAttempt.ApplicationId,
                Effect(retainedNotes.Deployment, PackDeploymentEffectKind.Managed, retainedNotes.ManagedInventory.Single().Native), retry.ETag, token);
            observed = await tracker.RecordEffectAsync(scopeA, pack, nextAttempt.ApplicationId,
                partial with { EffectId = Guid.NewGuid() }, observed.ETag, token);
            clock.Advance();
            var promoted = await tracker.FinishAsync(scopeA, pack, nextAttempt.ApplicationId,
                PackDeploymentAttemptStatus.Succeeded, observed.ETag, token);
            Assert.AreEqual(uidA, promoted.Value.Uid);
            var newActive = promoted.Value.Definition.Active;
            Assert.IsNotNull(newActive);
            Assert.AreEqual(upgrade.Release, newActive.Release);
            CollectionAssert.AreEqual(new[] { "history", "notes" }, newActive.Profiles.Select(value => value.Deployment.Profile).ToArray());
            Assert.AreEqual(retainedNotes.Deployment, newActive.Profiles.Single(value => value.Deployment.Profile == "notes").Deployment);
            Assert.AreEqual(partial.Resource, newActive.Profiles.Single(value => value.Deployment.Profile == "history").ManagedInventory.Single());
        }
        using (reopenedContext.Push(actorB))
        {
            var untouched = await tracker.GetAsync(scopeB, pack, token);
            Assert.IsNotNull(untouched);
            Assert.AreEqual(uidB, untouched.Value.Uid);
            Assert.AreEqual(retainedB.ETag, untouched.ETag);
            Assert.AreEqual(first.Release, untouched.Value.Definition.Active?.Release);
            var independent = await tracker.ListInventoryAsync(scopeB, 20, null, token);
            Assert.HasCount(2, independent.Items);
            Assert.IsTrue(independent.Items.All(row => row.InstallationUid == uidB && row.Target == scopeB));
            Assert.IsNull(await tracker.GetInventoryAsync(scopeB, pack, historyProfile, token));
        }
        using (reopenedContext.Push(actorA with { PrincipalId = Guid.NewGuid() }))
        {
            await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => tracker.GetAsync(scopeA, pack, token));
            await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => tracker.ListInventoryAsync(scopeA, 20, null, token));
            await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => tracker.GetInventoryAsync(scopeA, pack, historyProfile, token));
        }
    }

    private static PackDeploymentEffect Effect(PackProfileDeployment profile, PackDeploymentEffectKind kind, ResourceIdentitySnapshot native) =>
        new(Guid.NewGuid(), profile.Uid, kind, new(native, "sha256:" + new string('d', 64)));

    private static Task<StoredResource<ParameterResource>> DoNotWrite(CancellationToken token) =>
        throw new AssertFailedException("A rejected effect cannot enter the native write boundary.");

    private static ParameterResource Parameter(ScopedResourceAddress address) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = address.Kind,
        ScopeRef = address.ScopeRef,
        Metadata = new() { Name = address.Name, Namespace = address.Namespace },
        Generation = 1,
        Definition = new() { DisplayName = address.Name, ValueType = ParameterValueType.Text, Value = JsonSerializer.SerializeToElement("Fixture value") }
    };

    private static async Task<ResourceIdentitySnapshot> SeedParameterAsync(ServiceProvider host, ResourceScopeRef scope, string name,
        ResourceNamespace resourceNamespace, CancellationToken token)
    {
        using var system = host.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var stored = await host.GetRequiredService<IResourceStore>().PutExactAsync(scope, new ParameterResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ParameterResourceKinds.Parameter,
            ScopeRef = scope,
            Metadata = new() { Name = name, Namespace = resourceNamespace },
            Generation = 1,
            Definition = new() { DisplayName = name, ValueType = ParameterValueType.Text, Value = JsonSerializer.SerializeToElement("Fixture value") }
        }, null, true, token);
        var snapshot = await host.GetRequiredService<IResourceIdentityCatalog>().GetIdentityByUidAsync(stored.Value.Uid, token);
        Assert.IsNotNull(snapshot);
        return snapshot;
    }

    private static ServiceProvider CreateHost(string connection, bool postgres, RequestContext first, RequestContext second, TimeProvider clock)
    {
        var services = new ServiceCollection()
            .AddSingleton(clock)
            .AddSingleton<CurrentRequestContext>()
            .AddSingleton<ICurrentRequestContext>(provider => provider.GetRequiredService<CurrentRequestContext>())
            .AddSingleton<IRequestContextScopeFactory>(provider => provider.GetRequiredService<CurrentRequestContext>())
            .AddSingleton<IAuthorizationService>(new FixtureAuthorization(first.PrincipalId, second.PrincipalId))
            .AddSingleton<IPlatformAuthorizationService, PlatformAuthorizationService>()
            .AddSingleton<IResourceScopeOperations, ResourceScopeOperationService>()
            .AddSingleton<DescendantResourceUseAuthorizer>()
            .AddSingleton<IResourceIdentityCatalog, ResourceIdentityCatalog>()
            .AddSingleton<PackDeploymentService>();
        if (postgres) services.AddPostgreSqlResourceManagement(connection);
        else services.AddSqliteResourceManagement(connection);
        return services.BuildServiceProvider();
    }

    private static async Task SeedWorkspaceAsync(IIdentityStore identity, RequestContext caller, CancellationToken token)
    {
        var now = DateTimeOffset.UnixEpoch;
        await identity.AddTenantAsync(new(caller.TenantId, $"t-{caller.TenantId:N}", "Tenant", TenantStatus.Active, now), token);
        await identity.AddWorkspaceAsync(new(caller.WorkspaceId, caller.TenantId, $"w-{caller.WorkspaceId:N}", "Workspace", WorkspaceStatus.Active, now), token);
    }

    private static async Task AssertIssueAsync(string code, Func<Task> action)
    {
        var error = await Assert.ThrowsExactlyAsync<PackValidationException>(action);
        Assert.AreEqual(code, error.Code);
    }

    private sealed class FixtureAuthorization(Guid first, Guid second) : IAuthorizationService
    {
        private static readonly IReadOnlySet<string> Permissions = new HashSet<string>(StringComparer.Ordinal)
        { AuthorizationPermissions.ResourcesWrite, AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.ResourcesDelete };

        public Task<IReadOnlySet<string>> GetPermissionsAsync(RequestContext context, CancellationToken cancellationToken) =>
            Task.FromResult(context.PrincipalId == first || context.PrincipalId == second ? Permissions : new HashSet<string>());

        public async Task<bool> HasPermissionAsync(RequestContext context, string permission, CancellationToken cancellationToken) =>
            (await GetPermissionsAsync(context, cancellationToken)).Contains(permission);

        public async Task EnsurePermissionAsync(RequestContext context, string permission, CancellationToken cancellationToken)
        {
            if (!await HasPermissionAsync(context, permission, cancellationToken)) throw new AuthorizationDeniedException(permission);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance() => now = now.AddMinutes(1);
    }

    public TestContext TestContext { get; set; } = null!;
}
