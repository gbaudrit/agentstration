using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task FlowPublicationAndActivationRequireSeparateTokenGrants()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "flow-publish-owner");
        var console = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(console);

        using var editor = await ClientAsync(AuthorizationPermissions.ResourcesWrite);
        using var publisher = await ClientAsync("flow-versions/publish");
        using var activator = await ClientAsync("flow-versions/set-active");
        const string versions = "/api/flows/absent-flow/versions";
        var draft = new { version = "1.0.0", activate = false };
        using var editDenied = await editor.PostAsJsonAsync(versions, draft);
        Assert.AreEqual(HttpStatusCode.Forbidden, editDenied.StatusCode);
        using var publishAllowed = await publisher.PostAsJsonAsync(versions, draft);
        Assert.AreEqual(HttpStatusCode.NotFound, publishAllowed.StatusCode);
        using var combinedDenied = await publisher.PostAsJsonAsync(versions, new { version = "1.0.0", activate = true });
        Assert.AreEqual(HttpStatusCode.Forbidden, combinedDenied.StatusCode);

        using var activateDenied = await publisher.PostAsync(versions + "/1.0.0/activate", null);
        Assert.AreEqual(HttpStatusCode.Forbidden, activateDenied.StatusCode);
        using var activateAllowed = await activator.PostAsync(versions + "/1.0.0/activate", null);
        Assert.AreEqual(HttpStatusCode.NotFound, activateAllowed.StatusCode);

        var scope = Uri.EscapeDataString($"/workspaces/{console.Context.WorkspaceId:D}");
        using var dataWriteDenied = await editor.PostAsJsonAsync($"/api/data-spaces/absent-space/writes?scopeRef={scope}&dataSpaceUid={Guid.NewGuid():D}",
            new { requestId = "write-permission-test", modelRevisionUid = Guid.NewGuid(), entitySetUid = Guid.NewGuid(), mode = "append", records = Array.Empty<object>() });
        Assert.AreEqual(HttpStatusCode.Forbidden, dataWriteDenied.StatusCode);
        using var problem = JsonDocument.Parse(await dataWriteDenied.Content.ReadAsStringAsync());
        Assert.AreEqual("data_space_access_denied", problem.RootElement.GetProperty("code").GetString());

        async Task<HttpClient> ClientAsync(string permission)
        {
            using var issued = await owner.PostAsJsonAsync("/api/identity/pat", new
            {
                name = "Flow publication permissions",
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
