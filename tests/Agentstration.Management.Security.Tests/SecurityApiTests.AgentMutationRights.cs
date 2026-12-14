using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Agents.Contracts;
using Agentstration.Identity;
using Agentstration.Infrastructure.Agents;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task CreatingAndUpdatingAnAgentRequireDifferentTokenGrants()
    {
        await using var factory = Factory("Local").WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Singleton<IModelProfileReferenceValidator, DeferredModelProfileReferenceValidator>())));
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "agent-write-owner");
        var console = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(console);
        using var creator = await ClientAsync("agents/create");
        using var editor = await ClientAsync("agents/update");
        using var viewer = await ClientAsync("agents/list");
        const string path = "/api/agents/scoped-agent";
        var request = new AgentResourceRequest
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "scoped-agent" },
            Definition = new() { DisplayName = "Scoped Agent", Instructions = "Return a test acknowledgement.", ModelProfile = new("default") }
        };

        using var deniedAbsent = await viewer.PutAsJsonAsync(path, request);
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedAbsent.StatusCode);
        using var editorCannotCreate = await editor.PutAsJsonAsync(path, request);
        Assert.AreEqual(HttpStatusCode.Forbidden, editorCannotCreate.StatusCode);
        using var created = await creator.PutAsJsonAsync(path, request);
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode, await created.Content.ReadAsStringAsync());
        using var deniedPresent = await viewer.PutAsJsonAsync(path, request);
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedPresent.StatusCode);
        using var before = JsonDocument.Parse(await deniedAbsent.Content.ReadAsStringAsync());
        using var after = JsonDocument.Parse(await deniedPresent.Content.ReadAsStringAsync());
        Assert.AreEqual(before.RootElement.GetProperty("detail").GetString(), after.RootElement.GetProperty("detail").GetString());
        var changed = request with { Definition = request.Definition with { DisplayName = "Scoped Agent updated" } };
        using var creatorCannotUpdate = await creator.PutAsJsonAsync(path, changed);
        Assert.AreEqual(HttpStatusCode.Forbidden, creatorCannotUpdate.StatusCode);
        using var updated = await editor.PutAsJsonAsync(path, changed);
        Assert.AreEqual(HttpStatusCode.OK, updated.StatusCode, await updated.Content.ReadAsStringAsync());

        async Task<HttpClient> ClientAsync(string permission)
        {
            using var issued = await owner.PostAsJsonAsync("/api/identity/pat", new
            {
                name = "Agent mutation client",
                workspaceId = console.Context.WorkspaceId,
                permissions = new[] { permission },
                expiresAt = DateTimeOffset.UtcNow.AddDays(1)
            });
            Assert.AreEqual(HttpStatusCode.Created, issued.StatusCode);
            using var token = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            var client = UnredirectedClient(factory);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.RootElement.GetProperty("token").GetString());
            return client;
        }
    }
}
