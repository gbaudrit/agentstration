using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Resources;
using Agentstration.Runtime.Contracts;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task WorkspaceMetricsReadDoesNotGrantExportOrInstanceMetrics()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "runtime-metrics-owner");
        var console = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(console);
        using var reader = await ClientAsync(["observability-metrics/read-runs"]);
        var snapshot = await reader.GetFromJsonAsync<RuntimeAssignmentMetrics>("/api/runtime/metrics");
        Assert.IsNotNull(snapshot);
        Assert.AreEqual(ResourceScopeRef.Workspace(console.Context.WorkspaceId), snapshot.ScopeRef);
        Assert.IsFalse(snapshot.Partial);

        using var deniedExport = await reader.GetAsync("/api/runtime/metrics/export");
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedExport.StatusCode);
        using var deniedInstance = await reader.GetAsync("/api/runtime/metrics?context=%2Finstance");
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedInstance.StatusCode);

        using var exporter = await ClientAsync(["observability-metrics/read-runs", "observability-metrics/export"]);
        using var csv = await exporter.GetAsync("/api/runtime/metrics/export");
        Assert.AreEqual(HttpStatusCode.OK, csv.StatusCode);
        Assert.AreEqual("text/csv", csv.Content.Headers.ContentType?.MediaType);
        Assert.Contains(snapshot.ScopeRef.Value, await csv.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        async Task<HttpClient> ClientAsync(string[] permissions)
        {
            using var issued = await owner.PostAsJsonAsync("/api/identity/pat", new
            {
                name = "Runtime metrics client",
                workspaceId = console.Context.WorkspaceId,
                permissions,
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
