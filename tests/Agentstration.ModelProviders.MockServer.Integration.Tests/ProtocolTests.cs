extern alias foundry;

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Aep.Client;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MockServer.Client.Llm;
using MockServer.Client.Models;
using OpenAI.Responses;
using static Agentstration.ModelProviders.MockServerTests.MockServerFixture;
using FoundryConnection = foundry::Agentstration.Extensions.Foundry.FoundryConnection;
using FoundryMode = foundry::Agentstration.Extensions.Foundry.FoundryAuthenticationMode;

namespace Agentstration.ModelProviders.MockServerTests;

[TestClass]
[TestCategory("MockServerPoc")]
public sealed partial class ProtocolTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public Task ResetAsync() => Client.ResetAsync();

    [TestCleanup]
    public Task LogsAsync() => TestContext.CurrentTestOutcome == UnitTestOutcome.Passed
        ? Task.CompletedTask : SaveLogsAsync(TestContext);

    [TestMethod]
    public async Task OllamaDiscoversNativeCapabilitiesAndRejectsUnexpectedInference()
    {
        var ct = TestContext.CancellationToken;
        await Client.UpsertAsync(OllamaCatalog());
        await using var extension = ExtensionHosts.OllamaHost();
        using var http = extension.CreateClient();
        var provider = new AepClient(http).CreateModelProvider("ollama");
        var model = (await provider.ListModelsAsync(ct)).Single();
        Assert.AreEqual(Model, model.Id);
        Assert.AreEqual("Native", model.Specification?.Features?.Tools?.Support.ToString());
        await Client.VerifyAsync(Match("GET", "/api/tags"), VerificationTimes.ExactlyTimes(1));
        await Client.VerifyAsync(Match("POST", "/api/show"), VerificationTimes.ExactlyTimes(1));
        await AssertUnexpectedAsync(OllamaChat, ct);
        await Client.VerifyAsync(Match("POST", OllamaChat), VerificationTimes.ExactlyTimes(1));
        using var guarded = new HttpClient(LocalTransport());
        var denied = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            guarded.GetAsync(new Uri(Endpoint, "http://127.0.0.1:1/api/chat"), ct));
        Assert.Contains("only the MockServer fixture endpoint", denied.ToString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OllamaUsesNativeChatAndReportsUsageOnce(bool streaming)
    {
        var ct = TestContext.CancellationToken;
        const string answer = "alpha beta gamma delta";
        var completion = Usage().WithText(answer).WithStreaming(streaming);
        if (streaming)
            completion.WithStreamingPhysics(StreamingPhysics.Create().WithTimeToFirstToken(250).WithTokensPerSecond(20).WithSeed(42));
        await Client.UpsertAsync(Llm(OllamaChat, Provider.OLLAMA, completion));
        await using var extension = ExtensionHosts.OllamaHost();
        using var http = extension.CreateClient();
        using var chat = ExtensionHosts.ChatClient(http, "ollama");
        ChatMessage[] messages = [new(ChatRole.User, "native Ollama request")];
        if (streaming)
        {
            var elapsed = Stopwatch.StartNew();
            var text = new List<(string Text, TimeSpan Time)>();
            var usage = new List<UsageDetails>();
            await foreach (var update in chat.GetStreamingResponseAsync(messages, cancellationToken: ct))
            {
                if (update.Text.Length > 0) text.Add((update.Text, elapsed.Elapsed));
                usage.AddRange(update.Contents.OfType<UsageContent>().Select(value => value.Details));
            }
            Assert.IsGreaterThan(1, text.Count);
            Assert.AreEqual(answer, string.Concat(text.Select(value => value.Text)));
            Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200), text[0].Time);
            Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(60), text[^1].Time - text[0].Time);
            AssertUsage(usage.Single());
            TestContext.WriteLine($"Ollama first text {text[0].Time.TotalMilliseconds:F0} ms, last text {text[^1].Time.TotalMilliseconds:F0} ms, {text.Count} chunks");
        }
        else
        {
            var response = await chat.GetResponseAsync(messages, cancellationToken: ct);
            Assert.AreEqual(answer, response.Text);
            AssertUsage(response.Usage);
        }

        var body = (await BodiesAsync(OllamaChat)).Single();
        Assert.AreEqual(Model, body.GetProperty("model").GetString());
        Assert.AreEqual(streaming, body.GetProperty("stream").GetBoolean());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LocalAiUsesChatCompletionsJsonAndExposesAepUsageBoundary(bool streaming)
    {
        var ct = TestContext.CancellationToken;
        const string json = """{"value":42}""";
        const string capabilities = """{"data":[{"id":"poc-model:latest","capabilities":["chat","tools"],"input_modalities":["text"],"output_modalities":["text"]}]}""";
        await Client.UpsertAsync(JsonReply("GET", "/v1/models/capabilities", capabilities),
            Llm(OpenAiChat, Provider.OPENAI, Usage().WithText(json).WithStreaming(streaming)
                .WithOutputSchema("""{"type":"object","required":["value"],"properties":{"value":{"type":"integer"}}}""")
                .WithEnforceOutputSchema()));
        await using var extension = ExtensionHosts.LocalAiHost();
        using var http = extension.CreateClient();
        var provider = new AepClient(http).CreateModelProvider("localai");
        Assert.AreEqual(Model, (await provider.ListModelsAsync(ct)).Single().Id);
        using var chat = ExtensionHosts.ChatClient(http, "localai");
        ChatMessage[] messages = [new(ChatRole.User, "structured request")];
        var options = new ChatOptions { ResponseFormat = ChatResponseFormat.Json };
        var result = streaming
            ? await chat.GetStreamingResponseAsync(messages, options, ct).ToChatResponseAsync(ct)
            : await chat.GetResponseAsync(messages, options, ct);
        Assert.AreEqual(42, JsonSerializer.Deserialize<JsonElement>(result.Text).GetProperty("value").GetInt32());
        if (streaming)
        {
            // LocalAI emits the OpenAI usage-only chunk after finish_reason.
            // AEP stops at the finish reason, so the existing path drops this chunk.
            Assert.IsNull(result.Usage);
            var native = extension.Services.GetRequiredService<IAepModelProvider>();
            var updates = new List<AepChatUpdate>();
            await foreach (var update in native.ChatStreamingAsync(new(Model,
                [new(AepRole.User, [AepContent.FromText("structured request")])]), ct))
                updates.Add(update);
            var nativeUsage = Assert.IsInstanceOfType<AepUsage>(updates.Last().Usage);
            Assert.AreEqual(12L, nativeUsage.InputTokens);
            Assert.AreEqual(7L, nativeUsage.OutputTokens);
            Assert.AreEqual(19L, nativeUsage.TotalTokens);
            Assert.IsNotNull(updates[^2].FinishReason);
        }
        else
        {
            AssertUsage(result.Usage);
        }
        var body = (await BodiesAsync(OpenAiChat)).First();
        Assert.AreEqual("json_object", body.GetProperty("response_format").GetProperty("type").GetString());
        if (streaming) Assert.IsTrue(body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        var request = (await Client.RetrieveRecordedRequestsAsync(Match("POST", OpenAiChat))).First();
        Assert.IsTrue(request.Headers!.Any(header => header.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase)
            && header.Value.Contains($"Bearer {TestCredential}")));
    }

    [TestMethod]
    public async Task ResponsesCodecIsAcceptedByOpenAiDotNet()
    {
        var ct = TestContext.CancellationToken;
        const string path = "/v1/responses";
        await Client.UpsertAsync(Llm(path, Provider.OPENAI_RESPONSES, Usage().WithText("prospective response")));
        using var transport = new HttpClient(LocalTransport());
#pragma warning disable OPENAI001 // The POC qualifies this experimental SDK surface.
        var sdk = new ResponsesClient(new ApiKeyCredential(TestCredential), new()
        {
            Endpoint = new Uri(Endpoint, "/v1"),
            Transport = new HttpClientPipelineTransport(transport)
        });
        using var payload = BinaryContent.Create(BinaryData.FromString("""{"model":"poc-model:latest","input":"prospective request","store":false}"""));
        var result = await sdk.CreateResponseAsync(payload, new RequestOptions { CancellationToken = ct });
#pragma warning restore OPENAI001
        var body = JsonSerializer.Deserialize<JsonElement>(result.GetRawResponse().Content.ToString());
        Assert.AreEqual("completed", body.GetProperty("status").GetString());
        Assert.AreEqual("prospective response", body.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.AreEqual(19, body.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        Assert.AreEqual("prospective request", (await BodiesAsync(path)).Single().GetProperty("input").GetString());
    }

    [TestMethod]
    public void FoundryRequiresHttpsDnsEndpointsEvenWithFictitiousCredentials()
    {
        var connection = new FoundryConnection
        {
            ProjectEndpoint = new Uri(Endpoint, "/api/projects/poc"),
            InferenceEndpoint = new Uri(Endpoint, "/openai/v1"),
            AuthenticationMode = FoundryMode.ApiKey,
            Credential = TestCredential
        };
        Assert.ThrowsExactly<InvalidOperationException>(connection.Validate);
        var localTls = new UriBuilder("https", "localhost", Endpoint.Port).Uri;
        (connection with
        {
            ProjectEndpoint = new Uri(localTls, "/api/projects/poc"),
            InferenceEndpoint = new Uri(localTls, "/openai/v1")
        }).Validate();
    }

    internal static Expectation[] OllamaCatalog() =>
    [
        new()
        {
            HttpRequest = Match("GET", "^/$"),
            HttpResponse = global::MockServer.Client.Models.HttpResponse.Response()
                .WithStatusCode(200).WithBody("Ollama is running").Build()
        },
        JsonReply("GET", "/api/tags", """{"models":[{"name":"poc-model:latest","model":"poc-model:latest"}]}"""),
        JsonReply("POST", "/api/show", """{"capabilities":["completion","tools"]}""")
    ];

    internal static void AssertUsage(UsageDetails? details, long input = 12, long output = 7)
    {
        Assert.IsNotNull(details);
        Assert.AreEqual(input, details.InputTokenCount);
        Assert.AreEqual(output, details.OutputTokenCount);
        Assert.AreEqual(input + output, details.TotalTokenCount);
    }
}
