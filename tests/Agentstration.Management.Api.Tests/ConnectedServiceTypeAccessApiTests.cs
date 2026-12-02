using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class ConnectedServiceApiTests
{
    [TestMethod]
    public async Task AncestorTypeConsumptionUsesLiveResourcePoliciesWithoutMutatingItsDefinition()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var context = await GetBootstrapContextAsync(factory);
        var owner = ResourceScopeRef.Workspace(context.WorkspaceId);
        var services = factory.Services;
        var scopes = services.GetRequiredService<IRequestContextScopeFactory>();
        var store = services.GetRequiredService<IResourceStore>();
        var policies = services.GetRequiredService<IResourceAccessPolicyService>();
        var management = services.GetRequiredService<ConnectedServiceManagementService>();
        StoredResource<ConnectedServiceTypeResource> type;
        using (scopes.PushSystem())
            type = (await store.GetExactAsync<ConnectedServiceTypeResource>(new(ResourceScopeRef.Instance,
                ResourceNamespace.Default, ConnectedServiceResourceKinds.ConnectedServiceType, "http-endpoint"), default))!;
        Assert.IsEmpty(type.Value.Definition.UsePolicy.Grants);
        var version = type.Value.Definition.Versions.Single(value => value.Version == type.Value.Definition.PreferredVersion);
        var service = new ConnectedServiceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedService,
            Metadata = new() { Name = "workspace-http" },
            ScopeRef = owner,
            Definition = new()
            {
                DisplayName = "Workspace HTTP",
                Type = new() { Type = new(type.Value.Name, type.Value.ScopeRef, type.Value.Namespace), TypeUid = type.Value.Uid,
                    Version = version.Version, SchemaDigest = version.SchemaDigest },
                Options = JsonSerializer.SerializeToElement(new { }),
                Bindings = [new() { InputId = "baseUrl", Kind = ConnectedServiceBindingKind.Literal,
                    Literal = JsonSerializer.SerializeToElement("https://example.test/news") }]
            }
        };
        using var actor = scopes.Push(context);
        await Assert.ThrowsExactlyAsync<ConnectedServiceAccessDeniedException>(() => management.ValidateForCreateAsync(service, default));
        ResourceAccessPolicyResponse allowed;
        using (scopes.PushSystem())
            allowed = await policies.PutAsync(new(new(type.Value.Uid, ResourceScopeRef.Instance, type.Value.Namespace, type.Value.Kind),
                [new(owner, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, default);
        await management.ValidateForCreateAsync(service, default);
        await Assert.ThrowsExactlyAsync<ConnectedServiceTypeRevisionException>(() => management.ValidateForCreateAsync(service with
        { Definition = service.Definition with { Type = service.Definition.Type with { TypeUid = Guid.NewGuid() } } }, default));
        using (scopes.PushSystem())
        {
            var saved = (await store.GetExactAsync<ConnectedServiceTypeResource>(new(ResourceScopeRef.Instance,
                type.Value.Namespace, type.Value.Kind, type.Value.Name), default))!;
            Assert.AreEqual(type.ETag, saved.ETag);
            Assert.AreEqual(type.Value.Generation, saved.Value.Generation);
            Assert.IsEmpty(saved.Value.Definition.UsePolicy.Grants);
            await policies.PutAsync(allowed.Policy with { Grants = [new(owner, [ResourceAccessAction.Discover])
                { DeniedActions = [ResourceAccessAction.Use] }] }, allowed.ETag, default);
        }
        await Assert.ThrowsExactlyAsync<ConnectedServiceAccessDeniedException>(() => management.ValidateForCreateAsync(service, default));
    }
}
