using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;

namespace Agentstration.Api.Tests;

[TestClass]
public sealed class NantesNewsHttpBootstrapTests
{
    private const string AgentName = "nantes-news-http";
    private const string ToolName = "http.get";
    private const string FeedUrl = "https://news.google.com/rss/search?q=Nantes%20when%3A1d&hl=fr&gl=FR&ceid=FR%3Afr";
    private const string ScopeQuery = "?scopeRef=%2Finstance";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ProfileAgentReceivesFreshRawRssThroughAnOrdinaryToolCallOnEachRun()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        var feed = new FeedTransport();
        var model = new RssModel();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.UseSetting("Agentstration:Bootstrap:Path", FindCatalog());
            AwpTestWorker.Configure(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientResolver>();
                services.AddSingleton<IChatClientResolver>(model);
                services.AddSingleton<IHttpMessageHandlerBuilderFilter>(feed);
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agentstration-Context", ResourceScopeRef.Instance.Value);
        var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var bootstrap = scope.ServiceProvider.GetRequiredService<IBootstrapProfileApiService>();
        var selection = new BootstrapProfileSelection([AgentName]);
        var plan = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
        Assert.IsTrue(plan.CanApply, string.Join("\n", plan.Resources.Select(item => item.Message)));
        var applied = await bootstrap.ApplyAsync(selection, plan.Digest, actor.PrincipalId, ct);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, applied.Definition.Status, applied.Definition.Error);
        var reapplied = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
        Assert.HasCount(3, reapplied.Resources);
        Assert.IsTrue(reapplied.Resources.All(item => item.Disposition == BootstrapResourceDisposition.Skip));
        Assert.AreEqual(0, feed.RequestCount);

        var agent = await client.GetFromJsonAsync<AgentResource>("/api/agents/" + AgentName + ScopeQuery, ct);
        Assert.IsNotNull(agent);
        Assert.AreEqual("agentstration." + ToolName, agent.Definition.Tools.Single().Name);
        await using var worker = await AwpTestWorker.StartAsync(factory);
        for (var index = 1; index <= 2; index++)
        {
            using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
            {
                Agent = new(AgentName, agent.Generation) { ScopeRef = ResourceScopeRef.Instance, ResourceUid = agent.Uid },
                ExecutionScopeRef = ResourceScopeRef.Instance,
                Input = new() { Messages = [new(RuntimeMessageRole.User, "Quelles sont les actualités de Nantes ?")] },
                Execution = new() { PersistToolResponses = true },
                Origin = RuntimeRunOrigin.Api
            }, ct);
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            var run = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
            do
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                run = (await client.GetFromJsonAsync<RuntimeRun>("/api/runtime/runs/" + run.Id + ScopeQuery, ct))!;
            } while (run.Status.State is RuntimeRunState.Pending or RuntimeRunState.Running);
            Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, run.Status.ErrorCode);
            Assert.AreEqual(index, feed.RequestCount);
            Assert.AreEqual(FeedTransport.Xml(index), model.LastXml);

            var call = run.Status.ToolCalls.Single(item => item.Name == ToolName);
            Assert.IsTrue(call.HasResponse);
            var capture = await client.GetFromJsonAsync<ToolResponseCapture>($"/api/tool-governance/runtime/{run.Id}/response" + ScopeQuery
                + $"&toolCallId={Uri.EscapeDataString(call.Id)}&invocationId={Uri.EscapeDataString(call.InvocationId)}", ct);
            Assert.IsNotNull(capture);
            Assert.IsFalse(capture.IsTruncated);
            using var capturedJson = JsonDocument.Parse(capture.Content);
            Assert.AreEqual(FeedTransport.Xml(index), capturedJson.RootElement.GetProperty("content").GetString());
        }
    }

    private static string FindCatalog()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var catalog = Path.Combine(directory.FullName, "deploy", "bootstrap", "profiles");
            if (Directory.Exists(catalog)) return catalog;
        }
        throw new DirectoryNotFoundException("The repository Bootstrap catalog is unavailable.");
    }

    private sealed class FeedTransport : IHttpMessageHandlerBuilderFilter
    {
        private int requestCount;
        public int RequestCount => Volatile.Read(ref requestCount);

        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            if (builder.Name == "agentstration-tool-http-get") builder.AdditionalHandlers.Insert(0, new FeedHandler(this));
            if (builder.Name == "agentstration-aep") builder.AdditionalHandlers.Insert(0, new OfflineAepHandler());
        };

        public static string Xml(int sequence) => $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<rss version=\"2.0\"><channel><item><title>Édition {sequence} &amp; Nantes</title></item></channel></rss>";

        private sealed class FeedHandler(FeedTransport transport) : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.AreEqual(HttpMethod.Get, request.Method);
                Assert.AreEqual(FeedUrl, request.RequestUri!.AbsoluteUri);
                var sequence = Interlocked.Increment(ref transport.requestCount);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Xml(sequence), Encoding.UTF8, "application/rss+xml")
                });
            }
        }

        private sealed class OfflineAepHandler : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    private sealed class RssModel : IChatClientResolver, IChatClient
    {
        public string? LastXml { get; private set; }
        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var result = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().SingleOrDefault();
            if (result is not null)
            {
                var payload = JsonSerializer.SerializeToElement(result.Result);
                Assert.AreEqual("application/rss+xml", payload.GetProperty("mediaType").GetString());
                LastXml = payload.GetProperty("content").GetString();
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Actualités consultées.")) { FinishReason = ChatFinishReason.Stop });
            }

            var tool = options!.Tools!.OfType<AIFunctionDeclaration>().Single(value => value.Name == ToolName);
            Assert.Contains(ToolName, options.Instructions!);
            Assert.Contains(FeedUrl, options.Instructions!);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("read-rss", tool.Name, new Dictionary<string, object?> { ["url"] = FeedUrl })]))
            { FinishReason = ChatFinishReason.ToolCalls });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
