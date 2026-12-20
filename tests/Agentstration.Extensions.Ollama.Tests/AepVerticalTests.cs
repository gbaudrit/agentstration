using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Extensions.Ollama;
using Microsoft.Extensions.AI;
using OllamaSharp;

namespace Agentstration.ModelProviders.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class AepVerticalTests
{
    [TestMethod]
    public async Task OllamaExtensionMapsModelAndNativeOptionsWithoutCallingARealServer()
    {
        using var inner = new CapturingChatClient();
        using var api = new OllamaApiClient(new HttpClient { BaseAddress = new Uri("http://localhost:11434") });
        var provider = new OllamaAepModelProvider(inner, api);
        var values = JsonSerializer.SerializeToElement(new { think = "medium", contextSize = 8192, additionalOptions = new { repeat_penalty = 1.1 } });
        var options = new AepVersionedOptions(
            OllamaOptionContracts.ModelProfileOptionSet,
            OllamaOptionContracts.Version,
            OllamaOptionContracts.ModelProfile.Versions.Single().SchemaDigest,
            values);

        var response = await provider.ChatAsync(Request() with { Options = new AepModelOptions { Temperature = 0.2f, NativeOptions = options } }, default);

        Assert.AreEqual("pong", response.Messages.Single().Contents.Single().Text);
        Assert.AreEqual("test-model", inner.Options?.ModelId);
        Assert.AreEqual("medium", inner.Options?.AdditionalProperties?["think"]);
        Assert.AreEqual(8192, inner.Options?.AdditionalProperties?["num_ctx"]);
        Assert.IsTrue(inner.Options?.AdditionalProperties?.ContainsKey("repeat_penalty") == true);
    }

    [TestMethod]
    public async Task CrawlToolResultReachesOllamaAsAToolMessageWithItsReferences()
    {
        using var transport = new OllamaTransport();
        using var http = new HttpClient(transport) { BaseAddress = new Uri("http://localhost:11434") };
        using var api = new OllamaApiClient(http);
        var provider = new OllamaAepModelProvider(api, api);
        var result = JsonSerializer.Deserialize<JsonElement>("""
            {"content":[{"type":"text","text":"{\"corpus\":{\"reference\":\"crawl4ai-content:fixture\"}}"}],
             "structuredContent":{"corpus":{"reference":"crawl4ai-content:fixture","mediaType":"text/markdown","length":128}}}
            """);
        var request = new AepChatRequest("test-model",
        [
            new(AepRole.User, [AepContent.FromText("Collect the requested page.")]),
            new(AepRole.Assistant, [new AepContent { Kind = AepContentKind.ToolCall, ToolCall = new("crawl-1", "web_crawl", JsonSerializer.SerializeToElement(new { })) }]),
            new(AepRole.Tool, [new AepContent { Kind = AepContentKind.ToolResult, ToolResult = new("crawl-1", result) }])
        ]);

        await provider.ChatAsync(request, default);

        var toolMessage = transport.Request.GetProperty("messages").EnumerateArray()
            .Single(message => message.GetProperty("role").GetString() == "tool");
        using var content = JsonDocument.Parse(toolMessage.GetProperty("content").GetString()!);
        Assert.AreEqual("crawl-1", content.RootElement.GetProperty("CallId").GetString());
        Assert.IsTrue(JsonElement.DeepEquals(result, content.RootElement.GetProperty("Result")));
    }

    private sealed class OllamaTransport : HttpMessageHandler
    {
        public JsonElement Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("/api/chat", request.RequestUri?.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Request = body.RootElement.Clone();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"model":"test-model","message":{"role":"assistant","content":"done"},"done":true,"done_reason":"stop"}
                    """ + "\n", Encoding.UTF8, "application/x-ndjson")
            };
        }
    }

    private static AepChatRequest Request() => new("test-model", [new(AepRole.User, [AepContent.FromText("ping")])]);

    private sealed class CapturingChatClient : IChatClient
    {
        public ChatOptions? Options { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Options = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "pong")) { ModelId = options?.ModelId, FinishReason = ChatFinishReason.Stop });
        }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates()) yield return update;
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
