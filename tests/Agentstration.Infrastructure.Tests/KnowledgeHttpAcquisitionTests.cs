using System.Net;
using System.Text.Json;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Infrastructure.Tools;
using Agentstration.Tools;
using Moq;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class HttpFetchToolTests
{
    private static readonly IReadOnlySet<string> JsonMediaType =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "application/json" };

    [TestMethod]
    public async Task FetcherReturnsOneBoundedAllowedPublicResponse()
    {
        using var client = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent("{\"value\":42}"u8.ToArray())
            {
                Headers = { ContentType = new("application/json") }
            }
        }));
        var result = await new SafeHttpContentFetcher(client).FetchAsync(Request("https://example.test/data"), default);
        Assert.AreEqual("application/json", result.MediaType);
        Assert.AreEqual("data", result.FileName);
        CollectionAssert.AreEqual("{\"value\":42}"u8.ToArray(), result.Content);
    }

    [TestMethod]
    public async Task FetcherRejectsPrivateDestinationsRedirectsMediaTypesAndOversizedResponses()
    {
        using var unused = new HttpClient(new Handler(_ => throw new AssertFailedException("Denied URLs must not be sent.")));
        var privateFailure = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() =>
            new SafeHttpContentFetcher(unused).FetchAsync(Request("http://127.0.0.1/data"), default));
        Assert.AreEqual("http_endpoint_denied", privateFailure.Code);

        using var redirect = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Headers = { Location = new("http://10.0.0.1/private") }
        }));
        var redirectFailure = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() =>
            new SafeHttpContentFetcher(redirect).FetchAsync(Request("https://example.test/data"), default));
        Assert.AreEqual("http_endpoint_denied", redirectFailure.Code);

        using var invalidMedia = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("binary") { Headers = { ContentType = new("application/octet-stream") } }
        }));
        var mediaFailure = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() =>
            new SafeHttpContentFetcher(invalidMedia).FetchAsync(Request("https://example.test/data"), default));
        Assert.AreEqual("http_media_type_invalid", mediaFailure.Code);

        using var oversized = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[33]) { Headers = { ContentType = new("application/json") } }
        }));
        var sizeFailure = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() =>
            new SafeHttpContentFetcher(oversized).FetchAsync(Request("https://example.test/data") with
            {
                MaximumBytes = 32
            }, default));
        Assert.AreEqual("http_size_limit", sizeFailure.Code);
    }

    [TestMethod]
    public async Task HttpGetToolReturnsTheBodyOfANonRssEndpointVerbatim()
    {
        const string body = "{ \"city\": \"Nantes\" }\n";
        using var handler = new Handler(request =>
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual("https://example.test/data?key=one&key=two", request.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body) { Headers = { ContentType = new("application/json") } }
            };
        });
        var tool = GetTool(handler);
        var result = await tool.ExecuteAsync(Invocation("https://example.test/data?key=one&key=two"), default);

        Assert.IsNotNull(result);
        Assert.AreEqual("application/json", result.Value.GetProperty("mediaType").GetString());
        Assert.AreEqual(body, result.Value.GetProperty("content").GetString());
    }

    [TestMethod]
    public async Task HttpGetToolRejectsInvalidOrPrivateUrlsAndReportsUpstreamFailures()
    {
        var requests = 0;
        using var handler = new Handler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var tool = GetTool(handler);

        var invalid = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => tool.ExecuteAsync(Invocation("/relative"), default));
        Assert.AreEqual("http_url_invalid", invalid.Code);
        var denied = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => tool.ExecuteAsync(Invocation("http://127.0.0.1/"), default));
        Assert.AreEqual("http_endpoint_denied", denied.Code);
        Assert.AreEqual(0, requests);

        var failed = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() =>
            tool.ExecuteAsync(Invocation("https://example.test/"), default));
        Assert.AreEqual("http_status_invalid", failed.Code);
        Assert.IsTrue(failed.IsPublicDiagnostic);
        Assert.AreEqual(1, requests);
    }

    private static HttpGetMcpTool GetTool(HttpMessageHandler handler)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(factory => factory.CreateClient(HttpGetMcpTool.ClientName))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        return new(clients.Object);
    }

    private static InternalMcpToolInvocation Invocation(string url) => new(Guid.NewGuid(), new(Guid.NewGuid()), Guid.NewGuid(),
        "read-http", null, JsonSerializer.SerializeToElement(new { url }), ToolDefinitionCallerKind.Agent);

    private static HttpFetchRequest Request(string url) => new(
        new(url), 1024, 3, TimeSpan.FromSeconds(5), JsonMediaType);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
