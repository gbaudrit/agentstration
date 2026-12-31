using System.Net;
using System.Net.Http.Json;
using Agentstration.Resources;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.WebUtilities;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class PublicationCatalogueApiClientTests
{
    [TestMethod]
    public async Task SelectionAndHistorySendDifferentQueriesToTheSamePublicationRoutes()
    {
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var ns = new ResourceNamespace("catalogue");
        var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://console.test/") };
        var flows = new FlowApiClient(http);
        var tools = new ToolSetsApiClient(http);
        var schemas = new SchemasApiClient(http);
        var profiles = new DataSourceProfilesApiClient(http);
        var queries = new DataSourcesApiClient(http);
        var token = TestContext.CancellationToken;

        await flows.GetSelectableFlowVersionsAsync(ns, "flow", owner, token);
        await flows.GetFlowVersionHistoryAsync(ns, "flow", owner, token);
        await tools.GetSelectableVersionsAsync(owner, ns, "tools", token);
        await tools.GetHistoryAsync(owner, ns, "tools", token);
        await schemas.GetSelectableVersionsAsync(owner, ns, "schema", token);
        await schemas.GetVersionsAsync(owner, ns, "schema", token);
        await profiles.GetSelectableRevisionsAsync(ns, "profile", owner, token);
        await profiles.GetRevisionsAsync(ns, "profile", owner, token);
        await queries.GetSelectableQueryVersionsAsync(owner, ns, "query", token);
        await queries.GetQueryVersionsAsync(owner, ns, "query", token);

        foreach (var request in handler.Requests)
            Assert.AreEqual(owner.Value, QueryHelpers.ParseQuery(request.Query)["scopeRef"].ToString());
        CollectionAssert.AreEqual(new string?[] { "true", "false", "true", "false", "true", null, "true", null, "true", null },
            handler.Requests.Select(request => QueryHelpers.ParseQuery(request.Query).TryGetValue("selectable", out var value)
                ? value.ToString() : null).ToArray());
        CollectionAssert.AreEqual(new[] { "/api/namespaces/catalogue/flows/flow/versions", "/api/toolsets/tools/versions",
            "/api/schemas/schema/versions", "/api/datasourceprofiles/profile/revisions", "/api/datasourcequeries/query/versions" },
            handler.Requests.Select(request => request.AbsolutePath).Distinct().ToArray());
    }

    public TestContext TestContext { get; set; } = null!;

    private sealed class Handler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            var wrapped = uri.AbsolutePath.StartsWith("/api/toolsets/", StringComparison.Ordinal)
                || uri.AbsolutePath.StartsWith("/api/schemas/", StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = wrapped ? JsonContent.Create(new { value = Array.Empty<object>() }) : JsonContent.Create(Array.Empty<object>())
            });
        }
    }
}
