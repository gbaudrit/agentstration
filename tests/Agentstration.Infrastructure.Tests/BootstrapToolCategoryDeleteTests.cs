using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.SystemGraph;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Systems;
using Agentstration.Systems.Contracts;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using PostgreSqlContext = Agentstration.ResourceManagement.Storage.PostgreSql.ResourceManagementDbContext;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapToolCategoryDeleteTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Approved Tool Category Delete on SQLite")]
    [DataRow(true, DisplayName = "Approved Tool Category Delete on PostgreSQL")]
    public async Task ApprovedDeletePreservesMemberToolsAndExactAdministrativeReferences(bool postgres)
    {
        using var root = new Fixture();
        await using var host = root.Open(postgres);
        if (postgres)
        {
            await using var database = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync();
            await database.Database.MigrateAsync();
        }
        var (category, tool, foreign) = await root.SeedAsync(host);
        var target = Target(category.Value);
        var store = host.GetRequiredService<IResourceStore>();
        var lifecycle = host.GetRequiredService<IResourceLifecycleStore>();
        var contexts = host.GetRequiredService<CurrentRequestContext>();
        StoredResource<SystemResource> system;
        ResourceLifecycleTarget alternative;
        using (contexts.PushSystem())
        {
            system = await store.PutExactAsync(root.Owner, new SystemResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SystemResourceKinds.System,
                Metadata = new() { Name = "system" },
                ScopeRef = root.Owner,
                Generation = 1,
                Definition = new("System", null, [new(target.Uid, root.Owner, target.Address.Namespace, target.Address.Kind, target.Address.Name)])
            }, null, true, default);
            alternative = Target((await SaveCategoryAsync(store, root.Owner, "alternative")).Value);
            await lifecycle.PutAsync(new(alternative, IsDeprecated: true, Replacement: target), null, default);
        }

        var (worker, _) = root.Worker(host);
        var selected = root.Selection(target);
        var plan = (await worker.PreviewAsync(selected, root.Actor, default)).DeclarativePlan!;
        Assert.IsTrue(plan.CanApprove);
        var effect = plan.Actions.Single();
        Assert.AreEqual(BootstrapDeclarativeActionKind.Delete, effect.Kind);
        Assert.AreEqual(target, effect.Delete?.Target);
        Assert.AreEqual("tool-category-presentation-only", effect.Delete?.ImpactBasis);
        Assert.IsFalse(effect.Delete!.ObservedGraph.GloballyComplete);
        Assert.AreEqual(category.ETag, effect.ExpectedRevision?.ETag);
        Assert.IsNotNull(await ReadCategoryAsync(host, target.Address));

        var application = await worker.StartAsync(Request(selected, plan.Fingerprint), root.Actor, default);
        Assert.IsTrue(await worker.ProcessNextAsync(default));
        var committed = (await worker.GetApplicationAsync(application.Name, root.Actor, default))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, committed.Status);
        var step = committed.DeclarativeExecution!.Steps.Single();
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State);
        Assert.AreEqual(effect.ExpectedRevision, step.Receipt?.Revision);
        Assert.AreEqual(step.Key, step.Receipt?.ActionKey);
        Assert.IsNull(await ReadCategoryAsync(host, target.Address));

        using var owner = contexts.PushSystem();
        Assert.AreEqual(foreign.ETag, (await store.GetExactAsync<ToolCategoryResource>(Target(foreign.Value).Address, default))?.ETag);
        Assert.AreEqual(tool.ETag, (await store.GetExactAsync<ToolResource>(new(root.Owner, tool.Value.Namespace, tool.Value.Kind, tool.Value.Name), default))?.ETag);
        var group = await store.GetExactAsync<SystemResource>(new(root.Owner, system.Value.Namespace, system.Value.Kind, system.Value.Name), default);
        Assert.AreEqual(system.ETag, group?.ETag);
        Assert.AreEqual(target.Uid, group?.Value.Definition.Members.Single().Uid);
        Assert.AreEqual(target, (await lifecycle.GetAsync(alternative, default))?.State.Replacement);
        var replacement = await SaveCategoryAsync(store, root.Owner, target.Address.Name);
        Assert.AreNotEqual(target.Uid, replacement.Value.Uid);
        Assert.IsNull((await root.Lifecycle(host).GetAsync(alternative.Uid, null, default)).State.Replacement);
    }

    [TestMethod]
    [DataRow("truncated", "bootstrap_delete_impact_unknown")]
    [DataRow("consumer", "bootstrap_delete_in_use")]
    public async Task UnknownOrConflictingImpactBlocksApproval(string shape, string code)
    {
        using var root = new Fixture { Impact = shape };
        await using var host = root.Open();
        var (category, _, _) = await root.SeedAsync(host);
        var target = Target(category.Value);
        var (worker, _) = root.Worker(host);
        var selected = root.Selection(target);
        var plan = (await worker.PreviewAsync(selected, root.Actor, default)).DeclarativePlan!;
        Assert.IsFalse(plan.CanApprove);
        Assert.AreEqual(code, plan.Issues.Single().Code);
        var refusal = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            worker.StartAsync(Request(selected, plan.Fingerprint), root.Actor, default));
        Assert.AreEqual("bootstrap_plan_blocked", refusal.Message);
        Assert.AreEqual(category.ETag, (await ReadCategoryAsync(host, target.Address))?.ETag);
    }

    [TestMethod]
    [DataRow(false, "truncated")]
    [DataRow(false, "consumer")]
    [DataRow(false, "other-profile")]
    [DataRow(false, "drift")]
    [DataRow(false, "denied")]
    [DataRow(false, "sibling")]
    [DataRow(false, "other-deployment")]
    public async Task PackManagedDeletePreviewRequiresExactOwnershipAndCompleteImpact(bool postgres, string outcome)
    {
        using var root = new Fixture { Impact = outcome, PermitDelete = outcome != "denied" };
        await using var host = root.Open(postgres);
        if (postgres)
        {
            await using var database = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync();
            await database.Database.MigrateAsync();
        }
        var (_, tool, foreign) = await root.SeedAsync(host);
        var (managed, installed, pack) = await root.SeedManagedAsync(host, root.Owner, outcome == "other-profile");
        StoredResource<ToolCategoryResource>? sibling = null;
        if (outcome == "sibling")
            (sibling, _, pack) = await root.SeedManagedAsync(host, foreign.Value.ScopeRef!.Value, false);
        var target = Target(managed.Value);
        var selection = root.Selection(target, pack);
        if (outcome == "other-deployment")
            await root.SeedOtherBorrowerAsync(host, managed);
        var context = host.GetRequiredService<CurrentRequestContext>();
        var store = host.GetRequiredService<IResourceStore>();
        var expectedETag = managed.ETag;
        if (outcome == "drift")
        {
            using var system = context.PushSystem();
            using var authority = host.GetRequiredService<IResourceGovernanceContext>().PushExact(managed.Value.Governance, target.Address);
            expectedETag = (await store.PutExactAsync(root.Owner, managed.Value with
            { Generation = 2, Definition = managed.Value.Definition with { DisplayName = "Changed" } }, managed.ETag, false, default)).ETag;
        }

        var (worker, _) = root.Worker(host);
        if (outcome is "denied" or "drift" or "other-profile" or "sibling" or "other-deployment")
        {
            var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => worker.PreviewAsync(selection, root.Actor, default));
            Assert.AreEqual(outcome switch
            {
                "denied" or "sibling" => "bootstrap_delete_authority_required",
                "drift" => "bootstrap_delete_target_changed",
                _ => "bootstrap_delete_in_use"
            }, failure.Message);
        }
        else
        {
            var plan = (await worker.PreviewAsync(selection, root.Actor, default)).DeclarativePlan!;
            var action = plan.Actions.Single();
            Assert.IsFalse(plan.CanApprove);
            Assert.AreEqual(outcome == "consumer" ? "bootstrap_delete_in_use" : "bootstrap_delete_impact_unknown", plan.Issues.Single().Code);
            Assert.AreEqual(new BootstrapPackDeleteEvidence(pack, installed.Value.Definition.Active!.ApplicationId, installed.ETag),
                action.Delete?.PackDeployment);
            Assert.AreEqual(target, action.Delete!.Target);
            Assert.IsFalse(action.Delete.ObservedGraph.GloballyComplete);
            Assert.AreEqual(expectedETag, action.ExpectedRevision?.ETag);
            var blocked = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
                worker.StartAsync(Request(selection, plan.Fingerprint), root.Actor, default));
            Assert.AreEqual("bootstrap_plan_blocked", blocked.Message);
        }

        using var read = context.PushSystem();
        Assert.AreEqual(expectedETag, (await store.GetExactAsync<ToolCategoryResource>(target.Address, default))?.ETag);
        Assert.AreEqual(installed.ETag, (await store.GetExactAsync<PackDeploymentResource>(
            new(root.Owner, installed.Value.Namespace, installed.Value.Kind, installed.Value.Name), default))?.ETag);
        Assert.AreEqual(foreign.ETag, (await store.GetExactAsync<ToolCategoryResource>(Target(foreign.Value).Address, default))?.ETag);
        if (sibling is not null)
            Assert.AreEqual(sibling.ETag, (await store.GetExactAsync<ToolCategoryResource>(Target(sibling.Value).Address, default))?.ETag);
        Assert.AreEqual(tool.ETag, (await store.GetExactAsync<ToolResource>(new(root.Owner, tool.Value.Namespace, tool.Value.Kind, tool.Value.Name), default))?.ETag);
    }

    [TestMethod]
    [DataRow(false, "execute")]
    [DataRow(true, "execute")]
    [DataRow(false, "recover")]
    [DataRow(false, "borrowed-after-approval")]
    public async Task ApprovedPackToolCategoryRemovalCommitsExactInventoryAndReceipts(bool postgres, string outcome)
    {
        using var root = new Fixture();
        await using var host = root.Open(postgres);
        if (postgres)
        {
            await using var database = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync();
            await database.Database.MigrateAsync();
        }
        var (_, tool, foreign) = await root.SeedAsync(host);
        var (category, a, pack) = await root.SeedManagedAsync(host, root.Owner, false, tool.Value);
        var (sibling, b, _) = await root.SeedManagedAsync(host, foreign.Value.ScopeRef!.Value, false);
        var target = Target(category.Value);
        var selection = root.Selection(target, pack);
        var (worker, _) = root.Worker(host);
        var preview = (await worker.PreviewAsync(selection, root.Actor, default)).DeclarativePlan!;
        Assert.IsTrue(preview.CanApprove);
        Assert.AreEqual("pack-tool-category-presentation-only", preview.Actions.Single().Delete?.ImpactBasis);
        Assert.IsFalse(preview.Actions.Single().Delete!.ObservedGraph.GloballyComplete);
        Assert.AreEqual(category.ETag, (await ReadCategoryAsync(host, target.Address))?.ETag);
        var application = await worker.StartAsync(Request(selection, preview.Fingerprint), root.Actor, default);
        if (outcome == "recover")
        {
            await root.CommitWithoutJournalAsync(host, application, pack, a, category);
            root.Clock.Advance(TimeSpan.FromSeconds(31));
        }
        if (outcome == "borrowed-after-approval")
            await root.SeedOtherBorrowerAsync(host, category);

        var (resumed, _) = root.Worker(host);
        Assert.IsTrue(await resumed.ProcessNextAsync(default));
        var committed = (await resumed.GetApplicationAsync(application.Name, root.Actor, default))!.Definition;
        var step = committed.DeclarativeExecution!.Steps.Single();
        using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
        var store = host.GetRequiredService<IResourceStore>();
        var deployment = await store.GetExactAsync<PackDeploymentResource>(new(root.Owner, a.Value.Namespace, a.Value.Kind, a.Value.Name), default);
        Assert.IsNotNull(deployment);
        if (outcome == "borrowed-after-approval")
        {
            Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, step.State);
            Assert.AreEqual("bootstrap_delete_in_use", step.Code);
            Assert.AreEqual(a.ETag, deployment.ETag);
            Assert.AreEqual(category.ETag, (await store.GetExactAsync<ToolCategoryResource>(target.Address, default))?.ETag);
        }
        else
        {
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, committed.Status);
            Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State);
            Assert.AreEqual(step.Key, step.Receipt?.ActionKey);
            Assert.AreEqual(preview.Actions.Single().ExpectedRevision, step.Receipt?.Revision);
            Assert.AreEqual(1, step.Attempts);
            Assert.IsNull(await store.GetExactAsync<ToolCategoryResource>(target.Address, default));
            Assert.AreEqual(a.Value.Definition.Active!.Release, deployment.Value.Definition.Active!.Release);
            Assert.IsEmpty(deployment.Value.Definition.Active.Profiles.Single(profile => profile.Deployment.Uid == pack.ProfileDeploymentUid).ManagedInventory);
            Assert.AreEqual(category.Value.Uid, deployment.Value.Definition.ToolCategoryRemovals!.Single().Native.Uid);
            Assert.AreEqual(step.Key, deployment.Value.Definition.ToolCategoryRemovals!.Single().ActionKey);

            var (history, deployments, context) = root.History(host);
            var id = committed.DeclarativeExecution.ApplicationId;
            using (root.UseInstance(context))
            {
                var historical = await history.GetAsync(root.Owner, id, default);
                Assert.IsNotNull(historical);
                Assert.AreEqual(BootstrapApplicationStatus.Succeeded, historical.Status);
                Assert.AreEqual(new BootstrapDeclarationEffectCounts(0, 0, 1), historical.Declaration?.CommittedEffects);
                Assert.AreEqual(BootstrapResourceDisposition.Delete, historical.Resources.Single().Disposition);
            }
            using (root.UseWorkspace(context, root.Owner))
            {
                var inventory = (await deployments.GetInventoryAsync(root.Owner, pack.Identity, pack.ProfileDeploymentUid, default))!;
                CollectionAssert.AreEqual(new[] { id }, inventory.RemovalApplicationIds.ToArray());
            }
        }
        Assert.AreEqual(tool.ETag, (await store.GetExactAsync<ToolResource>(new(root.Owner, tool.Value.Namespace, tool.Value.Kind, tool.Value.Name), default))?.ETag);
        Assert.AreEqual(sibling.ETag, (await store.GetExactAsync<ToolCategoryResource>(Target(sibling.Value).Address, default))?.ETag);
        Assert.AreEqual(b.ETag, (await store.GetExactAsync<PackDeploymentResource>(
            new(sibling.Value.ScopeRef!.Value, b.Value.Namespace, b.Value.Kind, b.Value.Name), default))?.ETag);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Partially applied Pack removal history on SQLite")]
    [DataRow(true, DisplayName = "Partially applied Pack removal history on PostgreSQL")]
    public async Task PackRemovalHistoryReopensCommittedAndBlockedEffectsAtTheExactProfile(bool postgres)
    {
        using var root = new Fixture();
        await using var host = root.Open(postgres);
        if (postgres)
        {
            await using var database = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync();
            await database.Database.MigrateAsync();
        }
        var (_, _, foreign) = await root.SeedAsync(host);
        var (category, installed, pack) = await root.SeedManagedAsync(host, root.Owner, borrowed: false, additionalName: "second");
        var otherOwner = foreign.Value.ScopeRef!.Value;
        var (_, _, otherPack) = await root.SeedManagedAsync(host, otherOwner, borrowed: false);
        var secondAddress = Target(category.Value).Address with { Name = "second" };
        var second = (await ReadCategoryAsync(host, secondAddress))!;

        var primary = root.Selection(Target(category.Value), pack);
        var request = primary with
        {
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 2)
            {
                Delete = primary.DeclarativePlanOptions!.Delete! with
                {
                    AdditionalPackTargets = [new(Target(second.Value), pack.ProfileDeploymentUid)]
                }
            }
        };
        var (worker, _) = root.Worker(host);
        var preview = (await worker.PreviewAsync(request, root.Actor, default)).DeclarativePlan!;
        Assert.IsTrue(preview.CanApprove, string.Join(", ", preview.Issues.Select(issue => issue.Code)));
        var application = await worker.StartAsync(Request(request, preview.Fingerprint), root.Actor, default);
        var applicationId = application.Definition.DeclarativeExecution!.ApplicationId;
        Assert.IsTrue(await worker.ProcessNextAsync(default));
        var committedTarget = preview.Actions[0].Delete!.Target;
        var waitingTarget = preview.Actions[1].Delete!.Target;
        Assert.IsNull(await ReadCategoryAsync(host, committedTarget.Address));
        await root.SeedOtherBorrowerAsync(host, (await ReadCategoryAsync(host, waitingTarget.Address))!);
        Assert.IsTrue(await worker.ProcessNextAsync(default));
        var refusal = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            worker.ResumeDeclarativeAsync(application.Name, new(preview.Fingerprint), root.Actor, default));
        Assert.AreEqual("bootstrap_execution_requires_new_approval", refusal.Message);

        await using var reopened = root.Open(postgres);
        var (history, deployments, context) = root.History(reopened);
        using (root.UseInstance(context))
        {
            var result = await history.GetAsync(root.Owner, applicationId, default);
            Assert.IsNotNull(result);
            Assert.AreEqual(BootstrapApplicationStatus.Interrupted, result.Status);
            Assert.AreEqual(root.Owner, result.Scope);
            Assert.AreEqual(new BootstrapDeclarationEffectCounts(0, 0, 1), result.Declaration?.CommittedEffects);
            Assert.AreEqual(BootstrapDeclarativeStepState.Committed, result.Declaration!.Effects[0].State);
            Assert.AreEqual(committedTarget.Uid, result.Declaration.Effects[0].Receipt?.Revision?.Uid);
            Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, result.Declaration.Effects[1].State);
            Assert.AreEqual("bootstrap_delete_in_use", result.Declaration.Effects[1].Code);
            Assert.IsNull(result.Declaration.Effects[1].Receipt);
            var removed = result.Resources.Single();
            Assert.AreEqual(BootstrapResourceDisposition.Delete, removed.Disposition);
            Assert.AreEqual(committedTarget.Uid, removed.ResourceUid);
            Assert.AreEqual(pack.Identity.ToString(), removed.Pack);
            Assert.IsFalse(removed.ResourceAvailable);
            Assert.AreEqual(applicationId, (await history.FindDeclarationsAsync(root.Owner, new(ResourceUid: committedTarget.Uid), default)).Single().Id);
            Assert.IsNull(await history.GetAsync(otherOwner, applicationId, default));
        }
        Assert.IsNotNull(await ReadCategoryAsync(reopened, waitingTarget.Address));

        using (root.UseWorkspace(context, root.Owner))
        {
            var details = (await deployments.GetInventoryAsync(root.Owner, pack.Identity, pack.ProfileDeploymentUid, default))!;
            CollectionAssert.AreEqual(new[] { applicationId }, details.RemovalApplicationIds.ToArray());
            Assert.AreEqual(waitingTarget.Uid, details.ManagedInventory.Single().Uid);
            Assert.AreEqual(installed.Value.Definition.LatestAttempt.ApplicationId, details.Deployment.LatestAttempt?.ApplicationId);
            var otherProfile = installed.Value.Definition.ProfileDeployments.Single(profile => profile.Uid != pack.ProfileDeploymentUid).Uid;
            Assert.IsEmpty((await deployments.GetInventoryAsync(root.Owner, pack.Identity, otherProfile, default))!.RemovalApplicationIds);
        }
        using (root.UseWorkspace(context, otherOwner))
            Assert.IsEmpty((await deployments.GetInventoryAsync(otherOwner, otherPack.Identity, otherPack.ProfileDeploymentUid, default))!.RemovalApplicationIds);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ApprovedDeleteStopsOnNativeRevisionOrImpactDrift(bool changeRevision)
    {
        using var root = new Fixture();
        await using var host = root.Open();
        var (category, _, _) = await root.SeedAsync(host);
        var target = Target(category.Value);
        var (worker, _) = root.Worker(host);
        var selected = root.Selection(target);
        var preview = await worker.PreviewAsync(selected, root.Actor, default);
        var application = await worker.StartAsync(Request(selected, preview.Digest), root.Actor, default);
        if (changeRevision)
        {
            using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
            await host.GetRequiredService<IResourceStore>().PutExactAsync(root.Owner, category.Value with
            { Generation = 2, Definition = category.Value.Definition with { DisplayName = "Changed" } }, category.ETag, false, default);
        }
        else root.Impact = "consumer";

        Assert.IsTrue(await worker.ProcessNextAsync(default));
        var halted = (await worker.GetApplicationAsync(application.Name, root.Actor, default))!.Definition.DeclarativeExecution!.Steps.Single();
        Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, halted.State);
        Assert.AreEqual(changeRevision ? "bootstrap_delete_target_changed" : "bootstrap_delete_impact_changed", halted.Code);
        Assert.AreEqual(target.Uid, (await ReadCategoryAsync(host, target.Address))?.Value.Uid);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ManagedCategoryOrMissingDeletePermissionCannotBeApproved(bool managed)
    {
        using var root = new Fixture { PermitDelete = managed };
        await using var host = root.Open();
        var (category, _, _) = await root.SeedAsync(host, managed);
        var target = Target(category.Value);
        var (worker, _) = root.Worker(host);
        var refusal = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => worker.PreviewAsync(root.Selection(target), root.Actor, default));
        Assert.AreEqual("bootstrap_delete_authority_required", refusal.Message);
        Assert.AreEqual(category.ETag, (await ReadCategoryAsync(host, target.Address))?.ETag);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InterruptedDeleteIsNeverInferredOrReplayed(bool recreate)
    {
        using var root = new Fixture();
        string applicationId;
        string fingerprint;
        ResourceLifecycleTarget target;
        Guid? recreatedUid = null;
        await using (var host = root.Open())
        {
            var (category, _, _) = await root.SeedAsync(host);
            target = Target(category.Value);
            var (worker, writer) = root.Worker(host);
            var selection = root.Selection(target);
            fingerprint = (await worker.PreviewAsync(selection, root.Actor, default)).Digest;
            applicationId = (await worker.StartAsync(Request(selection, fingerprint), root.Actor, default)).Name;

            using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
            var store = host.GetRequiredService<IResourceStore>();
            var saved = (await store.GetExactAsync<BootstrapApplicationResource>(new(root.Owner, ResourceNamespace.Default,
                BootstrapKinds.BootstrapApplication, applicationId), default))!;
            var claim = BootstrapDeclarativeJournal.Claim(saved.Value.Definition.DeclarativeExecution!, "departed", root.Clock.GetUtcNow(), TimeSpan.FromSeconds(30));
            var running = BootstrapDeclarativeJournal.Begin(claim, claim.Lease!, claim.Steps.Single().Id, root.Clock.GetUtcNow());
            await store.PutExactAsync(root.Owner, saved.Value with { Definition = saved.Value.Definition with { DeclarativeExecution = running } }, saved.ETag, false, default);
            await writer.DeleteApprovedAsync(root.Owner, target.Address.Namespace, target.Address.Name, target.Uid,
                category.Value.Generation, category.ETag, default);
            if (recreate)
                recreatedUid = (await SaveCategoryAsync(store, root.Owner, target.Address.Name)).Value.Uid;
        }

        root.Clock.Advance(TimeSpan.FromSeconds(31));
        await using var reopened = root.Open();
        var (resumed, _) = root.Worker(reopened);
        Assert.IsTrue(await resumed.ProcessNextAsync(default));
        var interrupted = (await resumed.GetApplicationAsync(applicationId, root.Actor, default))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Interrupted, interrupted.Status);
        var uncertain = interrupted.DeclarativeExecution!.Steps.Single();
        Assert.AreEqual(BootstrapDeclarativeStepState.Uncertain, uncertain.State);
        Assert.AreEqual(1, uncertain.Attempts);
        Assert.IsNull(uncertain.Receipt);
        var refusal = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            resumed.ResumeDeclarativeAsync(applicationId, new(fingerprint), root.Actor, default));
        Assert.AreEqual("bootstrap_execution_reconciliation_required", refusal.Message);
        Assert.AreEqual(recreatedUid, (await ReadCategoryAsync(reopened, target.Address))?.Value.Uid);
    }

    private static ApplyBootstrapProfilesRequest Request(BootstrapProfileSelection selection, string fingerprint) =>
        new([], fingerprint, Target: selection.Target, RequestId: Guid.NewGuid()) { DeclarativePlanOptions = selection.DeclarativePlanOptions };

    private static ResourceLifecycleTarget Target(ToolCategoryResource category) => new(category.Uid,
        new(category.ScopeRef!.Value, category.Namespace, category.Kind, category.Name));

    private static async Task<StoredResource<ToolCategoryResource>?> ReadCategoryAsync(IServiceProvider host, ScopedResourceAddress address)
    {
        using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
        return await host.GetRequiredService<IResourceStore>().GetExactAsync<ToolCategoryResource>(address, default);
    }

    private static Task<StoredResource<ToolCategoryResource>> SaveCategoryAsync(IResourceStore store, ResourceScopeRef owner, string name, ToolResource? tool = null) =>
        store.PutExactAsync(owner, new ToolCategoryResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = owner,
            Kind = ToolResourceKinds.ToolCategory,
            Metadata = new() { Name = name },
            Generation = 1,
            Definition = new() { DisplayName = name, Tools = tool is null ? [] : [new(tool.Name, owner, tool.Namespace)] }
        }, null, true, default);

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("bootstrap-tool-category-delete-");
        private readonly Guid tenant = Guid.NewGuid();
        private readonly Guid workspace = Guid.NewGuid();
        private readonly Guid foreignWorkspace = Guid.NewGuid();
        public Guid Actor { get; } = Guid.NewGuid();
        public FakeTimeProvider Clock { get; } = new();
        public ResourceScopeRef Owner => ResourceScopeRef.Workspace(workspace);
        public bool PermitDelete { get; init; } = true;
        public string? Impact { get; set; }

        public ServiceProvider Open(bool postgres = false)
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(directory.FullName, "app.db")};Pooling=False";
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
            return BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres, Clock);
        }

        public BootstrapProfileSelection Selection(ResourceLifecycleTarget target, BootstrapPackDeleteSelection? pack = null) => new([], new(tenant, workspace))
        {
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 1) { Delete = new(target) { PackDeployment = pack } }
        };

        public async Task<(StoredResource<ToolCategoryResource> Category, StoredResource<ToolResource> Tool, StoredResource<ToolCategoryResource> Foreign)>
            SeedAsync(IServiceProvider host, bool managed = false)
        {
            var store = host.GetRequiredService<IResourceStore>();
            var identities = host.GetRequiredService<IIdentityStore>();
            using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
            await store.InitializeAsync(default);
            await identities.AddTenantAsync(new(tenant, $"tool-delete-{tenant:N}", "Tool Delete", TenantStatus.Active, Clock.GetUtcNow()), default);
            await identities.AddWorkspaceAsync(new(workspace, tenant, "target", "Target", WorkspaceStatus.Active, Clock.GetUtcNow()), default);
            await identities.AddWorkspaceAsync(new(foreignWorkspace, tenant, "other", "Other", WorkspaceStatus.Active, Clock.GetUtcNow()), default);
            var tool = await store.PutExactAsync(Owner, new ToolResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.Tool,
                Metadata = new() { Name = "member" },
                ScopeRef = Owner,
                Generation = 1,
                Definition = new() { DisplayName = "Member" }
            }, null, true, default);
            var foreign = await SaveCategoryAsync(store, ResourceScopeRef.Workspace(foreignWorkspace), "category");
            var governance = host.GetRequiredService<IResourceGovernanceContext>();
            using var authority = managed ? governance.PushExact(ResourceGovernance.Pack("installation", "pack", "1.0.0"),
                new(Owner, ResourceNamespace.Default, ToolResourceKinds.ToolCategory, "category")) : null;
            return (await SaveCategoryAsync(store, Owner, "category", tool.Value), tool, foreign);
        }

        public (BootstrapProfileManagementService Worker, ToolCategoryService Writer) Worker(IServiceProvider host)
        {
            var context = host.GetRequiredService<CurrentRequestContext>();
            var store = host.GetRequiredService<IResourceStore>();
            var identities = host.GetRequiredService<IIdentityStore>();
            var platform = new Mock<IPlatformAuthorizationService>();
            platform.Setup(value => value.IsPlatformAdministratorAsync(Actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var operations = Operations(host, platform.Object);
            var references = Mock.Of<IResourceReferenceResolver>(MockBehavior.Strict);
            var writer = new ToolCategoryService(store, references, operations);

            var access = new Mock<ISystemGraphAuthorization>();
            access.Setup(value => value.GetContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                Assert.AreEqual(Actor, context.ActorPrincipalId);
                Assert.AreEqual(Owner, ResourceScopeRef.Workspace(context.Current.WorkspaceId));
                return new SystemGraphReadContext("workspace", [Owner]);
            });
            access.Setup(value => value.EvaluateAsync(It.IsAny<SystemGraphIdentity>(), It.IsAny<SystemGraphReadContext>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(new SystemGraphAccess(true, true));
            var catalog = new ResourceIdentityCatalog(store, []);
            var graph = new SystemGraphQueryService([new ToolSystemGraphContributor(store, catalog, references), new SystemModelGraphContributor(store, catalog)],
                access.Object, Clock, new SystemGraphReadScope(context));
            var impact = new Mock<ISystemGraphImpactService>(MockBehavior.Strict);
            impact.Setup(value => value.AnalyzeAsync(It.IsAny<SystemGraphImpactQuery>(), It.IsAny<CancellationToken>()))
                .Returns(async (SystemGraphImpactQuery query, CancellationToken token) =>
                {
                    var observed = await graph.AnalyzeAsync(query, token);
                    return Impact switch
                    {
                        "truncated" => observed with { Truncated = true },
                        "consumer" => observed with { Paths = [new([query.Root, "consumer"], [], "recorded-dependency-review")] },
                        _ => observed
                    };
                });
            return (new(null!, null!, null!, identities, platform.Object, context, store, Mock.Of<ISecurityAuditWriter>(), Clock, new(),
                packApplication: new(Deployments(host, operations), null!), lifecycleImpact: impact.Object, planToolCategories: writer,
                packDeleteScopes: operations), writer);
        }

        public async Task<(StoredResource<ToolCategoryResource>, StoredResource<PackDeploymentResource>, BootstrapPackDeleteSelection)> SeedManagedAsync(
            IServiceProvider host, ResourceScopeRef owner, bool borrowed, ToolResource? tool = null, string? additionalName = null)
        {
            var contexts = host.GetRequiredService<CurrentRequestContext>();
            var store = host.GetRequiredService<IResourceStore>();
            var tracker = Deployments(host, Operations(host, Mock.Of<IPlatformAuthorizationService>()));
            using var system = contexts.PushSystem();
            var identity = new PackIdentity("fixture", "managed-delete");
            var release = new PackDeploymentRelease("1.0.0", new string('a', 64));
            var archive = new PackArchivePin(identity, release.Version, "sha256:" + release.ArchiveSha256);
            var application = Guid.NewGuid();
            var admitted = await tracker.BeginAsync(owner, identity, new(application, release, ["supplier", "consumer"]), null, default);
            var supplier = admitted.Value.Definition.LatestAttempt.Profiles.Single(profile => profile.Profile == "supplier");
            var consumer = admitted.Value.Definition.LatestAttempt.Profiles.Single(profile => profile.Profile == "consumer");
            var (managed, recorded, receipt) = await AddCategoryAsync("category", admitted.ETag);
            if (borrowed)
                recorded = await tracker.RecordEffectAsync(owner, identity, application,
                    new(Guid.NewGuid(), consumer.Uid, PackDeploymentEffectKind.Borrowed, receipt), recorded.ETag, default);
            if (additionalName is not null)
                (_, recorded, _) = await AddCategoryAsync(additionalName, recorded.ETag);
            var active = await tracker.FinishAsync(owner, identity, application, PackDeploymentAttemptStatus.Succeeded, recorded.ETag, default);
            return (managed, active, new(identity, active.Value.Uid, supplier.Uid));

            async Task<(StoredResource<ToolCategoryResource>, StoredResource<PackDeploymentResource>, PackDeployedResource)> AddCategoryAsync(
                string name, string expectedETag)
            {
                var address = new ScopedResourceAddress(owner, identity.Namespace, ToolResourceKinds.ToolCategory, name);
                var operation = new ResourceBootstrapApplication("supplier", "supplier", release.Version, application, owner, $"{name}.yaml");
                var resource = await tracker.ReconcileVerifiedProfileResourceAsync(archive, operation, address, null, null,
                    token => store.PutExactAsync(owner, new ToolCategoryResource
                    {
                        ApiVersion = ResourceApiVersions.CoreV1,
                        ScopeRef = owner,
                        Kind = address.Kind,
                        Metadata = new() { Name = address.Name, Namespace = address.Namespace },
                        Generation = 1,
                        Definition = new() { DisplayName = "Managed category", Tools = tool is null ? [] : [new(tool.Name, owner, tool.Namespace)] }
                    }, null, true, token), default);
                var effect = new PackDeployedResource(new(resource.Value.Uid, owner, address.Namespace, address.Kind, address.Name, 1, null, resource.ETag));
                var deployment = await tracker.RecordEffectAsync(owner, identity, application,
                    new(Guid.NewGuid(), supplier.Uid, PackDeploymentEffectKind.Managed, effect), expectedETag, default);
                return (resource, deployment, effect);
            }
        }

        public (BootstrapVersionHistory History, PackDeploymentService Deployments, CurrentRequestContext Context) History(IServiceProvider host)
        {
            var context = host.GetRequiredService<CurrentRequestContext>();
            var platform = new Mock<IPlatformAuthorizationService>();
            platform.Setup(value => value.IsPlatformAdministratorAsync(Actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var operations = Operations(host, platform.Object);
            var store = host.GetRequiredService<IResourceStore>();
            var resolver = host.GetRequiredService<IResourceScopeResolver>();
            var history = new BootstrapVersionHistory(store, context, null!, new EphemeralDataProtectionProvider(), Clock, new(),
                resolver, new ResourceIdentityCatalog(store, []), Mock.Of<IWorkplaceRepository>(), operations, context, platform.Object);
            return (history, Deployments(host, operations), context);
        }

        public IDisposable UseInstance(CurrentRequestContext context) => context.PushInstance(new(Actor, tenant, workspace));

        public IDisposable UseWorkspace(CurrentRequestContext context, ResourceScopeRef owner) =>
            context.Push(new(Actor, tenant, owner.TargetId!.Value));

        public async Task SeedOtherBorrowerAsync(IServiceProvider host, StoredResource<ToolCategoryResource> managed)
        {
            using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
            var tracker = Deployments(host, Operations(host, Mock.Of<IPlatformAuthorizationService>()));
            var identity = new PackIdentity("fixture", "external-borrower");
            var application = Guid.NewGuid();
            var admitted = await tracker.BeginAsync(Owner, identity, new(application, new("1.0.0", new string('b', 64)), ["consumer"]), null, default);
            var category = managed.Value;
            var receipt = new PackDeployedResource(new(category.Uid, Owner, category.Namespace, category.Kind, category.Name, category.Generation, null, managed.ETag));
            var recorded = await tracker.RecordEffectAsync(Owner, identity, application,
                new(Guid.NewGuid(), admitted.Value.Definition.LatestAttempt.Profiles.Single().Uid, PackDeploymentEffectKind.Borrowed, receipt), admitted.ETag, default);
            _ = await tracker.FinishAsync(Owner, identity, application, PackDeploymentAttemptStatus.Succeeded, recorded.ETag, default);
        }

        public async Task CommitWithoutJournalAsync(IServiceProvider host, BootstrapApplicationResource application,
            BootstrapPackDeleteSelection pack, StoredResource<PackDeploymentResource> deployment, StoredResource<ToolCategoryResource> category)
        {
            using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
            var store = host.GetRequiredService<IResourceStore>();
            var tracker = Deployments(host, Operations(host, Mock.Of<IPlatformAuthorizationService>()));
            var saved = (await store.GetExactAsync<BootstrapApplicationResource>(
                new(Owner, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, application.Name), default))!;
            var claim = BootstrapDeclarativeJournal.Claim(saved.Value.Definition.DeclarativeExecution!, "departed", Clock.GetUtcNow(), TimeSpan.FromSeconds(30));
            var running = BootstrapDeclarativeJournal.Begin(claim, claim.Lease!, claim.Steps.Single().Id, Clock.GetUtcNow());
            _ = await store.PutExactAsync(Owner, saved.Value with
            { Definition = saved.Value.Definition with { DeclarativeExecution = running } }, saved.ETag, false, default);
            var native = category.Value;
            var receipt = new PackDefinitionRemovalReceipt(running.ApplicationId, running.Steps.Single().Key, pack.DeploymentUid,
                pack.ProfileDeploymentUid, deployment.Value.Definition.Active!.ApplicationId, deployment.ETag,
                new(native.Uid, Owner, native.Namespace, native.Kind, native.Name, native.Generation, null, category.ETag));
            await tracker.RemoveDefinitionAsync(pack.Identity, receipt, native.Governance, default);
        }

        private ResourceScopeOperationService Operations(IServiceProvider host, IPlatformAuthorizationService platform)
        {
            var context = host.GetRequiredService<CurrentRequestContext>();
            var authorization = new Mock<IAuthorizationService>();
            if (!PermitDelete)
                authorization.Setup(value => value.EnsurePermissionAsync(It.IsAny<RequestContext>(), AuthorizationPermissions.ResourcesDelete,
                    It.IsAny<CancellationToken>())).ThrowsAsync(new AuthorizationDeniedException(AuthorizationPermissions.ResourcesDelete));
            return new(context, context, authorization.Object, platform, host.GetRequiredService<IIdentityStore>(),
                host.GetRequiredService<IResourceScopeResolver>());
        }

        private PackDeploymentService Deployments(IServiceProvider host, ResourceScopeOperationService operations) =>
            new(host.GetRequiredService<IResourceStore>(), operations, new(host.GetRequiredService<IResourceScopeResolver>()),
                host.GetRequiredService<IResourceGovernanceContext>(), Clock);

        public ResourceLifecycleService Lifecycle(IServiceProvider host)
        {
            var context = host.GetRequiredService<CurrentRequestContext>();
            return new(new ResourceIdentityCatalog(host.GetRequiredService<IResourceStore>(), []), host.GetRequiredService<IResourceLifecycleStore>(),
                new ResourceScopeOperationService(context, context, Mock.Of<IAuthorizationService>(), Mock.Of<IPlatformAuthorizationService>(),
                    host.GetRequiredService<IIdentityStore>(), host.GetRequiredService<IResourceScopeResolver>()),
                Mock.Of<IResourceAccessPolicyService>(MockBehavior.Strict), host.GetRequiredService<IResourceGovernanceContext>(), Mock.Of<ISecurityAuditWriter>());
        }

        public void Dispose() => directory.Delete(recursive: true);
    }
}
