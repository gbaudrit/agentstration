using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class ContributionAccessAdministrationTests
{
    [TestMethod]
    public async Task DefaultOnlyAccessRemainsConfiguredAfterParentRevocationAndRestoresWithoutCopiedGrants()
    {
        var directory = Path.Combine(Path.GetTempPath(), "access-retained-default", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var host = await OpenAsync(directory);
            var services = host.Services;
            var factory = services.GetRequiredService<IRequestContextScopeFactory>();
            RequestContext consumer;
            using (factory.PushSystem()) consumer = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            using var admin = factory.PushInstance(consumer);
            var fixture = await SeedAsync(services);
            var related = services.GetRequiredService<ResourceRelatedAccessService>();
            var policies = services.GetRequiredService<IResourceAccessPolicyService>();
            var workspace = ResourceScopeRef.Workspace(consumer.WorkspaceId);
            var snapshot = await related.GetAsync(fixture.Registration.Uid, default);
            var saved = await related.SaveDraftAsync(fixture.Registration.Uid, new(snapshot.MembershipToken,
                snapshot.Resources.ToDictionary(item => item.Resource.Uid, item => item.Policy?.ETag), [], [workspace])
            {
                ParentPolicy = new(snapshot.Parent, []) { AllDescendantActions = [ResourceAccessAction.Discover, ResourceAccessAction.Use] },
                GrantParentAccessToMembers = true
            }, default);
            Assert.IsNotNull(saved.Defaults);
            Assert.IsTrue(saved.Resources.All(item => item.Policy is null));
            var parent = (await policies.GetAsync(fixture.Registration.Uid, default))!;
            var revoked = await policies.PutAsync(new(parent.Policy.Resource, []), parent.ETag, default);
            var request = new ResourceRelatedAccessPreviewRequest(saved.MembershipToken,
                saved.Resources.ToDictionary(item => item.Resource.Uid, item => item.Policy?.ETag), [], [workspace]);
            var preview = (await related.PreviewAsync(fixture.Registration.Uid, request, default)).Scopes.Single();
            Assert.IsTrue(preview.HasConfiguredAccess);
            Assert.IsFalse(preview.Evaluation.Eligible);
            Assert.IsTrue(preview.Resources.All(item => !item.Authorized && !item.Discoverable && !item.HasExplicitRule));
            await policies.PutAsync(parent.Policy, revoked.ETag, default);
            preview = (await related.PreviewAsync(fixture.Registration.Uid, request, default)).Scopes.Single();
            Assert.IsTrue(preview.Evaluation.Eligible);
            Assert.IsTrue(preview.Resources.Single(item => item.ResourceUid == fixture.Tool.Uid).Authorized);
            Assert.IsTrue((await related.GetAsync(fixture.Registration.Uid, default)).Resources.All(item => item.Policy is null));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
