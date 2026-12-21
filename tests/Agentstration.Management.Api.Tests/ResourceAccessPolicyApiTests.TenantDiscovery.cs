using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class ResourceAccessPolicyApiTests
{
    [TestMethod]
    [DataRow("modelproviders")]
    [DataRow("modelprofiles")]
    public async Task TenantDiscoveryOpensTheSameResourceAndOnlyPropagatesWhenRequested(string collection)
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var policies = factory.Services.GetRequiredService<IResourceAccessPolicyService>();
        var store = factory.Services.GetRequiredService<IResourceStore>();
        Resource resource;
        ResourceAccessIdentity identity;
        using (scopes.PushInstance(context))
        {
            resource = collection == "modelproviders"
                ? (await store.ListAllAsync<ModelProviderResource>(ModelResourceKinds.ModelProvider, default)).First().Value
                : (await store.ListAllAsync<ModelProfileResource>(ModelResourceKinds.ModelProfile, default)).First().Value;
            identity = new(resource.Uid, ResourceScopeRef.Instance, resource.Namespace, resource.Kind, resource.Generation);
        }

        var path = $"/api/{collection}/{Uri.EscapeDataString(resource.Name)}?scopeRef=%2Finstance&resourceNamespace={Uri.EscapeDataString(resource.Namespace.Value)}";
        var tenant = ResourceScopeRef.Tenant(context.TenantId);
        using var tenantClient = factory.CreateClient();
        SelectConsoleContext(tenantClient, tenant);
        using var workspaceClient = factory.CreateClient();
        SelectConsoleContext(workspaceClient, ResourceScopeRef.Workspace(context.WorkspaceId));

        var grant = new ResourceAccessGrant(tenant, [ResourceAccessAction.Discover]);
        await SetGrantsAsync([grant]);
        await AssertTenantDiscoveryAsync();
        await AssertReadAsync(workspaceClient, HttpStatusCode.NotFound);

        await SetGrantsAsync([]);
        await AssertReadAsync(tenantClient, HttpStatusCode.NotFound);

        await SetGrantsAsync([grant with { IncludeDescendants = true }]);
        await AssertTenantDiscoveryAsync();
        await AssertReadAsync(workspaceClient, HttpStatusCode.OK);

        await SetGrantsAsync([]);
        await AssertReadAsync(tenantClient, HttpStatusCode.NotFound);
        await AssertReadAsync(workspaceClient, HttpStatusCode.NotFound);

        async Task SetGrantsAsync(IReadOnlyList<ResourceAccessGrant> grants)
        {
            using var scope = scopes.PushInstance(context);
            var current = await policies.GetAsync(resource.Uid, default);
            await policies.PutAsync(new(identity, grants), current?.ETag, default);
        }

        async Task AssertTenantDiscoveryAsync()
        {
            await AssertReadAsync(tenantClient, HttpStatusCode.OK);
            var listed = await tenantClient.GetFromJsonAsync<JsonElement>($"/api/{collection}");
            Assert.IsTrue(listed.GetProperty("value").EnumerateArray().Any(value => value.GetProperty("name").GetString() == resource.Name));
            using var useDecision = await tenantClient.PostAsJsonAsync($"/api/resource-access-policies/{resource.Uid}/evaluate",
                new EvaluateResourceAccessRequest(identity, tenant, ResourceAccessAction.Use));
            Assert.AreEqual(HttpStatusCode.OK, useDecision.StatusCode);
            Assert.IsFalse((await useDecision.Content.ReadFromJsonAsync<ResourceAccessDecision>())!.Allowed);
        }

        async Task AssertReadAsync(HttpClient client, HttpStatusCode expected)
        {
            using var response = await client.GetAsync(path);
            Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync());
            if (expected == HttpStatusCode.OK)
            {
                var saved = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.AreEqual(resource.Uid, saved.GetProperty("uid").GetGuid());
            }
        }
    }
}
