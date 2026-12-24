using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class ContributionAccessAdministrationTests
{
    [TestMethod]
    [DataRow("all")]
    [DataRow("tenant")]
    [DataRow("workspace")]
    public async Task CombinedAccessDraftPreviewsAndSavesWithoutChangingActivationOrIndependentDenials(string target)
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-access-draft", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var host = await OpenAsync(directory);
            var services = host.Services;
            using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var consumer = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            var fixture = await SeedAsync(services);
            var related = services.GetRequiredService<ResourceRelatedAccessService>();
            var policies = services.GetRequiredService<IResourceAccessPolicyService>();
            var workspace = ResourceScopeRef.Workspace(consumer.WorkspaceId);
            var tenant = ResourceScopeRef.Tenant(consumer.TenantId);
            var toolIdentity = ToolAccessService.Identity(fixture.Tool);
            await policies.PutAsync(new(toolIdentity, [new(workspace, []) { DeniedActions = Actions }]), null, default);
            var snapshot = await related.GetAsync(fixture.Registration.Uid, default);
            var parent = new ResourceAccessPolicy(fixture.Registration with { Generation = 1 }, target == "all" ? [] :
                [new(target == "tenant" ? tenant : workspace, Actions, target == "tenant")])
                { AllDescendantActions = target == "all" ? Actions : [] };
            ResourceRelatedAccessPreviewRequest Request(string membership) => new(membership,
                snapshot.Resources.ToDictionary(item => item.Resource.Uid, item => item.Policy?.ETag), [], [tenant, workspace])
                { ParentPolicy = parent, GrantParentAccessToMembers = true, DefaultsETag = snapshot.Defaults?.ETag };
            var request = Request(snapshot.MembershipToken);
            var preview = await related.PreviewAsync(fixture.Registration.Uid, request, default);
            var proposed = preview.Scopes.Single(row => row.ConsumerScopeRef == workspace);
            Assert.IsTrue(proposed.Evaluation.Eligible);
            Assert.IsFalse(proposed.Resources.Single(item => item.ResourceUid == fixture.Tool.Uid).Authorized, "Independent denial must survive a grouped grant.");
            Assert.IsTrue(proposed.Resources.Single(item => item.ResourceUid == fixture.SetUid).Authorized);
            Assert.AreEqual(target != "workspace", preview.Scopes.Single(row => row.ConsumerScopeRef == tenant).Evaluation.Eligible);
            Assert.IsNull(await policies.GetAsync(fixture.Registration.Uid, default), "Preview must never save parent rights.");
            Assert.IsNull(await services.GetRequiredService<IResourceCollectionRuleStore>().GetAsync(fixture.Registration, default));
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => related.SaveDraftAsync(fixture.Registration.Uid, Request("forged"), default));
            await Assert.ThrowsExactlyAsync<ResourceAccessPolicyException>(() => related.SaveDraftAsync(fixture.Registration.Uid,
                request with { Changes = [new(workspace, ResourceRelatedAccessMode.Allow, [Guid.NewGuid()], true)] }, default));
            Assert.IsNull(await policies.GetAsync(fixture.Registration.Uid, default));
            using (services.GetRequiredService<IRequestContextScopeFactory>().Push(consumer))
                await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => related.SaveDraftAsync(fixture.Registration.Uid, request, default));
            var committed = await related.SaveDraftAsync(fixture.Registration.Uid, request, default);
            Assert.IsNull((await policies.GetAsync(fixture.Registration.Uid, default))!.Policy.Resource.Generation,
                "Grouped administrative access follows the live UID after checking the reviewed generation.");
            Assert.IsNotNull(committed.Defaults?.Rule.Access);
            Assert.IsNull(committed.Defaults.Rule.Enabled, "Granting access must not activate any feature.");
            CollectionAssert.AreEquivalent(snapshot.Resources.Where(item => !ResourceCollectionAdministrationService.IsTechnical(item.Resource.Kind))
                .Select(item => item.Resource.Uid).ToArray(), committed.Defaults.Rule.AccessMembers!.ToArray());
            var effective = await related.PreviewAsync(fixture.Registration.Uid,
                new(committed.MembershipToken, committed.Resources.ToDictionary(item => item.Resource.Uid, item => item.Policy?.ETag), [], [workspace]), default);
            CollectionAssert.AreEquivalent(proposed.Resources.Where(item => item.Authorized).Select(item => item.ResourceUid).ToArray(),
                effective.Scopes.Single().Resources.Where(item => item.Authorized).Select(item => item.ResourceUid).ToArray());
            Assert.IsNull(await services.GetRequiredService<IResourceOperationalStateStore>().GetAsync(toolIdentity, default));
            var savedParent = (await policies.GetAsync(fixture.Registration.Uid, default))!;
            await policies.PutAsync(savedParent.Policy with { Grants = [], AllDescendantActions = [] }, savedParent.ETag, default);
            Assert.AreEqual(0, (await related.EvaluateAsync(fixture.Registration.Uid, workspace, default)).Usable);
            var revoked = (await policies.GetAsync(fixture.Registration.Uid, default))!;
            await policies.PutAsync(parent, revoked.ETag, default);
            Assert.IsTrue((await related.EvaluateAsync(fixture.Registration.Uid, workspace, default)).Usable > 0);
            Assert.HasCount(2, (await policies.GetAsync(fixture.Tool.Uid, default))!.Policy.Grants.Single().DeniedActions);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task AtomicAccessStoreRejectsAStaleReviewedMemberWithoutSavingTheParentOrDefaults()
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-access-atomic", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var host = await OpenAsync(directory);
            var services = host.Services;
            using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var consumer = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            var fixture = await SeedAsync(services);
            var policies = services.GetRequiredService<IResourceAccessPolicyService>();
            var tool = ToolAccessService.Identity(fixture.Tool);
            await policies.PutAsync(new(tool, [new(ResourceScopeRef.Workspace(consumer.WorkspaceId), []) { DeniedActions = Actions }]), null, default);
            var parent = new ResourceAccessPolicy(fixture.Registration, []) { AllDescendantActions = Actions };
            var commit = new ResourceAccessAdministrationCommit([new(fixture.Registration, null), new(tool, null)], [parent], fixture.Registration,
                new(fixture.Registration) { Access = parent, AccessMembers = [tool.Uid] }, null);
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => services.GetRequiredService<IResourceAccessAdministrationStore>().CommitAsync(commit, default));
            Assert.IsNull(await policies.GetAsync(fixture.Registration.Uid, default));
            Assert.IsNull(await services.GetRequiredService<IResourceCollectionRuleStore>().GetAsync(fixture.Registration, default));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }
    [TestMethod]
    public async Task DatabaseConflictRollsBackParentPoliciesAndCollectionDefaultsTogether()
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-access-rollback", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var host = await OpenAsync(directory);
            var services = host.Services;
            using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var consumer = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            var fixture = await SeedAsync(services);
            var policies = services.GetRequiredService<IResourceAccessPolicyService>();
            var tool = ToolAccessService.Identity(fixture.Tool);
            var original = await policies.PutAsync(new(tool, [new(ResourceScopeRef.Workspace(consumer.WorkspaceId), []) { DeniedActions = Actions }]), null, default);
            // A same-UID insert colliding after the reads exercises rollback during the database write.
            var collision = tool with { Kind = "Agent" };
            var parent = new ResourceAccessPolicy(fixture.Registration, []) { AllDescendantActions = Actions };
            var commit = new ResourceAccessAdministrationCommit([new(fixture.Registration, null), new(collision, null)],
                [parent, new(collision, [])], fixture.Registration, new(fixture.Registration) { Access = parent }, null);
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => services.GetRequiredService<IResourceAccessAdministrationStore>().CommitAsync(commit, default));
            Assert.IsNull(await policies.GetAsync(fixture.Registration.Uid, default));
            Assert.IsNull(await services.GetRequiredService<IResourceCollectionRuleStore>().GetAsync(fixture.Registration, default));
            Assert.AreEqual(original.ETag, (await policies.GetAsync(tool.Uid, default))!.ETag);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [TestMethod]
    [DataRow(ResourceRelatedAccessMode.Allow)]
    [DataRow(ResourceRelatedAccessMode.Inherit)]
    public async Task BulkRefusalCannotBeBypassedByACollectionDefaultAndRestoringKeepsIndependentRefusals(ResourceRelatedAccessMode restore)
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-access-bulk-refusal", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var host = await OpenAsync(directory);
            var services = host.Services;
            using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var consumer = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            var fixture = await SeedAsync(services);
            var workspace = ResourceScopeRef.Workspace(consumer.WorkspaceId);
            var related = services.GetRequiredService<ResourceRelatedAccessService>();
            var policies = services.GetRequiredService<IResourceAccessPolicyService>();
            var flow = new ResourceAccessIdentity(fixture.FlowUid, ResourceScopeRef.Instance, ResourceNamespace.Default, "Flow");
            await policies.PutAsync(new(flow, [new(workspace, []) { DeniedActions = Actions }]), null, default);
            var snapshot = await related.GetAsync(fixture.Registration.Uid, default);
            ResourceRelatedAccessPreviewRequest Request(ResourceRelatedAccessSnapshot current, ResourceRelatedAccessMode? mode, string? parentEtag) =>
                new(current.MembershipToken, current.Resources.ToDictionary(item => item.Resource.Uid, item => item.Policy?.ETag),
                    mode is { } value ? [new(workspace, value)] : [], [workspace])
                {
                    ParentPolicy = mode is null ? new(fixture.Registration, []) { AllDescendantActions = Actions } : null,
                    GrantParentAccessToMembers = mode is null, ParentPolicyETag = parentEtag, DefaultsETag = current.Defaults?.ETag
                };
            snapshot = await related.SaveDraftAsync(fixture.Registration.Uid, Request(snapshot, null, null), default);
            var parentEtag = (await policies.GetAsync(fixture.Registration.Uid, default))!.ETag;
            var deny = Request(snapshot, ResourceRelatedAccessMode.Deny, parentEtag);
            var preview = await related.PreviewAsync(fixture.Registration.Uid, deny, default);
            Assert.IsFalse(preview.Scopes.Single().Resources.Single(item => item.ResourceUid == fixture.Tool.Uid).Authorized,
                "ToolSet membership must not escape a refusal through the Extension's default.");
            snapshot = await related.SaveDraftAsync(fixture.Registration.Uid, deny, default);
            Assert.AreEqual(0, (await related.EvaluateAsync(fixture.Registration.Uid, workspace, default)).Usable);
            Assert.AreEqual(fixture.Registration.Uid, (await policies.GetAsync(fixture.Tool.Uid, default))!.Policy.Grants.Single().SourceResourceUid);
            snapshot = await related.SaveDraftAsync(fixture.Registration.Uid, Request(snapshot, restore, parentEtag), default);
            var restored = await related.PreviewAsync(fixture.Registration.Uid, Request(snapshot, null, parentEtag) with
                { ParentPolicy = null, GrantParentAccessToMembers = false }, default);
            Assert.IsTrue(restored.Scopes.Single().Resources.Single(item => item.ResourceUid == fixture.Tool.Uid).Authorized);
            Assert.IsFalse(restored.Scopes.Single().Resources.Single(item => item.ResourceUid == fixture.FlowUid).Authorized);
            Assert.IsNull(await policies.GetAsync(fixture.Tool.Uid, default),
                "Restoring ToolSet inheritance removes the collection override instead of leaving a synthetic empty policy.");
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

}
