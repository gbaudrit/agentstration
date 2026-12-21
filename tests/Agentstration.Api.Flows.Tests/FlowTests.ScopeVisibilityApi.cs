using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ExactFlowReadsOutsideTheWorkspaceHierarchyReturnNotFoundWithoutSubstitutingAHomonym(bool otherTenant, bool namespaced)
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var context = (await client.GetFromJsonAsync<ConsoleContextView>("/api/identity/context"))!.Context;
        var identities = factory.Services.GetRequiredService<IIdentityStore>();
        await identities.AddPlatformAdministratorAsync(new PlatformAdministrator(context.PrincipalId, DateTimeOffset.UtcNow), default);
        var owner = ResourceScopeRef.Workspace(context.WorkspaceId);
        client.DefaultRequestHeaders.Add(PrincipalResolutionMiddleware.WorkspaceHeader, context.WorkspaceId.ToString("D"));
        client.DefaultRequestHeaders.Add(RequestContextMiddleware.ConsoleContextHeader, owner.Value);
        var resourceNamespace = namespaced ? new ResourceNamespace("team") : ResourceNamespace.Default;
        var collection = namespaced ? "/api/namespaces/team/flows" : "/api/flows";
        var path = collection + "/workspace-collision";
        var request = new CreateFlowRequest("workspace-collision", "Original private description", "1.0.0", true, GraphOnlyDefinition())
        {
            Namespace = resourceNamespace
        };
        using var created = await client.PostAsJsonAsync(collection, request, JsonOptions);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var original = (await created.Content.ReadFromJsonAsync<FlowResponse>(JsonOptions))!;
        using var published = await client.PostAsJsonAsync(path + "/versions", new CreateFlowVersionRequest("1.0.0"));
        Assert.AreEqual(HttpStatusCode.Created, published.StatusCode, await published.Content.ReadAsStringAsync());
        Assert.AreEqual(original.Uid, (await client.GetFromJsonAsync<FlowResponse>(path + "?scopeRef=" + Uri.EscapeDataString(owner.Value), JsonOptions))!.Uid);

        var tenantId = otherTenant ? Guid.NewGuid() : context.TenantId;
        if (otherTenant)
            await identities.AddTenantAsync(new Tenant(tenantId, "other-tenant", "Other tenant", TenantStatus.Active, DateTimeOffset.UtcNow), default);
        var workspaceId = Guid.NewGuid();
        await identities.AddWorkspaceAsync(new Workspace(workspaceId, tenantId, "other-workspace", "Other workspace", WorkspaceStatus.Active, DateTimeOffset.UtcNow), default);
        client.DefaultRequestHeaders.Remove(PrincipalResolutionMiddleware.WorkspaceHeader);
        client.DefaultRequestHeaders.Add(PrincipalResolutionMiddleware.WorkspaceHeader, workspaceId.ToString("D"));
        client.DefaultRequestHeaders.Remove(RequestContextMiddleware.ConsoleContextHeader);
        client.DefaultRequestHeaders.Add(RequestContextMiddleware.ConsoleContextHeader, ResourceScopeRef.Workspace(workspaceId).Value);
        using var homonymResponse = await client.PostAsJsonAsync(collection, request with { Description = "Target homonym" }, JsonOptions);
        Assert.AreEqual(HttpStatusCode.Created, homonymResponse.StatusCode, await homonymResponse.Content.ReadAsStringAsync());
        var homonym = (await homonymResponse.Content.ReadFromJsonAsync<FlowResponse>(JsonOptions))!;
        Assert.AreNotEqual(original.Uid, homonym.Uid);
        Assert.AreEqual(homonym.Uid, (await client.GetFromJsonAsync<FlowResponse>(path, JsonOptions))!.Uid);

        foreach (var endpoint in new[] { path, path + "/versions", path + "/versions/1.0.0" })
        {
            using var response = await client.GetAsync(endpoint + "?scopeRef=" + Uri.EscapeDataString(owner.Value));
            var body = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, body);
            using var problem = JsonDocument.Parse(body);
            Assert.AreEqual("flow_not_found", problem.RootElement.GetProperty("title").GetString());
            Assert.IsNull(response.Headers.ETag);
            Assert.DoesNotContain("Original private description", body);
            Assert.DoesNotContain(original.Uid!.Value.ToString("D"), body);
            Assert.DoesNotContain(homonym.Uid!.Value.ToString("D"), body);
        }

        using var run = await client.PostAsJsonAsync(path + "/runs", new CreateFlowRunRequest(JsonSerializer.SerializeToElement(new { }))
        {
            DefinitionScopeRef = owner
        }, JsonOptions);
        Assert.AreEqual(HttpStatusCode.BadRequest, run.StatusCode, await run.Content.ReadAsStringAsync());
        using var executionProblem = JsonDocument.Parse(await run.Content.ReadAsStringAsync());
        Assert.AreEqual("flow_reference_outside_scope", executionProblem.RootElement.GetProperty("title").GetString());
    }
}
