using System.Net;
using System.Net.Http.Json;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Console;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ResourceLifecycleApiClientTests
{
    [TestMethod]
    public async Task ExactVersionInventoryAndConditionalMutationUseSharedContract()
    {
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var target = new ResourceLifecycleTarget(Guid.NewGuid(), new(owner, ResourceNamespace.Default, "Flow", "approved"), "1.0.0");
        var handler = new StubHandler(target);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://console.test/") };
        var client = new ResourceLifecycleApiClient(http);
        var token = TestContext.CancellationToken;

        var initial = await client.GetAsync(target.Uid, target.Version, token);
        Assert.AreEqual(target, initial.State.Target);
        Assert.IsNull(initial.ETag);
        var updated = await client.ChangeAsync(new(target, ResourceLifecycleOperation.Unlist), initial.ETag, token);
        Assert.IsFalse(updated.State.IsListed);
        await client.ChangeAsync(new(target, ResourceLifecycleOperation.Deprecate), updated.ETag, token);
        var page = await client.GetPageAsync(owner, 50, 50, token);

        CollectionAssert.AreEqual(new[] { $"/api/management/resource-lifecycle/{target.Uid:D}?version=1.0.0",
            $"/api/management/resource-lifecycle/{target.Uid:D}", $"/api/management/resource-lifecycle/{target.Uid:D}",
            $"/api/management/resource-lifecycle?scopeRef={Uri.EscapeDataString(owner.Value)}&offset=50&limit=50" }, handler.Paths);
        CollectionAssert.AreEqual(new string?[] { null, "\"revision-1\"" }, handler.Preconditions);
        CollectionAssert.AreEqual(new ResourceLifecycleChange[] { new(target, ResourceLifecycleOperation.Unlist), new(target, ResourceLifecycleOperation.Deprecate) }, handler.Changes);
        Assert.AreEqual(100, page.NextOffset);
    }

    public TestContext TestContext { get; set; } = null!;

    private sealed class StubHandler(ResourceLifecycleTarget target) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<string?> Preconditions { get; } = [];
        public List<ResourceLifecycleChange> Changes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Paths.Add(uri.PathAndQuery);
            if (request.Method == HttpMethod.Put)
            {
                Preconditions.Add(request.Headers.IfMatch.SingleOrDefault()?.ToString());
                var change = await request.Content!.ReadFromJsonAsync<ResourceLifecycleChange>(cancellationToken);
                Assert.IsNotNull(change);
                Changes.Add(change);
                return Reply(new ResourceLifecycleSnapshot(new(target, IsListed: false), "\"revision-1\""));
            }
            return uri.Query.StartsWith("?scopeRef=", StringComparison.Ordinal)
                ? Reply(new ResourceLifecyclePage([], 100)) : Reply(new ResourceLifecycleSnapshot(new(target), null));
        }

        private static HttpResponseMessage Reply<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
