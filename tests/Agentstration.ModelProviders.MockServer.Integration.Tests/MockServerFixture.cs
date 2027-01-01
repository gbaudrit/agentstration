using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MockServer.Client;
using MockServer.Client.Llm;
using MockServer.Client.Models;
using Request = MockServer.Client.Models.HttpRequest;
using Response = MockServer.Client.Models.HttpResponse;

[assembly: DoNotParallelize]

namespace Agentstration.ModelProviders.MockServerTests;

[TestClass]
public sealed class MockServerFixture
{
    internal const string OllamaChat = "/api/chat";
    internal const string OpenAiChat = "/v1/chat/completions";
    internal const string Model = "poc-model:latest";
    internal const string TestCredential = "agentstration-public-poc-fixture";
    private const int Port = 1080;
    private const string Image = "mockserver/mockserver:9.4.1@sha256:26fbb78c1b86815981867bcf202f5c9d35ab4b6aa8102e7a786f8ba21b6799f2";
    private static IContainer? container;
    internal static Uri Endpoint { get; private set; } = null!;
    internal static MockServerClient Client { get; private set; } = null!;
    internal static HttpClient Http { get; private set; } = null!;

    [AssemblyInitialize]
    public static async Task StartAsync(TestContext context)
    {
        var elapsed = Stopwatch.StartNew();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        container = new ContainerBuilder(Image)
            .WithPortBinding(Port, true)
            .WithCreateParameterModifier(parameters => parameters.HostConfig!.PortBindings!["1080/tcp"][0].HostIP = "127.0.0.1")
            .WithEnvironment("MOCKSERVER_ATTEMPT_TO_PROXY_IF_NO_MATCHING_EXPECTATION", "false")
            .WithEnvironment("MOCKSERVER_FORWARD_PROXY_BLOCK_PRIVATE_NETWORKS", "true")
            .WithEnvironment("MOCKSERVER_FORWARD_PROXY_TLS_X509_CERTIFICATES_TRUST_MANAGER_TYPE", "JVM")
            .WithEnvironment("MOCKSERVER_DYNAMICALLY_CREATE_CERTIFICATE_AUTHORITY_CERTIFICATE", "true")
            .WithEnvironment("MOCKSERVER_CERTIFICATE_DIRECTORY_TO_SAVE_DYNAMIC_SSL_CERTIFICATE", "/tmp")
            .WithEnvironment("MOCKSERVER_LOG_LEVEL", "WARN")
            .WithLabel("agentstration.poc", "mockserver")
            .WithEnvironment("MOCKSERVER_MAX_LOG_ENTRIES", "10000")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request
                .ForPort(Port).ForPath("/mockserver/status").WithMethod(HttpMethod.Put)))
            .Build();
        try
        {
            await container.StartAsync(limit.Token);
            Endpoint = new Uri($"http://127.0.0.1:{container.GetMappedPublicPort(Port)}/");
            Http = new HttpClient(LocalTransport()) { BaseAddress = Endpoint, Timeout = TimeSpan.FromSeconds(15) };
            Client = new MockServerClient(Endpoint.AbsoluteUri, Http);
            _ = await Client.StatusAsync();
            using var modeResponse = await Http.GetAsync("/mockserver/mode", limit.Token);
            modeResponse.EnsureSuccessStatusCode();
            using var mode = JsonDocument.Parse(await modeResponse.Content.ReadAsStringAsync(limit.Token));
            Assert.AreEqual("SIMULATE", mode.RootElement.GetProperty("mode").GetString());
            Assert.IsFalse(mode.RootElement.GetProperty("proxyUnmatchedRequests").GetBoolean());
            context.WriteLine($"MockServer startup including readiness, image cached if pre-pulled: {elapsed.Elapsed.TotalMilliseconds:F0} ms");
        }
        catch
        {
            await SaveLogsAsync(context);
            await StopAsync();
            throw;
        }
    }

    [AssemblyCleanup]
    public static async Task StopAsync()
    {
        Client?.Dispose();
        Http?.Dispose();
        if (container is not null)
        {
            await container.DisposeAsync();
            container = null;
        }
    }

    internal static SocketsHttpHandler LocalTransport() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = async (context, cancellationToken) =>
        {
            if (context.DnsEndPoint.Host != Endpoint.Host || context.DnsEndPoint.Port != Endpoint.Port)
                throw new HttpRequestException("Inference transport accepts only the MockServer fixture endpoint.");
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, Endpoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    internal static async Task<X509Certificate2> ReadTestAuthorityAsync(CancellationToken cancellationToken)
    {
        var pem = await container!.ReadFileAsync("/tmp/mockserver-ca.pem", cancellationToken);
        return X509Certificate2.CreateFromPem(Encoding.UTF8.GetString(pem));
    }

    internal static async Task SaveLogsAsync(TestContext context)
    {
        if (container is null) return;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var (stdout, stderr) = await container.GetLogsAsync(ct: limit.Token);
            var file = Path.Combine(context.TestResultsDirectory!, $"mockserver-{context.TestName ?? "startup"}-{Path.GetRandomFileName()}.log");
            await File.WriteAllTextAsync(file, stdout + Environment.NewLine + stderr, limit.Token);
            context.AddResultFile(file);
            if (Client is not null)
            {
                var trace = await Client.RetrieveRecordedRequestsAsync();
                var traceFile = Path.ChangeExtension(file, ".requests.json");
                // All model requests are synthetic. Export only the fields needed for diagnosis.
                await File.WriteAllTextAsync(traceFile, JsonSerializer.Serialize(trace.Select(request =>
                    new { request.Method, request.Path, request.Body })), limit.Token);
                context.AddResultFile(traceFile);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            context.WriteLine($"MockServer diagnostics unavailable: {exception.Message}");
        }
    }

    internal static Request Match(string method, string path) => Request.Request().WithMethod(method).WithPath(path).Build();

    internal static Expectation JsonReply(string method, string path, string body) => new()
    {
        HttpRequest = Match(method, path),
        HttpResponse = Response.Response().WithStatusCode(200).WithJsonBody(body).Build()
    };

    internal static Expectation Llm(string path, string provider, Completion completion, string model = Model)
        => LlmMockBuilder.LlmMock(path).WithProvider(provider).WithModel(model).RespondingWith(completion).Build();

    internal static Completion Usage(int input = 12, int output = 7) =>
        Completion.Create().WithUsage(global::MockServer.Client.Llm.Usage.Create().WithInputTokens(input).WithOutputTokens(output));

    internal static async Task<JsonElement[]> BodiesAsync(string path)
    {
        var requests = await Client.RetrieveRecordedRequestsAsync(Match("POST", path));
        return requests.Select(request => request.Body switch
        {
            string body => JsonSerializer.Deserialize<JsonElement>(body),
            Body { Json: { } body } => JsonSerializer.Deserialize<JsonElement>(body),
            Body { StringValue: { } body } => JsonSerializer.Deserialize<JsonElement>(body),
            JsonElement { ValueKind: JsonValueKind.String } body => JsonSerializer.Deserialize<JsonElement>(body.GetString()!),
            JsonElement body when body.TryGetProperty("json", out var json) => json,
            JsonElement body => body,
            _ => throw new InvalidOperationException("Missing request body.")
        }).ToArray();
    }

    internal static async Task AssertUnexpectedAsync(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent("{}") };
        using var response = await Http.SendAsync(request, cancellationToken);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
