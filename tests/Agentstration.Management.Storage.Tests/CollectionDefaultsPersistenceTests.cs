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
    public async Task CollectionDefaultsAndExplicitOverridesSurviveRestartAndApplyToVerifiedFutureMembers()
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-collection-defaults", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Fixture fixture;
            RequestContext consumer;
            using (var host = await OpenAsync(directory))
            {
                var services = host.Services;
                using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
                consumer = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
                fixture = await SeedAsync(services);
                var policies = services.GetRequiredService<IResourceAccessPolicyService>();
                var template = new ResourceAccessPolicy(fixture.Registration, []) { AllDescendantActions = Actions };
                await policies.PutAsync(template, null, default);
                var administration = services.GetRequiredService<ResourceCollectionAdministrationService>();
                Assert.IsTrue(await administration.InitializeAccessAsync(template, true, default));
                Assert.IsTrue(await administration.InitializeActivationAsync(fixture.Registration, true, true, true, default));
                Assert.IsFalse(await administration.InitializeActivationAsync(fixture.Registration, true, true, false, default));
                await services.GetRequiredService<IResourceOperationalStateStore>().PutAsync(ToolAccessService.Identity(fixture.Tool), false, null, default);
            }
            using (var host = await OpenAsync(directory))
            {
                var services = host.Services;
                var contexts = services.GetRequiredService<IRequestContextScopeFactory>();
                using var system = contexts.PushSystem();
                var access = services.GetRequiredService<ToolAccessService>();
                Assert.IsFalse(await access.IsEnabledAsync(fixture.Tool, default));
                var rules = services.GetRequiredService<IResourceCollectionRuleStore>();
                var saved = await rules.GetAsync(fixture.Registration, default);
                Assert.IsNotNull(saved);
                Assert.IsTrue(saved.Rule.Enabled);
                Assert.IsNull(saved.Rule.ActivationMembers, "Future selection is persisted explicitly.");
                var store = services.GetRequiredService<IResourceStore>();
                StoredResource<ToolResource> future;
                using (services.GetRequiredService<IResourceGovernanceContext>().Push(fixture.Tool.Governance))
                    future = await store.PutExactAsync(ResourceScopeRef.Instance, fixture.Tool with
                    { Uid = Guid.Empty, ETag = null, Metadata = new() { Name = "late-tool" }, Definition = fixture.Tool.Definition with { ExternalId = "late" } }, null, true, default);
                Assert.IsTrue(await access.IsEnabledAsync(future.Value, default));
                Assert.IsFalse(future.Value.Definition.Enabled);
                Assert.IsTrue((await access.CanUseAsync(future.Value, ResourceScopeRef.Workspace(consumer.WorkspaceId), default)).Allowed);
                Assert.IsNull(await services.GetRequiredService<IResourceOperationalStateStore>().GetAsync(ToolAccessService.Identity(future.Value), default));
                await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => rules.PutAsync(saved.Rule, "wrong-etag", default));
                using (contexts.Push(consumer))
                    await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => rules.PutAsync(saved.Rule, saved.ETag, default));
                Assert.AreEqual(saved.ETag, (await rules.GetAsync(fixture.Registration, default))!.ETag);
                var administration = services.GetRequiredService<ResourceCollectionAdministrationService>();
                var snapshot = await services.GetRequiredService<ResourceRelatedAccessService>().GetAsync(fixture.Registration.Uid, default);
                await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => administration.PutDefaultsAsync(fixture.Registration.Uid,
                    new(saved.Rule, "stale-membership"), saved.ETag, default));
                await Assert.ThrowsExactlyAsync<ResourceAccessPolicyException>(() => administration.PutDefaultsAsync(fixture.Registration.Uid,
                    new(saved.Rule with { ActivationMembers = [Guid.NewGuid()] }, snapshot.MembershipToken), saved.ETag, default));
                var cleared = await administration.PutDefaultsAsync(fixture.Registration.Uid,
                    new(saved.Rule with { Enabled = null, ActivationMembers = null }, snapshot.MembershipToken), saved.ETag, default);
                Assert.IsNull(cleared.Rule.Enabled);
                Assert.IsNotNull(cleared.Rule.Access);
                Assert.IsFalse(await access.IsEnabledAsync(future.Value, default));
                Assert.IsFalse(await access.IsEnabledAsync(fixture.Tool, default));
                Assert.IsTrue((await access.CanUseAsync(future.Value, ResourceScopeRef.Workspace(consumer.WorkspaceId), default)).Allowed);
                Assert.AreEqual(cleared.ETag, (await administration.GetDefaultsAsync(fixture.Registration.Uid, default))!.ETag);
                using (contexts.Push(consumer))
                    await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => administration.PutDefaultsAsync(fixture.Registration.Uid,
                        new(cleared.Rule, snapshot.MembershipToken), cleared.ETag, default));
            }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }
}
