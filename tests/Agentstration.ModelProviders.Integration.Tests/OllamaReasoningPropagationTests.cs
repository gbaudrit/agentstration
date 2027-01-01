using System.Net;
using System.Text;
using System.Text.Json;
using Agentstration.Extensions.Contracts;
using Agentstration.Extensions.Ollama;
using Agentstration.Identity;
using Agentstration.Infrastructure.Runtime;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.MicrosoftAgentFramework;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using OllamaSharp;
using ReasoningEffort = Agentstration.Models.ReasoningEffort;

namespace Agentstration.ModelProviders.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed partial class OllamaReasoningPropagationTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeTokenUsageReachesResolvedClientAndWorker(bool streaming)
    {
        using var capture = new NativeRequestHandler(reportUsage: true);
        await using var extension = new OllamaExtensionFactory(capture);
        using var http = extension.CreateClient();
        var resolver = CreateResolver(http, new ModelReasoningOptions { Mode = ReasoningMode.Disabled });
        using var client = await resolver.ResolveAsync("profile");
        UsageDetails? usage;
        if (streaming)
        {
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hello")]))
                updates.Add(update);
            Assert.AreEqual("OK", string.Concat(updates.Select(update => update.Text)));
            usage = updates.SelectMany(update => update.Contents).OfType<UsageContent>().SingleOrDefault()?.Details;
        }
        else
        {
            var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hello")]);
            Assert.AreEqual("OK", response.Text);
            usage = response.Usage;
        }

        Assert.IsNotNull(usage);
        Assert.AreEqual(12L, usage.InputTokenCount);
        Assert.AreEqual(7L, usage.OutputTokenCount);
        Assert.AreEqual(19L, usage.TotalTokenCount);
        Assert.IsNull(usage.CachedInputTokenCount);

        var gateway = CreateGateway(resolver);
        if (streaming)
        {
            var updates = new List<RuntimeGovernedModelUpdate>();
            await foreach (var update in gateway.StreamModelAsync(WorkerRequest(), default))
                updates.Add(update);
            var reported = updates.Single(update => update.InputTokens is not null);
            Assert.AreEqual(12, reported.InputTokens);
            Assert.AreEqual(7, reported.OutputTokens);
            Assert.AreEqual(19, reported.TotalTokens);
            Assert.IsNotNull(reported.InferenceMetrics);
            Assert.IsNull(reported.InferenceMetrics.CachedInputTokens);
            Assert.IsNull(reported.InferenceMetrics.EvaluatedInputTokens);
            Assert.IsNull(reported.InferenceMetrics.InputEvaluationNanoseconds);
        }
        else
        {
            var response = await gateway.InvokeModelAsync(WorkerRequest(), default);
            Assert.AreEqual(12, response.InputTokens);
            Assert.AreEqual(7, response.OutputTokens);
            Assert.AreEqual(19, response.TotalTokens);
            Assert.IsNotNull(response.InferenceMetrics);
            Assert.IsNull(response.InferenceMetrics.CachedInputTokens);
            Assert.IsNull(response.InferenceMetrics.EvaluatedInputTokens);
            Assert.IsNull(response.InferenceMetrics.ModelLoadNanoseconds);
        }
    }

    [TestMethod]
    [DataRow(ReasoningMode.Disabled, null, null, "false")]
    [DataRow(ReasoningMode.Disabled, ReasoningEffort.High, null, "false")]
    [DataRow(ReasoningMode.Automatic, null, null, null)]
    [DataRow(ReasoningMode.Automatic, ReasoningEffort.High, null, null)]
    [DataRow(ReasoningMode.Enabled, null, null, "true")]
    [DataRow(ReasoningMode.Enabled, ReasoningEffort.Low, null, "\"low\"")]
    [DataRow(ReasoningMode.Enabled, ReasoningEffort.Medium, null, "\"medium\"")]
    [DataRow(ReasoningMode.Enabled, ReasoningEffort.High, null, "\"high\"")]
    [DataRow(ReasoningMode.Enabled, ReasoningEffort.Minimal, null, "true")]
    [DataRow(ReasoningMode.Disabled, null, "true", "true")]
    [DataRow(ReasoningMode.Disabled, null, "\"high\"", "\"high\"")]
    [DataRow(ReasoningMode.Enabled, ReasoningEffort.High, "false", "false")]
    [DataRow(ReasoningMode.Automatic, null, "false", "false")]
    [DataRow(ReasoningMode.Automatic, null, "\"medium\"", "\"medium\"")]
    public async Task ProfileReasoningReachesNativeOllamaThroughWorkerResolvedClientAndMaf(
        ReasoningMode mode, ReasoningEffort? effort, string? nativeThink, string? expectedThink)
    {
        using var capture = new NativeRequestHandler();
        await using var extension = new OllamaExtensionFactory(capture);
        using var http = extension.CreateClient();
        var resolver = CreateResolver(http, new ModelReasoningOptions { Mode = mode, Effort = effort }, nativeThink);
        var gateway = CreateGateway(resolver);
        var request = WorkerRequest();
        using var client = await resolver.ResolveAsync("profile");
        var metadata = Assert.IsInstanceOfType<ModelChatClientMetadata>(client.GetService(typeof(ModelChatClientMetadata)));

        // Exercise the real server-side Worker gateway, ordinary callers, and the in-process MAF mapper.
        // Both AEP HTTP and OllamaSharp serialization remain in the path; only Ollama's response is faked.
        foreach (var path in new[] { "worker", "resolved", "resolved-with-options", "maf" })
        {
            foreach (var streaming in new[] { false, true })
            {
                if (path == "worker")
                {
                    if (streaming)
                    {
                        var updates = new List<RuntimeGovernedModelUpdate>();
                        await foreach (var update in gateway.StreamModelAsync(request, default)) updates.Add(update);
                        Assert.IsTrue(updates.SelectMany(update => update.Contents).OfType<RuntimeGovernedModelText>()
                            .Any(content => content.Text == "OK"));
                    }
                    else
                    {
                        var response = await gateway.InvokeModelAsync(request, default);
                        Assert.AreEqual("OK", Assert.IsInstanceOfType<RuntimeGovernedModelText>(response.Contents.Single()).Text);
                    }
                }
                else
                {
                    var options = path switch
                    {
                        "maf" => AgentFrameworkChatOptionsMapper.Map(metadata, null),
                        "resolved-with-options" => new ChatOptions { AdditionalProperties = [] },
                        _ => null
                    };
                    await InvokeAsync(client, options, streaming);
                    if (path == "resolved-with-options") Assert.IsEmpty(options!.AdditionalProperties!);
                }

                var body = capture.LastRequest;
                Assert.AreEqual("qwen3.5:4b", body.GetProperty("model").GetString());
                if (expectedThink is null)
                    Assert.IsFalse(body.TryGetProperty("think", out _), $"{path}, streaming={streaming}: Automatic must preserve provider defaults.");
                else
                    Assert.AreEqual(expectedThink, body.GetProperty("think").GetRawText(), $"{path}, streaming={streaming}");
                var nativeOptions = body.GetProperty("options");
                Assert.AreEqual(16384, nativeOptions.GetProperty("num_ctx").GetInt32());
                Assert.AreEqual(8192, nativeOptions.GetProperty("num_predict").GetInt32());
                Assert.AreEqual(0.1f, nativeOptions.GetProperty("temperature").GetSingle());
                Assert.IsFalse(nativeOptions.TryGetProperty("reasoning_enabled", out _));
                Assert.IsFalse(nativeOptions.TryGetProperty("reasoning_effort", out _));
            }
        }
        Assert.AreEqual(8, capture.RequestCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkerDisablesThinkingWithoutAnyNativeOptionEnvelope(bool streaming)
    {
        using var capture = new NativeRequestHandler();
        await using var extension = new OllamaExtensionFactory(capture);
        using var http = extension.CreateClient();
        var gateway = CreateGateway(CreateResolver(http, new ModelReasoningOptions { Mode = ReasoningMode.Disabled },
            includeNativeOptions: false));
        if (streaming)
        {
            await foreach (var _ in gateway.StreamModelAsync(WorkerRequest(), default)) { }
        }
        else
        {
            await gateway.InvokeModelAsync(WorkerRequest(), default);
        }
        Assert.IsFalse(capture.LastRequest.GetProperty("think").GetBoolean());
        Assert.IsFalse(capture.LastRequest.GetProperty("options").TryGetProperty("num_ctx", out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkerOutputContractReachesTheNativeOllamaRequest(bool streaming)
    {
        using var capture = new NativeRequestHandler();
        await using var extension = new OllamaExtensionFactory(capture);
        using var http = extension.CreateClient();
        var resolver = CreateResolver(http, new ModelReasoningOptions { Mode = ReasoningMode.Disabled }, discoverCapabilities: true);
        var gateway = CreateGateway(resolver);
        var request = WorkerRequest();
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}""");
        var output = Agentstration.Schemas.DataContracts.Declared(schema, "test");
        var structured = request with { Agent = request.Agent with { ModelOutputContract = new(output) } };
        if (streaming)
        {
            await foreach (var _ in gateway.StreamModelAsync(structured, default)) { }
        }
        else
        {
            await gateway.InvokeModelAsync(structured, default);
        }
        Assert.AreEqual("json", capture.LastRequest.GetProperty("format").GetString());
        Assert.IsFalse(capture.LastRequest.GetProperty("think").GetBoolean());

        await gateway.InvokeModelAsync(request, default);
        Assert.IsFalse(capture.LastRequest.TryGetProperty("format", out var format) && format.ValueKind != JsonValueKind.Null);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CallerReasoningAndGenerationOverrideProfileDefaultsWithoutMutatingOptions(bool streaming)
    {
        using var capture = new NativeRequestHandler();
        await using var extension = new OllamaExtensionFactory(capture);
        using var http = extension.CreateClient();
        var resolver = CreateResolver(http, new ModelReasoningOptions { Mode = ReasoningMode.Enabled, Effort = ReasoningEffort.High });
        using var client = await resolver.ResolveAsync("profile");
        var options = new ChatOptions
        {
            Temperature = 0.25f,
            MaxOutputTokens = 512,
            AdditionalProperties = new() { ["reasoning_enabled"] = false }
        };

        await InvokeAsync(client, options, streaming);

        Assert.IsFalse(capture.LastRequest.GetProperty("think").GetBoolean());
        Assert.AreEqual(0.25f, capture.LastRequest.GetProperty("options").GetProperty("temperature").GetSingle());
        Assert.AreEqual(512, capture.LastRequest.GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.HasCount(1, options.AdditionalProperties);
        Assert.AreEqual(false, options.AdditionalProperties["reasoning_enabled"]);

        await InvokeAsync(client, null, streaming);
        Assert.AreEqual("high", capture.LastRequest.GetProperty("think").GetString());
    }

    private static async Task InvokeAsync(IChatClient client, ChatOptions? options, bool streaming)
    {
        ChatMessage[] messages = [new(ChatRole.User, "Hello")];
        if (streaming)
        {
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in client.GetStreamingResponseAsync(messages, options)) updates.Add(update);
            Assert.AreEqual("OK", string.Concat(updates.Select(update => update.Text)));
        }
        else
        {
            Assert.AreEqual("OK", (await client.GetResponseAsync(messages, options)).Text);
        }
    }

    private static ChatClientResolver CreateResolver(HttpClient http, ModelReasoningOptions reasoning, string? nativeThink = null,
        bool includeNativeOptions = true, bool discoverCapabilities = false, string model = "qwen3.5:4b")
    {
        var values = new Dictionary<string, object> { ["contextSize"] = 16384 };
        if (nativeThink is not null) values["think"] = JsonSerializer.Deserialize<JsonElement>(nativeThink);
        var nativeOptions = new VersionedExtensionOptions
        {
            OptionSet = OllamaOptionContracts.ModelProfileOptionSet,
            Version = OllamaOptionContracts.Version,
            SchemaDigest = OllamaOptionContracts.ModelProfile.Versions.Single().SchemaDigest,
            Values = JsonSerializer.SerializeToElement(values)
        };
        var provider = new AepModelProvider(new FixedHttpClientFactory(http));
        return new ChatClientResolver(
            new ProfileStore(reasoning), new DeploymentStore(includeNativeOptions ? nativeOptions : null, model), new ProviderStore(http.BaseAddress!),
            new ModelProviderResolver([provider]), new GenAiObservabilityOptions { Enabled = false },
            NullLoggerFactory.Instance, NullLogger<ChatClientResolver>.Instance, discoverCapabilities ? [provider] : null);
    }

    private static RuntimeWorkerOperationGateway CreateGateway(IChatClientResolver resolver, TimeProvider? clock = null) => new(
        resolver, null!, null!, null!, null!, null!, null!, null!, null!, clock ?? TimeProvider.System,
        new CurrentRequestContext(), NullLogger<RuntimeWorkerOperationGateway>.Instance);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task WorkerKnowledgeSchemasAndInstructionsReachTheNativeOllamaRequest(bool streaming, bool flatArguments)
    {
        using var capture = new NativeRequestHandler();
        await using var extension = new OllamaExtensionFactory(capture);
        using var http = extension.CreateClient();
        var reference = DateTimeOffset.Parse("2026-11-17T14:33:19+00:00", System.Globalization.CultureInfo.InvariantCulture);
        var gateway = CreateGateway(CreateResolver(http, new ModelReasoningOptions { Mode = ReasoningMode.Disabled }), new FixedReferenceTime(reference));
        var profile = new Agentstration.Storage.Contracts.StorageQueryProfilePin("odata/4.01", "1.0", "odata-options+json", "model");
        var published = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"request":{"type":"object","properties":{"query":{},"pageSize":{"type":"integer"}},"additionalProperties":false}},"additionalProperties":false}
            """);
        if (flatArguments) published = published.GetProperty("properties").GetProperty("request");
        var schema = Agentstration.Knowledge.KnowledgeToolMetadataService.InputSchemaForModel(published, profile);
        var description = Agentstration.Knowledge.KnowledgeToolMetadataService.Format("records", null, "Query records.", profile, flatArguments);
        var instructions = "Discover the selected input before querying." + (flatArguments ? Agentstration.Knowledge.KnowledgeToolMetadataService.FlatArgumentGuidance : Agentstration.Knowledge.KnowledgeToolMetadataService.ArgumentGuidance);
        var request = WorkerRequest();
        request = request with
        {
            Agent = request.Agent with
            {
                Instructions = instructions,
                Tools = [new RuntimeExecutionToolMaterial("records-query", default, "records_query", description, schema, null, false, "agentstration", null, "records-query")]
            }
        };
        if (streaming)
        {
            await foreach (var _ in gateway.StreamModelAsync(request, default)) { }
        }
        else await gateway.InvokeModelAsync(request, default);
        var function = capture.LastRequest.GetProperty("tools").EnumerateArray().Single().GetProperty("function");
        Assert.AreEqual("records_query", function.GetProperty("name").GetString());
        StringAssert.Contains(function.GetProperty("description").GetString()!, flatArguments ? "do not add a request wrapper" : "request.snapshotId");
        var parameters = function.GetProperty("parameters");
        Assert.IsTrue(JsonElement.DeepEquals(schema, parameters));
        var system = capture.LastRequest.GetProperty("messages").EnumerateArray().Where(message => message.GetProperty("role").GetString() == "system");
        Assert.IsTrue(system.Any(message => message.GetProperty("content").GetString()!.Contains(flatArguments ? "do not add a request wrapper" : "Never send snapshotId", StringComparison.Ordinal)));
        Assert.IsTrue(system.Any(message => message.GetProperty("content").GetString()!.Contains("Runtime reference time (UTC): 2026-11-17T14:33:19.0000000+00:00", StringComparison.Ordinal)));
        Assert.AreEqual(instructions, request.Agent.Instructions);
    }

    [TestMethod]
    [DynamicData(nameof(NantesCases))]
    public async Task NantesToolSelectionSurvivesNativeOllamaRoundTrip(string model, bool streaming, string variant)
    {
        const string name = "nantes_actualites_query";
        string[] names = ["nantes_alertes_query", name, "nantes_memoire_recall", "nantes_memoire_retain"];
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}""");
        const string instructions = "Pour les actualités, consulte nantes_actualites_query et cite les liens disponibles.";
        const string question = "User: Quelles sont les actualités de Nantes ?";
        var request = WorkerRequest();
        request = request with
        {
            Agent = request.Agent with
            {
                Instructions = instructions,
                Tools = names.Select(alias => new RuntimeExecutionToolMaterial(alias, default, alias,
                    "Nantes", schema, null, false, "agentstration", null, alias)).ToArray()
            },
            Messages = [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText(question)])]
        };

        const string thought = """{"model":"qwen3.5:9b","message":{"role":"assistant","thinking":"…","content":""},"done":false}""";
        const string call = """{"model":"qwen3.5:9b","message":{"role":"assistant","content":"","tool_calls":[{"function":{"index":0,"name":"nantes_actualites_query","arguments":{}}}]},"done":false}""";
        const string stop = """{"model":"qwen3.5:9b","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":125,"eval_count":17}""";
        var response = variant switch
        {
            "text" => stop.Replace("\"content\":\"\"", "\"content\":\"Je vais consulter nantes_actualites_query.\"", StringComparison.Ordinal),
            "final" => call.Replace("\"done\":false", "\"done\":true,\"done_reason\":\"stop\"", StringComparison.Ordinal),
            "thinking" => thought + "\n" + call + "\n" + stop,
            "mixed" => call.Replace("\"content\":\"\"", "\"content\":\"Je vérifie.\"", StringComparison.Ordinal) + "\n" + stop,
            _ => call + "\n" + stop
        };
        using var capture = new NativeRequestHandler(reply: response.Replace("qwen3.5:9b", model, StringComparison.Ordinal) + "\n");
        await using var extension = new OllamaExtensionFactory(capture);
        using var http = extension.CreateClient();
        using var gateway = CreateGateway(CreateResolver(http, new ModelReasoningOptions { Mode = ReasoningMode.Automatic },
            includeNativeOptions: false, model: model));
        var contents = new List<RuntimeGovernedModelContent>();
        if (streaming)
        {
            await foreach (var update in gateway.StreamModelAsync(request, default)) contents.AddRange(update.Contents);
        }
        else contents.AddRange((await gateway.InvokeModelAsync(request, default)).Contents);

        Assert.AreEqual(1, capture.RequestCount);
        Assert.AreEqual(model, capture.LastRequest.GetProperty("model").GetString());
        CollectionAssert.AreEqual(names, capture.LastRequest.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray());
        var system = capture.LastRequest.GetProperty("messages")[0];
        Assert.AreEqual("system", system.GetProperty("role").GetString());
        StringAssert.Contains(system.GetProperty("content").GetString()!, instructions);
        var user = capture.LastRequest.GetProperty("messages")[1];
        Assert.AreEqual("user", user.GetProperty("role").GetString());
        Assert.AreEqual(question, user.GetProperty("content").GetString());
        var calls = contents.OfType<RuntimeGovernedModelToolCall>().ToArray();
        if (variant == "text")
        {
            Assert.IsEmpty(calls);
            StringAssert.Contains(string.Concat(contents.OfType<RuntimeGovernedModelText>().Select(item => item.Text)), name);
            return;
        }
        Assert.HasCount(1, calls);
        Assert.AreEqual(name, calls[0].Name);
        Assert.IsFalse(string.IsNullOrWhiteSpace(calls[0].CallId));
        Assert.AreEqual("{}", calls[0].Arguments.GetRawText());
    }

    public static IEnumerable<(string Model, bool Streaming, string Variant)> NantesCases() =>
        from model in new[] { "qwen3.5:4b", "qwen3.5:9b" }
        from streaming in new[] { false, true }
        from variant in new[] { "call", "thinking", "mixed", "final", "text" }
        select (model, streaming, variant);

    private sealed class FixedReferenceTime(DateTimeOffset reference) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => reference;
    }

    private static RuntimeGovernedModelRequest WorkerRequest() => new(
        new("material", "agent", Guid.NewGuid(), "agent", 1, "revision", "hash", "handler",
            "Agent", "Agent", "Instructions", "profile", ResourceNamespace.Default, []),
        [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("Hello")])], [], new RuntimeExecutionOptions(),
        Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid());

    private sealed class ProfileStore(ModelReasoningOptions reasoning) : IModelProfileStore
    {
        public ValueTask<ModelProfileConfiguration> GetRequiredAsync(string name, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModelProfileConfiguration
            {
                Name = name,
                DeploymentName = name,
                Reasoning = reasoning,
                Generation = new() { Temperature = 0.1, MaxOutputTokens = 8192 }
            });
    }

    private sealed class DeploymentStore(VersionedExtensionOptions? nativeOptions, string model) : IModelDeploymentStore
    {
        public ValueTask<ModelDeploymentConfiguration> GetRequiredAsync(string name, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModelDeploymentConfiguration
            {
                Name = name,
                ProviderName = "ollama-local",
                ModelName = model,
                ProviderOptions = nativeOptions is null ? new Dictionary<string, VersionedExtensionOptions>()
                    : new Dictionary<string, VersionedExtensionOptions> { ["ollama"] = nativeOptions }
            });
    }

    private sealed class ProviderStore(Uri endpoint) : IModelProviderConfigurationStore
    {
        public ValueTask<ModelProviderConfiguration> GetRequiredAsync(string name, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ModelProviderConfiguration
            {
                Uid = Guid.NewGuid(),
                Name = name,
                AdapterType = "aep",
                ContributionId = "ollama",
                Extension = new ResourceReference("ollama-extension"),
                Endpoint = endpoint
            });

        public ValueTask<IReadOnlyList<ModelProviderConfiguration>> ListAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class OllamaExtensionFactory(NativeRequestHandler capture) : WebApplicationFactory<OllamaAepModelProvider>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.ConfigureServices(services =>
        {
            services.AddHttpClient(OllamaInferenceOptions.HttpClientName, client =>
                client.BaseAddress = new Uri("http://ollama.test"))
                .ConfigurePrimaryHttpMessageHandler(() => capture);
            services.RemoveAll<OllamaApiClient>();
            services.AddSingleton(_ => new OllamaApiClient(new HttpClient(capture, disposeHandler: false)
            {
                BaseAddress = new Uri("http://ollama.test")
            }));
        });
    }

    private sealed class NativeRequestHandler(bool reportUsage = false, string? reply = null, Func<int, string>? script = null) : HttpMessageHandler
    {
        public JsonElement LastRequest { get; private set; }
        public List<JsonElement> Requests { get; } = [];
        public int RequestCount => Requests.Count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/tags")
                return Json("""{"models":[{"name":"qwen3.5:4b","model":"qwen3.5:4b","size":1}]}""");
            if (request.RequestUri.AbsolutePath == "/api/show")
                return Json("""{"capabilities":["completion","tools","thinking"]}""");
            Assert.AreEqual("/api/chat", request.RequestUri!.AbsolutePath);
            Assert.AreEqual(HttpMethod.Post, request.Method);
            LastRequest = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken));
            Requests.Add(LastRequest);
            var response = reportUsage
                ? """
                    {"model":"qwen3.5:4b","message":{"role":"assistant","content":"OK"},"done":false}
                    {"model":"qwen3.5:4b","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","prompt_eval_count":12,"eval_count":7}

                    """
                : """
                    {"model":"qwen3.5:4b","message":{"role":"assistant","content":"OK"},"done":true,"done_reason":"stop"}

                    """;
            // OllamaSharp aggregates streamed NDJSON for ordinary chat as well as streaming.
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(script?.Invoke(RequestCount - 1) ?? reply ?? response, Encoding.UTF8, "application/x-ndjson")
            };
        }

        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }
}
