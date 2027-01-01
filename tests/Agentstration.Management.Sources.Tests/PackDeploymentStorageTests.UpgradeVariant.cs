using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    [TestMethod]
    public async Task PackArchiveUpgradeReconcilesSelectedAliasAndOriginalDiscoveryProof()
    {
        using var root = new UpgradeDirectory();
        var actor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var owner = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var clock = new TestClock();
        var token = TestContext.CancellationToken;
        await using var host = CreateHost($"Data Source={Path.Combine(root.Path, "variant-upgrade.db")};Pooling=False", false, actor, actor, clock);
        var store = host.GetRequiredService<IResourceStore>();
        await store.InitializeAsync(token);
        await SeedWorkspaceAsync(host.GetRequiredService<IIdentityStore>(), actor, token);
        var context = host.GetRequiredService<CurrentRequestContext>();
        using var caller = context.Push(actor);
        var deployments = host.GetRequiredService<PackDeploymentService>();
        var coordinator = new BootstrapPackApplication(deployments, null!, store);
        var pack = new PackIdentity("fixture", "variant-maintenance");
        var previous = new PackArchivePin(pack, "1.0.0", "sha256:" + new string('a', 64));
        var next = new PackArchivePin(pack, "2.0.0", "sha256:" + new string('b', 64));
        var release = new PackDeploymentRelease(previous.Version, previous.ArchiveDigest[7..]);
        var content = "sha256:" + new string('c', 64);
        var fingerprint = ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(
            new { content, binding = (string?)null }, JsonSerializerOptions.Web));
        var logical = new ScopedResourceAddress(owner, pack.Namespace, ModelResourceKinds.ModelProfile, "declared");
        var selected = logical with { Name = "selected" };
        var discovery = new ScopedResourceAddress(owner, pack.Namespace, ConnectedServiceResourceKinds.ConnectedServiceOperationDiscovery, "discover");
        var history = await CreateFixtureAsync(discovery with { Name = "discovery-attempt" });
        var operation = await CreateFixtureAsync(discovery with { Kind = ConnectedServiceResourceKinds.ConnectedServiceOperation, Name = "operation" });
        var initialProfile = Profile(previous, "main", content);
        var initialActions = new[] { Action(logical, initialProfile), Action(discovery, initialProfile) };
        var installed = Guid.NewGuid();
        var initial = await deployments.BeginAsync(owner, pack, new(installed, release, ["main"]) { Variant = "ollama" }, null, token);
        var supplier = initial.Value.Definition.LatestAttempt.Profiles.Single().Uid;
        var before = await CreateModelAsync(logical, installed, "ollama");
        var initialPlan = BootstrapDeclarativePlanBuilder.Build(actor.PrincipalId, new(BootstrapDeclarativeSelectionMode.Explicit, 2),
            new(BootstrapProfileScope.Workspace, owner, null), "ollama", [initialProfile], initialActions, [], token,
            packDeployments: [new(previous, "ollama", ["main"], initial.Value.Uid, initial.ETag)]);
        var execution = BootstrapDeclarativeJournal.Approve(installed, initialPlan, initialPlan.Fingerprint, actor.PrincipalId);
        execution = await CommitAsync(execution, before, false);
        await coordinator.FinishAsync(execution, owner, true, token);
        using (context.PushSystem())
            _ = await store.PutExactAsync(owner, new BootstrapApplicationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = BootstrapKinds.BootstrapApplication,
                Metadata = new() { Name = installed.ToString("N") },
                ScopeRef = owner,
                Generation = 1,
                Definition = new()
                {
                    Scope = BootstrapProfileScope.Workspace,
                    Target = new(actor.TenantId, actor.WorkspaceId),
                    Digest = initialPlan.Fingerprint,
                    StartedAt = clock.GetUtcNow(),
                    Status = BootstrapApplicationStatus.Succeeded,
                    ActorPrincipalId = actor.PrincipalId,
                    DeclarativeExecution = execution
                }
            }, null, true, token);

        var original = (await deployments.GetAsync(owner, pack, token))!;
        var originalModel = original.Value.Definition.Active!.Profiles.Single().ManagedInventory.Single().Native;
        var switched = Guid.NewGuid();
        var transition = new PackDeploymentVariantTransition(installed,
            [new(supplier, PackDeploymentEffectKind.Managed, selected, originalModel, logical)]);
        var changing = await deployments.BeginAsync(owner, pack, new(switched, release, ["main"])
        { Variant = "foundry", VariantTransition = transition }, original.ETag, token);
        var after = await CreateModelAsync(selected, switched, "foundry");
        var selectedRevision = new ResourceIdentitySnapshot(after.Value.Uid, owner, selected.Namespace, selected.Kind, selected.Name,
            after.Value.Generation, null, after.ETag);
        changing = await deployments.RecordEffectAsync(owner, pack, switched,
            new(Guid.NewGuid(), supplier, PackDeploymentEffectKind.Managed, new(selectedRevision, fingerprint)), changing.ETag, token);
        var active = await deployments.FinishAsync(owner, pack, switched, PackDeploymentAttemptStatus.Succeeded, changing.ETag, token);
        Assert.AreEqual(installed, active.Value.Definition.Active!.DerivedEffectsApplicationId);

        var profile = Profile(next, "main", content);
        var model = Action(logical, profile) with
        {
            Kind = BootstrapDeclarativeActionKind.Retain,
            RetainedPackVariantModel = selected,
            ExpectedRevision = new(after.Value.Uid, after.Value.Generation, after.ETag, null),
            ExpectedGovernance = after.Value.Governance
        };
        var retainedDiscovery = Action(discovery, profile) with { Kind = BootstrapDeclarativeActionKind.Retain };
        var request = new BootstrapPackUpgradeRequest(active.Value.Uid, previous);
        var issues = new List<BootstrapDeclarativePlanIssue>();
        var candidate = await coordinator.DescribeAsync([profile], owner, "foundry", issues, token, includesArchiveUpgrade: true);
        var wrong = await coordinator.DescribeUpgradeAsync(request, owner, true, [profile],
            [model with { RetainedPackVariantModel = logical }, retainedDiscovery], candidate, issues, token);
        Assert.IsNull(wrong!.Single().Upgrade);
        Assert.AreEqual("bootstrap_pack_upgrade_impact_unknown", issues.Single().Code);
        issues.Clear();
        var approved = await coordinator.DescribeUpgradeAsync(request, owner, true, [profile], [model, retainedDiscovery], candidate, issues, token);
        Assert.HasCount(0, issues);
        var evidence = approved!.Single().Upgrade!;
        Assert.AreEqual(switched, evidence.ActiveApplicationUid);
        var proof = evidence.RetainedDerivedEffects!.Single();
        Assert.AreEqual(operation, proof.Outputs.Single());
        Assert.AreEqual(history, proof.DiscoveryHistory.Single());
        var plan = BootstrapDeclarativePlanBuilder.Build(actor.PrincipalId, new(BootstrapDeclarativeSelectionMode.Explicit, 0) { PackUpgrade = request },
            new(BootstrapProfileScope.Workspace, owner, null), "foundry", [profile], [model, retainedDiscovery], issues, token,
            packDeployments: approved);
        var upgraded = BootstrapDeclarativeJournal.Approve(Guid.NewGuid(), plan, plan.Fingerprint, actor.PrincipalId);
        upgraded = await CommitAsync(upgraded, after, true);
        await coordinator.FinishAsync(upgraded, owner, true, token);
        var final = (await deployments.GetAsync(owner, pack, token))!.Value.Definition.Active!;
        Assert.AreEqual(next.Version, final.Release.Version);
        Assert.AreEqual(upgraded.ApplicationId, final.ApplicationId);
        Assert.AreEqual(selectedRevision, final.VariantModels!.Single().Selected);
        Assert.IsNull(final.DerivedEffectsApplicationId);
        Assert.HasCount(2, final.Profiles.Single().BorrowedReferences);

        BootstrapDeclarativePlanAction Action(ScopedResourceAddress address, BootstrapProfileRevisionEvidence pin) =>
            new(address.Name, BootstrapDeclarativeActionKind.Create, address.Address, owner, new(address, content),
                null, null, [], ["selected"])
            { ExpectedPack = pin.Pack };

        async Task<StoredResource<ModelProfileResource>> CreateModelAsync(ScopedResourceAddress address, Guid application, string variant) =>
            await deployments.ReconcileVerifiedProfileResourceAsync(previous,
                new("main", "main", "1.0.0", application, owner, "model.yaml"), address, null, variant,
                ct => store.PutExactAsync(owner, new ModelProfileResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    ScopeRef = owner,
                    Kind = address.Kind,
                    Generation = 1,
                    Metadata = new() { Name = address.Name, Namespace = pack.Namespace },
                    Definition = new() { DisplayName = address.Name, Provider = new(variant), Model = new() { Name = "model" } }
                }, null, true, ct), token);

        async Task<BootstrapDerivedNativeRevision> CreateFixtureAsync(ScopedResourceAddress address)
        {
            var stored = await store.PutExactAsync(owner, new VariantUpgradeNative
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = owner,
                Kind = address.Kind,
                Generation = 1,
                Metadata = new() { Name = address.Name, Namespace = pack.Namespace }
            }, null, true, token);
            return new(address, new(stored.Value.Uid, stored.Value.Generation, stored.ETag, null));
        }

        async Task<BootstrapDeclarativeExecution> CommitAsync(BootstrapDeclarativeExecution current,
            StoredResource<ModelProfileResource> nativeModel, bool retaining)
        {
            current = BootstrapDeclarativeJournal.Claim(current, "fixture", clock.GetUtcNow(), TimeSpan.FromMinutes(2));
            foreach (var action in current.ApprovedPlan.Actions)
            {
                current = BootstrapDeclarativeJournal.Begin(current, current.Lease!, action.Id, clock.GetUtcNow());
                await coordinator.AdmitAsync(current, action, owner, token);
                var key = current.Steps.Single(step => step.Id == action.Id).Key;
                var isModel = action.Resource?.Kind == ModelResourceKinds.ModelProfile;
                var receipt = isModel
                    ? new BootstrapDeclarativeEffectReceipt(key, retaining ? selected : logical,
                        new(nativeModel.Value.Uid, nativeModel.Value.Generation, nativeModel.ETag, null))
                    : new BootstrapDeclarativeEffectReceipt(key, discovery, null)
                    {
                        Derived = new(discovery.Kind, "bootstrap-approved-" + key, retaining ? null : history.Revision.Uid,
                            retaining ? null : "fixture-run", retaining ? [operation] : [history, operation])
                    };
                if (retaining && isModel)
                    Assert.ThrowsExactly<DeclarativeBootstrapException>(() =>
                        BootstrapDeclarativeJournal.ValidateReceipt(current, action, receipt with { Address = logical }));
                await coordinator.RecordAsync(current, action, receipt, owner, isModel ? nativeModel.Value.Governance : null, token);
                current = BootstrapDeclarativeJournal.Commit(current, current.Lease!, action.Id, receipt, clock.GetUtcNow());
            }
            return current;
        }
    }

    private sealed record VariantUpgradeNative : Resource;
}
