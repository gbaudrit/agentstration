using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Agentstration.Tools.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class ToolCatalogueListingTests : ModelManagementApiTestBase
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task UnlistedToolCategoriesAndHooksKeepExactReadsAndTheHookStillDeniesInvocation()
    {
        var token = TestContext.CancellationToken;
        await using var factory = Factory();
        var request = await GetBootstrapContextAsync(factory);
        var owner = ResourceScopeRef.Workspace(request.WorkspaceId);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);
        const string ns = "tool.catalogue";
        const string categories = "/api/toolcategories";
        const string hooks = "/api/toolexecutionhooks";
        const string toolId = "catalogue-fixture";
        var category = await CreateAsync<ToolCategoryResource>(categories,
            new CreateToolCategoryRequest("retired-category", new() { DisplayName = "Retired category" }, ns, owner));
        var listedCategory = await CreateAsync<ToolCategoryResource>(categories,
            new CreateToolCategoryRequest("listed-category", new() { DisplayName = "Listed category" }, ns, owner));
        var hookProperties = new ToolExecutionHookProperties
        {
            DisplayName = "Fixture guard",
            Handler = ToolExecutionHookHandlers.Deny,
            Selector = new ToolExecutionHookSelector { Tools = [toolId] },
            Configuration = new Dictionary<string, JsonElement>
            {
                ["code"] = JsonSerializer.SerializeToElement("catalogue_denied"),
                ["message"] = JsonSerializer.SerializeToElement("The fixture guard denied the tool call.")
            }
        };
        var hook = await CreateAsync<ToolExecutionHookResource>(hooks,
            new CreateToolExecutionHookRequest("retired-hook", hookProperties, ns));
        var listedHook = await CreateAsync<ToolExecutionHookResource>(hooks,
            new CreateToolExecutionHookRequest("listed-hook", hookProperties with { Enabled = false }, ns));

        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var lifecycle = factory.Services.GetRequiredService<IResourceLifecycleStore>();
        using (scopes.PushSystem())
            foreach (var resource in new Resource[] { category.Value, hook.Value })
            {
                Assert.AreEqual(owner, resource.ScopeRef);
                await lifecycle.PutAsync(new(new(resource.Uid, new(owner, resource.Namespace, resource.Kind, resource.Name)), IsListed: false), null, token);
            }

        await VerifyAsync($"{categories}?resourceNamespace={ns}", category, listedCategory.Value,
            $"{categories}/{category.Value.Name}?resourceNamespace={ns}&scopeRef={Uri.EscapeDataString(owner.Value)}");
        await VerifyAsync(hooks, hook, listedHook.Value, $"{hooks}/{hook.Value.Name}?resourceNamespace={ns}");

        using var workspace = scopes.Push(request);
        var resolver = factory.Services.GetRequiredService<IToolExecutionHookResolver>();
        var context = new ToolExecutionContext
        {
            ToolCallId = "catalogue-call",
            InvocationId = "catalogue-call/attempt",
            ToolId = toolId,
            ToolName = toolId,
            TenantId = request.TenantId,
            WorkspaceId = new(request.WorkspaceId),
            PrincipalId = request.PrincipalId
        };
        var resolved = (await resolver.ResolveAsync(context, token))
            .Single(candidate => candidate.Identity.ResourceId == hook.Value.Address.ToString());
        var decision = await resolved.BeforeInvokeAsync(context, token);
        Assert.AreEqual(ToolExecutionHookDecisionKind.Deny, decision.Kind);
        Assert.AreEqual("catalogue_denied", decision.Code);

        async Task<(T Value, EntityTagHeaderValue ETag)> CreateAsync<T>(string path, object payload) where T : Resource
        {
            using var response = await client.PostAsJsonAsync(path, payload, token);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync(token));
            var value = await response.Content.ReadFromJsonAsync<T>(token);
            Assert.IsNotNull(value);
            Assert.IsNotNull(response.Headers.ETag);
            return (value, response.Headers.ETag);
        }

        async Task VerifyAsync<T>(string listPath, (T Value, EntityTagHeaderValue ETag) unlisted, T listed, string exactPath) where T : Resource
        {
            var visible = await client.GetFromJsonAsync<ValueResponse<T>>(listPath, token);
            Assert.IsNotNull(visible);
            Assert.IsTrue(visible.Value.Any(item => item.Uid == listed.Uid));
            Assert.IsFalse(visible.Value.Any(item => item.Uid == unlisted.Value.Uid));
            using var exact = await client.GetAsync(exactPath, token);
            Assert.AreEqual(HttpStatusCode.OK, exact.StatusCode, await exact.Content.ReadAsStringAsync(token));
            Assert.AreEqual(unlisted.ETag, exact.Headers.ETag);
            var retained = await exact.Content.ReadFromJsonAsync<T>(token);
            Assert.IsNotNull(retained);
            Assert.AreEqual(unlisted.Value.Uid, retained.Uid);
            Assert.AreEqual(unlisted.Value.ScopeRef, retained.ScopeRef);
        }
    }
}
