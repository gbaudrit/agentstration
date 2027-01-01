using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private const string NantesRemovalArchiveDigest = "sha256:c8ed7a1dde3464cf2939d4428ba71231a0856c5c50a6e310d2a22eb67d975e84";
    private sealed record PackArchiveFixture(string Path, string Digest);

    [TestMethod]
    public async Task CanonicalNantesRemovesTheStoreDraftBeforeItsStorage()
    {
        var path = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_REMOVAL_PACK");
        if (string.IsNullOrEmpty(path)) Assert.Inconclusive("Set AGENTSTRATION_TEST_NANTES_REMOVAL_PACK to the Nantes removal archive.");
        await InspectCanonicalNantesPlansAsync(provisionHindsight: true, useEmbeddedCatalogue: true, removalArchive: new(path, NantesRemovalArchiveDigest));
    }

    private async Task AssertNantesOrderedRemovalAsync(IServiceProvider native, RequestContext actor, TestClock clock,
        BootstrapDeclarativeExecution a, BootstrapDeclarativeExecution b, bool expectSiblingDrafts, CancellationToken token)
    {
        var store = native.GetRequiredService<IResourceStore>();
        var scopes = native.GetRequiredService<IRequestContextScopeFactory>();
        var deployments = native.GetRequiredService<PackDeploymentService>();
        var flows = native.GetRequiredService<IFlowRepository>();
        var worker = native.GetRequiredService<BootstrapProfileManagementService>();
        var ownerA = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var ownerB = ResourceScopeRef.Workspace(b.CreatedWorkspace!.WorkspaceId!.Value);
        var archive = a.ApprovedPlan.PackDeployments!.Single().Archive;
        var storage = new ScopedResourceAddress(ownerA, archive.Identity.Namespace, StorageResourceKinds.Storage, "nantes-qualification-draft-storage");
        var draft = new ScopedResourceAddress(ownerA, archive.Identity.Namespace, StoreProfileKinds.Definition, "nantes-qualification-store-profile-draft");
        var retainedStore = new ScopedResourceAddress(ownerA, archive.Identity.Namespace, StoreResourceKinds.Store, "nantes-classified-records");
        var external = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default,
            ConnectedServiceResourceKinds.ConnectedService, "nantes-alertes-postgresql");
        var flow = new FlowId("nantes-classification", archive.Identity.Namespace);
        var beforeA = await DeploymentAsync(ownerA);
        var beforeB = await DeploymentAsync(ownerB);
        var warehouse = await ReadAsync<StorageResource>(storage);
        var profile = await ReadAsync<StoreProfileDefinitionResource>(draft);
        var content = await ReadAsync<StoreResource>(retainedStore);
        var connection = await ReadAsync<ConnectedServiceResource>(external);
        var storageB = await ReadOptionalAsync<StorageResource>(storage with { ScopeRef = ownerB });
        var profileB = await ReadOptionalAsync<StoreProfileDefinitionResource>(draft with { ScopeRef = ownerB });
        var flowA = await PublicationAsync(ownerA);
        var flowB = await PublicationAsync(ownerB);
        Assert.IsNotNull(flowA);
        Assert.IsNotNull(flowB);
        Assert.AreEqual(warehouse.Value.Uid, profile.Value.Definition.Storage.StorageUid);
        Assert.AreEqual(expectSiblingDrafts, storageB is not null);
        Assert.AreEqual(expectSiblingDrafts, profileB is not null);
        Assert.AreEqual(storageB?.Value.Uid, profileB?.Value.Definition.Storage.StorageUid);
        var supplier = beforeA.Value.Definition.Active!.Profiles.Single(item => item.Deployment.Profile == "qualification-marker").Deployment.Uid;

        var storageTarget = new ResourceLifecycleTarget(warehouse.Value.Uid, storage);
        var draftTarget = new ResourceLifecycleTarget(profile.Value.Uid, draft);
        var single = Selection(storageTarget, []);
        var refused = (await worker.PreviewAsync(single, actor.PrincipalId, token)).DeclarativePlan!;
        Assert.IsFalse(refused.CanApprove);
        Assert.IsTrue(refused.Issues.Any(issue => issue.Code == "bootstrap_delete_in_use"));
        Assert.AreEqual(warehouse.ETag, (await ReadAsync<StorageResource>(storage)).ETag);
        Assert.AreEqual(beforeA.ETag, (await DeploymentAsync(ownerA)).ETag);

        var selected = Selection(storageTarget, [new(draftTarget, supplier)]);
        var preview = await worker.PreviewAsync(selected, actor.PrincipalId, token);
        var plan = preview.DeclarativePlan!;
        Assert.IsTrue(plan.CanApprove, string.Join(", ", plan.Issues.Select(issue => issue.Code)));
        CollectionAssert.AreEqual(new[] { draftTarget, storageTarget }, plan.Actions.Select(action => action.Delete!.Target).ToArray());
        CollectionAssert.AreEqual(new[] { plan.Actions[0].Id }, plan.Actions[1].DependsOn.ToArray());
        Assert.AreEqual(draftTarget.Uid, plan.Actions[1].Delete!.NativeImpact!.Consumers.Single().Uid);

        var started = await worker.StartAsync(NantesApproval(selected, preview), actor.PrincipalId, token);
        Assert.IsTrue(await worker.ProcessNextAsync(token));
        var partial = (await worker.GetApplicationAsync(started.Name, actor.PrincipalId, token))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Running, partial.Status);
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, partial.DeclarativeExecution!.Steps[0].State);
        Assert.AreEqual(BootstrapDeclarativeStepState.Pending, partial.DeclarativeExecution.Steps[1].State);
        Assert.IsNull(await store.GetExactAsync<StoreProfileDefinitionResource>(draft, token));
        Assert.AreEqual(warehouse.ETag, (await ReadAsync<StorageResource>(storage)).ETag);
        var afterDraft = await DeploymentAsync(ownerA);
        Assert.AreEqual(afterDraft.ETag, afterDraft.Value.Definition.DefinitionRemovals!.Single().ResultingDeploymentETag);

        clock.Advance();
        clock.Advance();
        clock.Advance();
        var restarted = ActivatorUtilities.CreateInstance<BootstrapProfileManagementService>(native, new BootstrapApplicationLock());
        Assert.IsTrue(await restarted.ProcessNextAsync(token));
        var result = (await restarted.GetApplicationAsync(started.Name, actor.PrincipalId, token))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, result.Status, result.Error);
        var steps = result.DeclarativeExecution!.Steps;
        Assert.IsTrue(steps.All(step => step.State == BootstrapDeclarativeStepState.Committed && step.Attempts == 1));
        Assert.AreEqual(partial.DeclarativeExecution.Steps[0].Receipt, steps[0].Receipt);
        Assert.AreEqual(storage, steps[1].Receipt?.Address);
        Assert.IsNull(await store.GetExactAsync<StorageResource>(storage, token));
        var final = await DeploymentAsync(ownerA);
        Assert.AreEqual(beforeA.Value.Definition.Active.Release, final.Value.Definition.Active?.Release);
        var removals = final.Value.Definition.DefinitionRemovals!;
        CollectionAssert.AreEqual(new[] { draftTarget.Uid, storageTarget.Uid }, removals.Select(receipt => receipt.Native.Uid).ToArray());
        Assert.AreEqual(removals[0].ActionKey, removals[1].PreviousActionKey);
        Assert.AreEqual(beforeA.ETag, removals[1].DeploymentETag);
        Assert.AreEqual(final.ETag, removals[1].ResultingDeploymentETag);
        Assert.AreEqual(beforeB.ETag, (await DeploymentAsync(ownerB)).ETag);
        Assert.AreEqual(storageB?.ETag, (await ReadOptionalAsync<StorageResource>(storage with { ScopeRef = ownerB }))?.ETag);
        Assert.AreEqual(profileB?.ETag, (await ReadOptionalAsync<StoreProfileDefinitionResource>(draft with { ScopeRef = ownerB }))?.ETag);
        Assert.AreEqual(content.ETag, (await ReadAsync<StoreResource>(retainedStore)).ETag);
        Assert.AreEqual(connection.ETag, (await ReadAsync<ConnectedServiceResource>(external)).ETag);
        Assert.AreEqual(flowA.ETag, (await PublicationAsync(ownerA))?.ETag);
        Assert.AreEqual(flowB.ETag, (await PublicationAsync(ownerB))?.ETag);
        var identities = native.GetRequiredService<IIdentityStore>();
        Assert.IsNotNull(await identities.GetWorkspaceAsync(actor.TenantId, ownerA.TargetId!.Value, token));
        Assert.IsNotNull(await identities.GetWorkspaceAsync(actor.TenantId, ownerB.TargetId!.Value, token));

        BootstrapProfileSelection Selection(ResourceLifecycleTarget target, IReadOnlyList<BootstrapPackDeleteTarget> additional) =>
            new([], new(actor.TenantId, actor.WorkspaceId))
            {
                DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 2)
                {
                    Delete = new(target)
                    {
                        PackDeployment = new(archive.Identity, beforeA.Value.Uid, supplier),
                        AdditionalPackTargets = additional
                    }
                }
            };

        async Task<StoredResource<T>> ReadAsync<T>(ScopedResourceAddress address) where T : Resource =>
            await ReadOptionalAsync<T>(address) ?? throw new AssertFailedException($"Missing resource {address}.");

        async Task<StoredResource<T>?> ReadOptionalAsync<T>(ScopedResourceAddress address) where T : Resource
        {
            using var system = scopes.PushSystem();
            return await store.GetExactAsync<T>(address, token);
        }

        async Task<StoredResource<PackDeploymentResource>> DeploymentAsync(ResourceScopeRef owner)
        {
            using var system = scopes.PushSystem();
            return await deployments.GetAsync(owner, archive.Identity, token) ?? throw new AssertFailedException($"Missing deployment {owner}.");
        }

        async Task<StoredFlowVersion?> PublicationAsync(ResourceScopeRef owner)
        {
            using var system = scopes.PushSystem();
            return await flows.GetVersionExactAsync(owner, flow, "1.0.0", token);
        }
    }
}
