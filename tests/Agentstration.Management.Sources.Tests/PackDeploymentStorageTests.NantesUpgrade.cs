using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private const string NantesUpgradeArchiveDigest = "sha256:e0cf8b1c4f76f163618a3b19685258e4d0be53f4a5aca9a3273b576119253006";
    private const string NantesUpgradeModel = "nantes-qualification-upgrade-check";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PackArchiveUpgradeReconcilesNantesNativeEffectsInOneWorkspace(bool driftBeforeActivation)
    {
        var archive = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_UPGRADE_PACK");
        if (string.IsNullOrEmpty(archive)) Assert.Inconclusive("Set AGENTSTRATION_TEST_NANTES_UPGRADE_PACK to the frozen Nantes upgrade archive.");
        await InspectCanonicalNantesPlansAsync(provisionHindsight: true, useEmbeddedCatalogue: true,
            upgradeArchive: archive, driftBeforeUpgradeActivation: driftBeforeActivation);
    }

    private async Task AssertNantesArchiveUpgradeAsync(IServiceProvider native, RequestContext actor, TestClock clock,
        BootstrapProfileSelection installed, BootstrapDeclarativeExecution a, BootstrapDeclarativeExecution b, string archive,
        bool driftBeforeActivation, CancellationToken token)
    {
        var management = native.GetRequiredService<BootstrapProfileManagementService>();
        var store = native.GetRequiredService<IResourceStore>();
        var deployments = native.GetRequiredService<PackDeploymentService>();
        var scopes = native.GetRequiredService<IRequestContextScopeFactory>();
        var previous = a.ApprovedPlan.PackDeployments!.Single().Archive;
        var ownerA = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var ownerB = ResourceScopeRef.Workspace(b.CreatedWorkspace!.WorkspaceId!.Value);
        var originalA = await ReadDeploymentAsync(ownerA);
        var originalB = await ReadDeploymentAsync(ownerB);
        Assert.AreEqual(a.ApplicationId, originalA.Value.Definition.Active?.ApplicationId);
        Assert.AreEqual(b.ApplicationId, originalB.Value.Definition.Active?.ApplicationId);
        Assert.HasCount(2, originalA.Value.Definition.Active!.Profiles);
        Assert.HasCount(2, originalB.Value.Definition.Active!.Profiles);
        var nativeB = originalB.Value.Definition.Active.Profiles
            .SelectMany(profile => profile.ManagedInventory.Concat(profile.BorrowedReferences))
            .Select(effect => effect.Native).Where(effect => effect.ScopeRef == ownerB
                && effect.Kind is "Store" or "ConnectedServiceOperation" or "DataSourceQueryVersion" or "ToolSetVersion").Distinct().ToArray();
        Assert.IsTrue(nativeB.Any(effect => effect.Kind == "ToolSetVersion"));

        var imports = native.GetRequiredService<PackImportService>();
        await using var stream = File.OpenRead(archive);
        var imported = await imports.ImportArchiveAsync(stream, "nantes-1.0.2.pack.zip", NantesUpgradeArchiveDigest, token);
        var next = (await imports.ListRetainedVersionsAsync(previous.Identity, 10, null, token)).Items
            .Single(version => version.Archive == imported.Proof.Archive);
        Assert.AreEqual("1.0.2", next.Archive.Version);
        var selected = installed with
        {
            Composition = installed.Composition! with { Profiles = [Select(next, "nantes"), Select(next, "qualification-marker")] },
            DeclarativePlanOptions = installed.DeclarativePlanOptions! with { PackUpgrade = new(originalA.Value.Uid, previous) }
        };
        var missingInput = await management.PreviewAsync(selected, actor.PrincipalId, token);
        Assert.IsFalse(missingInput.DeclarativePlan!.CanApprove);
        Assert.IsTrue(missingInput.DeclarativePlan.Issues.Any(issue => issue.Code == "bootstrap_plan_input_missing"));

        selected = selected with
        {
            Inputs =
            [
                new("qualification-marker", "Agentstration:Bootstrap:Parameters:NantesQualificationUpgradeModel",
                    "literal", JsonSerializer.SerializeToElement("qwen3:1.7b"))
            ]
        };
        var split = await management.PreviewAsync(selected with
        {
            Composition = selected.Composition! with { Profiles = [Select(next, "nantes")] },
            Inputs = null
        }, actor.PrincipalId, token);
        Assert.IsFalse(split.DeclarativePlan!.CanApprove);
        Assert.IsTrue(split.DeclarativePlan.Issues.Any(issue => issue.Code == "bootstrap_pack_upgrade_profiles_split"));
        Assert.AreEqual(originalA.ETag, (await ReadDeploymentAsync(ownerA)).ETag);

        var preview = await management.PreviewAsync(selected, actor.PrincipalId, token);
        ReportPlan("A/Ollama approved upgrade", preview);
        var plan = preview.DeclarativePlan!;
        Assert.IsTrue(plan.CanApprove);
        var evidence = plan.PackDeployments!.Single().Upgrade!;
        Assert.AreEqual(a.ApplicationId, evidence.ActiveApplicationUid);
        Assert.HasCount(2, evidence.ActiveProfiles);
        var retainedDerived = evidence.RetainedDerivedEffects;
        Assert.IsNotNull(retainedDerived);
        Assert.HasCount(7, retainedDerived);
        Assert.HasCount(2, retainedDerived.SelectMany(effect => effect.DiscoveryHistory));
        var creation = plan.Actions.Single(action => action.Kind == BootstrapDeclarativeActionKind.Create);
        Assert.AreEqual(NantesUpgradeModel, creation.Resource?.Name);
        Assert.IsTrue(plan.Actions.Where(action => action.Id != creation.Id).All(action => action.Kind == BootstrapDeclarativeActionKind.Retain));
        var approval = NantesApproval(selected, preview) with { Inputs = selected.Inputs };
        var queued = await management.StartAsync(approval, actor.PrincipalId, token);

        BootstrapApplicationResource checkpoint = queued;
        for (var remaining = plan.Actions.Count; remaining > 0 && checkpoint.Definition.Status == BootstrapApplicationStatus.Running; remaining--)
        {
            Assert.IsTrue(await management.ProcessNextAsync(token));
            checkpoint = await ReadAsync(management);
            if (checkpoint.Definition.DeclarativeExecution!.Steps.Any(step => step.Receipt?.Derived is not null)) break;
        }
        Assert.IsTrue(checkpoint.Definition.DeclarativeExecution!.Steps.Any(step => step.Receipt?.Derived is not null));
        Assert.AreEqual(a.ApplicationId, (await ReadDeploymentAsync(ownerA)).Value.Definition.Active?.ApplicationId);
        var firstFence = checkpoint.Definition.DeclarativeExecution.Fence;
        clock.Advance();
        clock.Advance();
        clock.Advance();
        var restarted = ActivatorUtilities.CreateInstance<BootstrapProfileManagementService>(native, new BootstrapApplicationLock());
        for (var remaining = plan.Actions.Count; remaining > 0 && checkpoint.Definition.Status == BootstrapApplicationStatus.Running
            && checkpoint.Definition.DeclarativeExecution!.Steps.Any(step => step.Receipt is null); remaining--)
        {
            Assert.IsTrue(await restarted.ProcessNextAsync(token));
            checkpoint = await ReadAsync(restarted);
        }
        Assert.AreEqual(BootstrapApplicationStatus.Running, checkpoint.Definition.Status, checkpoint.Definition.Error);
        Assert.IsGreaterThan(firstFence, checkpoint.Definition.DeclarativeExecution!.Fence);
        Assert.IsTrue(checkpoint.Definition.DeclarativeExecution.Steps.All(step => step.Receipt is not null));
        var attempt = await ReadDeploymentAsync(ownerA);
        Assert.AreEqual(a.ApplicationId, attempt.Value.Definition.Active?.ApplicationId);
        Assert.AreEqual(PackDeploymentAttemptStatus.Running, attempt.Value.Definition.LatestAttempt.Status);

        if (driftBeforeActivation)
        {
            var query = retainedDerived.SelectMany(effect => effect.Outputs)
                .First(output => output.Address.Kind == DataSourceResourceKinds.DataSourceQuery);
            var current = await store.GetExactAsync<DataSourceQueryResource>(query.Address, token);
            Assert.IsNotNull(current);
            using var authority = native.GetRequiredService<IResourceGovernanceContext>().PushExact(current.Value.Governance, query.Address);
            var changed = await store.PutExactAsync(ownerA, current.Value with
            {
                Generation = current.Value.Generation + 1,
                Metadata = current.Value.Metadata with { Annotations = new Dictionary<string, string> { ["qualification"] = "post-receipt-drift" } }
            }, current.ETag, false, token);
            Assert.AreNotEqual(current.ETag, changed.ETag);
        }

        Assert.IsTrue(await restarted.ProcessNextAsync(token));
        var completed = await ReadAsync(restarted);
        var currentA = (await ReadDeploymentAsync(ownerA)).Value.Definition;
        Assert.AreEqual(driftBeforeActivation ? BootstrapApplicationStatus.Failed : BootstrapApplicationStatus.Succeeded, completed.Definition.Status,
            completed.Definition.Error);
        Assert.AreEqual(driftBeforeActivation ? "bootstrap_pack_upgrade_native_revision_changed" : null, completed.Definition.Error);
        Assert.AreEqual(driftBeforeActivation ? "1.0.1" : "1.0.2", currentA.Active?.Release.Version);
        Assert.AreEqual(driftBeforeActivation ? a.ApplicationId : queued.Definition.DeclarativeExecution!.ApplicationId, currentA.Active?.ApplicationId);
        Assert.AreEqual(driftBeforeActivation ? PackDeploymentAttemptStatus.Failed : PackDeploymentAttemptStatus.Succeeded, currentA.LatestAttempt.Status);
        CollectionAssert.AreEqual(attempt.Value.Definition.LatestAttempt.Effects.ToArray(), currentA.LatestAttempt.Effects.ToArray());
        foreach (var original in originalA.Value.Definition.Active.Profiles)
        {
            var active = currentA.Active!.Profiles.Single(profile => profile.Deployment == original.Deployment);
            Assert.IsTrue(original.ManagedInventory.All(active.ManagedInventory.Contains));
            Assert.IsTrue(original.BorrowedReferences.All(active.BorrowedReferences.Contains));
        }
        var created = await store.GetExactAsync<ModelProfileResource>(new(ownerA, creation.Resource!.Value.Namespace, creation.Resource.Value.Kind, NantesUpgradeModel), token);
        Assert.IsNotNull(created);
        Assert.AreEqual("qwen3:1.7b", created.Value.Definition.Model.Name);
        Assert.AreEqual(originalB.ETag, (await ReadDeploymentAsync(ownerB)).ETag);
        using (scopes.PushSystem())
        {
            Assert.IsNull(await store.GetExactAsync<ModelProfileResource>(new(ownerB, creation.Resource.Value.Namespace, creation.Resource.Value.Kind, NantesUpgradeModel), token));
            foreach (var reference in nativeB)
            {
                var unchanged = await store.GetExactAsync<NantesUpgradeSnapshot>(new(ownerB, reference.Namespace, reference.Kind, reference.Name), token);
                Assert.AreEqual(reference.Uid, unchanged?.Value.Uid, reference.Name);
                Assert.AreEqual(reference.ETag, unchanged?.ETag, reference.Name);
            }
        }
        TestContext.WriteLine($"Nantes upgrade: {completed.Definition.Status}, retained derived commands {retainedDerived.Count}, effects {currentA.LatestAttempt.Effects.Count}, B native proofs {nativeB.Length}.");

        async Task<StoredResource<PackDeploymentResource>> ReadDeploymentAsync(ResourceScopeRef owner)
        {
            using var system = scopes.PushSystem();
            return await deployments.GetAsync(owner, previous.Identity, token)
                ?? throw new AssertFailedException($"No Pack deployment at {owner}.");
        }

        async Task<BootstrapApplicationResource> ReadAsync(BootstrapProfileManagementService worker) =>
            await worker.GetApplicationAsync(queued.Metadata.Name, actor.PrincipalId, token)
                ?? throw new AssertFailedException("No Nantes upgrade journal.");
    }

    private sealed record NantesUpgradeSnapshot : Resource;
}
