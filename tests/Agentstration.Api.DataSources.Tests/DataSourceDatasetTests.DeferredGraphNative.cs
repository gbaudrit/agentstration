extern alias OllamaExtension;

using System.Net;
using System.Text;
using System.Text.Json;
using OllamaExtension::Agentstration.Extensions.Ollama;
using Agentstration.ModelProviders;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    private sealed class GraphNativeResolver(IChatClient chat) : IChatClientResolver
    {
        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(chat);
    }

    private sealed class GraphOllamaFixture(GraphCorrectionModel model) : WebApplicationFactory<OllamaAepModelProvider>
    {
        private int requestCount;
        private JsonElement? declarationsBeforeCorrection;
        public int RequestCount => Volatile.Read(ref requestCount);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Ollama:Endpoint", "http://ollama.test");
            builder.ConfigureServices(services => services.AddHttpClient(OllamaInferenceOptions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new NativeHandler(this, model)));
        }

        private sealed class NativeHandler(GraphOllamaFixture fixture, GraphCorrectionModel model) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.AreEqual("/api/chat", request.RequestUri?.AbsolutePath);
                Assert.IsNotNull(request.Content);
                using var document = JsonDocument.Parse(await request.Content.ReadAsByteArrayAsync(cancellationToken));
                var body = document.RootElement;
                var nativeMessages = body.GetProperty("messages").EnumerateArray().ToArray();
                var system = nativeMessages.Single(message => message.GetProperty("role").GetString() == "system");
                Assert.IsTrue(JsonElement.DeepEquals(system, nativeMessages[0]));
                var options = new ChatOptions { Instructions = system.GetProperty("content").GetString() };
                if (body.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array)
                    options.Tools = tools.EnumerateArray().Select(tool =>
                    {
                        var function = tool.GetProperty("function");
                        return (AITool)AIFunctionFactory.CreateDeclaration(function.GetProperty("name").GetString()!,
                            function.GetProperty("description").GetString(), function.GetProperty("parameters"));
                    }).ToList();
                var history = nativeMessages.Skip(1).Select(MapMessage).ToArray();
                if (tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0)
                {
                    fixture.declarationsBeforeCorrection ??= tools.Clone();
                    Assert.IsTrue(JsonElement.DeepEquals(fixture.declarationsBeforeCorrection.Value, tools));
                }
                var response = await model.GetResponseAsync(history, options, cancellationToken);
                var assistant = response.Messages.Single();
                var calls = assistant.Contents.OfType<FunctionCallContent>().Select((call, index) => new
                {
                    id = call.CallId,
                    function = new { index, name = call.Name, arguments = call.Arguments }
                }).ToArray();
                var json = JsonSerializer.Serialize(new
                {
                    model = "qwen3.5:4b",
                    message = new
                    {
                        role = "assistant",
                        content = assistant.Text,
                        thinking = assistant.Contents.OfType<TextReasoningContent>().SingleOrDefault()?.Text,
                        tool_calls = calls.Length == 0 ? null : calls
                    },
                    done = true,
                    done_reason = "stop"
                });
                Interlocked.Increment(ref fixture.requestCount);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json + "\n", Encoding.UTF8, "application/x-ndjson")
                };
            }

            private static ChatMessage MapMessage(JsonElement message)
            {
                var role = new ChatRole(message.GetProperty("role").GetString()!);
                var text = message.GetProperty("content").GetString();
                if (role == ChatRole.Tool)
                {
                    Assert.IsFalse(string.IsNullOrWhiteSpace(message.GetProperty("tool_name").GetString()));
                    return new(role, [new FunctionResultContent(message.GetProperty("tool_call_id").GetString()!,
                        JsonSerializer.Deserialize<JsonElement>(text!))]);
                }
                List<AIContent> contents = [];
                if (text is { Length: > 0 }) contents.Add(new TextContent(text));
                if (message.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.String)
                    contents.Add(new TextReasoningContent(thinking.GetString()));
                if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    foreach (var call in calls.EnumerateArray())
                    {
                        var function = call.GetProperty("function");
                        contents.Add(new FunctionCallContent(call.GetProperty("id").GetString()!,
                            function.GetProperty("name").GetString()!,
                            function.GetProperty("arguments").Deserialize<Dictionary<string, object?>>()));
                    }
                return new(role, contents);
            }
        }
    }
}
