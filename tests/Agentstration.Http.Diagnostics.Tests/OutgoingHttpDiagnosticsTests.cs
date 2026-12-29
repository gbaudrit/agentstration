using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Agentstration.Http.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Agentstration.Http.Diagnostics.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class OutgoingHttpDiagnosticsTests
{
    private const string RequestJson = "{\"input\":\"diagnostic-request\",\"api_key\":\"request-secret\",\"nested\":[{\"secretCapability\":\"grant-secret\"}]}";
    private const string ResponseJson = "{\"output\":\"diagnostic-response\",\"access_token\":\"response-secret\"}";

    [TestMethod]
    public async Task SuppressesBothBodiesForReferencePolicySamples()
    {
        var logs = new Logs();
        using var client = CreateClient(logs);
        using var response = await client.PostAsync("http://localhost/api/runtime/reference-policies/simulate", Json(RequestJson));
        Assert.AreEqual(ResponseJson, await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain("diagnostic-request", logs.Text);
        Assert.DoesNotContain("diagnostic-response", logs.Text);
    }

    [TestMethod]
    [DataRow("/health", "Healthy", true)]
    [DataRow("/health/live", "Degraded", true)]
    [DataRow("/health/ready", "Unhealthy", true)]
    [DataRow("/health-other", "Healthy", false)]
    [DataRow("/health", "private-health-detail", false)]
    public async Task OutgoingHealthSupportsStandardTextWithoutEnablingArbitraryTextCapture(string path, string value, bool captured)
    {
        var logs = new Logs();
        using var client = CreateClient(logs, send: (_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(value) }));
        using var response = await client.GetAsync("http://localhost" + path);
        Assert.AreEqual(value, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(captured, logs.Text.Contains(value, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CategoryBooleanControlsBothBodies(bool enabled)
    {
        var logs = new Logs();
        var options = new HttpDiagnosticsOptions { Enabled = true, Categories = { [HttpDiagnosticCategory.Api] = enabled } };
        using var client = CreateClient(logs, options);
        using var response = await client.PostAsync("http://localhost/api/workspaces/probe", Json(RequestJson));
        _ = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(enabled, logs.Text.Contains("HTTP outgoing", StringComparison.Ordinal));
        Assert.AreEqual(enabled, logs.Text.Contains("diagnostic-request", StringComparison.Ordinal));
        Assert.AreEqual(enabled, logs.Text.Contains("diagnostic-response", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("Health", "/health")]
    [DataRow("Awp", "/api/awp/v1/register")]
    [DataRow("Aep", "/aep/model-providers/probe/chat")]
    [DataRow("Aep", "/.well-known/aep")]
    [DataRow("Bff", "/bff/probe")]
    [DataRow("Api", "/api/workspaces/probe")]
    [DataRow("Other", "/probe")]
    public async Task CategoriesSelectOnlyTheirOwnRoutes(string category, string path)
    {
        using var traces = new Traces();
        var logs = new Logs();
        var selected = Enum.Parse<HttpDiagnosticCategory>(category);
        var categories = Enum.GetValues<HttpDiagnosticCategory>().ToDictionary(value => value, value => value == selected);
        using var client = CreateClient(logs, new HttpDiagnosticsOptions { Enabled = true, Categories = categories });
        using var response = await client.GetAsync("http://localhost" + path);
        _ = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(logs.Text, "diagnostic-response");
        StringAssert.Contains(logs.Text, "Category=" + category);
        Assert.IsNotEmpty(traces.Items);
        Assert.IsTrue(traces.Items.All(activity => Equals(category, activity.GetTagItem("agentstration.http.category"))));
    }

    [TestMethod]
    public async Task OutgoingCapturePreservesBytesAndUsesCorrelatedResponseSpan()
    {
        using var traces = new Traces();
        var logs = new Logs();
        string? received = null;
        using var client = CreateClient(logs, send: async (request, ct) =>
        {
            received = await request.Content!.ReadAsStringAsync(ct);
            Assert.IsTrue(request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("Agentstration.Http.Diagnostics.Active"), out var owner) && owner);
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = Json(ResponseJson) };
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://user:password@localhost/probe?token=query-secret") { Content = Json(RequestJson) };
        using var response = await client.SendAsync(request);
        Assert.AreEqual(RequestJson, received);
        Assert.AreEqual(ResponseJson, await response.Content.ReadAsStringAsync());
        var exchange = traces.Items.Single(item => item.OperationName == "http.outgoing.diagnostics");
        var payload = traces.Items.Single(item => item.OperationName == "http.response.payload");
        Assert.AreEqual(exchange.TraceId, payload.TraceId);
        Assert.AreEqual(exchange.SpanId, payload.ParentSpanId);
        AssertSafe(logs.Text + traces.Text);
        Assert.DoesNotContain("user:password", logs.Text + traces.Text);
    }

    [TestMethod]
    public async Task MetadataCanBeDisabledWithoutDisablingBodies()
    {
        var logs = new Logs();
        using var client = CreateClient(logs, new HttpDiagnosticsOptions { Enabled = true, LogMetadata = false });
        using var response = await client.GetAsync("http://localhost/probe");
        _ = await response.Content.ReadAsStringAsync();
        Assert.HasCount(2, logs.Items);
        StringAssert.Contains(logs.Text, "diagnostic-response");
    }

    [TestMethod]
    public async Task HeadersReadNeverConsumesResponseEarlyAndPartialDisposalOmitsBody()
    {
        var logs = new Logs();
        var stream = new CountingStream(Encoding.UTF8.GetBytes(ResponseJson));
        using var client = CreateStreamingClient(logs, stream);
        using (var response = await client.GetAsync("http://localhost/probe", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.AreEqual(0, stream.BytesRead);
            var body = await response.Content.ReadAsStreamAsync();
            var bytes = new byte[8];
            Assert.AreEqual(8, await body.ReadAsync(bytes));
            Assert.AreEqual(8, stream.BytesRead);
        }
        Assert.IsTrue(stream.Disposed);
        StringAssert.Contains(logs.Text, "incomplete");
        Assert.DoesNotContain("diagnostic-response", logs.Text);
    }

    [TestMethod]
    public async Task StreamingToEndCapturesOnlyAfterConsumptionAndHonorsCancellation()
    {
        var logs = new Logs();
        var stream = new CountingStream(Encoding.UTF8.GetBytes(ResponseJson));
        using var client = CreateStreamingClient(logs, stream);
        using var response = await client.GetAsync("http://localhost/probe", HttpCompletionOption.ResponseHeadersRead);
        using var body = await response.Content.ReadAsStreamAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await body.ReadExactlyAsync(new byte[1], cancelled.Token));
        Assert.AreEqual(0, stream.BytesRead);
        using var reader = new StreamReader(body);
        Assert.AreEqual(ResponseJson, await reader.ReadToEndAsync());
        StringAssert.Contains(logs.Text, "diagnostic-response");
    }

    [TestMethod]
    [DataRow("application/json", "{\"output\":\"short\",\"token\":\"hidden\"}", false)]
    [DataRow("application/json", "invalid diagnostic-response", false)]
    [DataRow("text/event-stream", "data: diagnostic-response", false)]
    [DataRow("application/octet-stream", "diagnostic-response", false)]
    [DataRow("application/json", "{\"output\":\"diagnostic-response\"}", true)]
    public async Task UnsupportedInvalidAndEncodedBodiesAreOmitted(string contentType, string value, bool encoded)
    {
        var logs = new Logs();
        using var client = CreateClient(logs, send: (_, _) =>
        {
            var content = new StringContent(value, Encoding.UTF8, contentType);
            if (encoded) content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var response = await client.GetAsync("http://localhost/probe");
        Assert.AreEqual(value, await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain("hidden", logs.Text);
        Assert.DoesNotContain("diagnostic-response", logs.Text);
    }

    [TestMethod]
    [DataRow('x', 100_000)]
    [DataRow('é', 130)]
    public async Task OversizedJsonIsOmittedWithoutLeakingUnredactedPrefix(char character, int count)
    {
        var logs = new Logs();
        var value = "{\"token\":\"response-secret\",\"content\":\"" + new string(character, count) + "\"}";
        using var client = CreateClient(logs, new HttpDiagnosticsOptions { Enabled = true, MaximumBodyBytes = 256 },
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Json(value) }));
        using var response = await client.GetAsync("http://localhost/probe");
        Assert.AreEqual(value, await response.Content.ReadAsStringAsync());
        StringAssert.Contains(logs.Text, "Truncated=True");
        Assert.DoesNotContain("response-secret", logs.Text);
        Assert.IsLessThan(1500, logs.Text.Length);
    }

    [TestMethod]
    public async Task ProtectedToolInvocationOmitsBodiesAndRestoresCaptureAfterItCompletes()
    {
        var logs = new Logs();
        using var client = CreateClient(logs);
        using (HttpDiagnosticPayloadScope.Suppress())
        {
            using var hidden = await client.PostAsync("http://localhost/probe", Json(RequestJson));
            Assert.AreEqual(ResponseJson, await hidden.Content.ReadAsStringAsync());
        }
        Assert.DoesNotContain("diagnostic-request", logs.Text);
        Assert.DoesNotContain("diagnostic-response", logs.Text);
        StringAssert.Contains(logs.Text, "HTTP outgoing");

        using var visible = await client.PostAsync("http://localhost/probe", Json(RequestJson));
        Assert.AreEqual(ResponseJson, await visible.Content.ReadAsStringAsync());
        StringAssert.Contains(logs.Text, "diagnostic-request");
        StringAssert.Contains(logs.Text, "diagnostic-response");
    }

    [TestMethod]
    [DataRow("http://localhost/excluded", false)]
    [DataRow("http://otherhost/probe", false)]
    [DataRow("http://localhost/probe/ignored", false)]
    [DataRow("http://localhost/probe/secrets/redeem", true)]
    [DataRow("http://localhost/probe/identity/login", true)]
    public async Task FiltersAndProtectedRoutesDoNotLeakPayloads(string uri, bool metadataExpected)
    {
        var logs = new Logs();
        var options = new HttpDiagnosticsOptions
        {
            Enabled = true,
            IncludedPaths = ["/probe"],
            ExcludedPaths = ["/probe/ignored"],
            IncludedHosts = ["localhost"]
        };
        using var client = CreateClient(logs, options);
        using var response = await client.PostAsync(uri, Json(RequestJson));
        _ = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(metadataExpected, !logs.Items.IsEmpty);
        Assert.DoesNotContain("diagnostic-request", logs.Text);
        Assert.DoesNotContain("diagnostic-response", logs.Text);
    }

    [TestMethod]
    public async Task TransportFailuresAreRecordedWithoutExceptionMessagesAndRethrown()
    {
        var logs = new Logs();
        var failure = new HttpRequestException("query-secret");
        using var client = CreateClient(logs, send: (_, _) => throw failure);
        var thrown = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetAsync("http://localhost/probe"));
        Assert.AreSame(failure, thrown);
        StringAssert.Contains(logs.Text, "HttpRequestException");
        Assert.DoesNotContain("query-secret", logs.Text);
    }

    private static HttpClient CreateClient(Logs logs, HttpDiagnosticsOptions? options = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? send = null) =>
        new(new HttpDiagnosticsHandler(options ?? new HttpDiagnosticsOptions { Enabled = true }, logs)
        {
            InnerHandler = new Stub(send ?? RespondAsync)
        });

    private static async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Content is not null) _ = await request.Content.ReadAsStringAsync(ct);
        return new(HttpStatusCode.OK) { Content = Json(ResponseJson) };
    }

    private static HttpClient CreateStreamingClient(Logs logs, Stream stream) =>
        CreateClient(logs, send: (_, _) =>
        {
            var content = new StreamContent(stream);
            content.Headers.ContentType = new("application/json");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

    private static void AssertSafe(string text)
    {
        foreach (var secret in new[] { "request-secret", "response-secret", "grant-secret", "query-secret" })
            Assert.DoesNotContain(secret, text);
        StringAssert.Contains(text, "REDACTED");
    }

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class Logs : ILogger<HttpDiagnosticsHandler>
    {
        public ConcurrentQueue<string> Items { get; } = new();
        public string Text => string.Join('\n', Items);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Items.Enqueue(formatter(state, exception));
    }

    private sealed class Traces : IDisposable
    {
        private readonly Activity parent = new Activity("outgoing-diagnostics-test")
            .SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded).Start();
        private readonly ActivityListener listener;
        public ConcurrentQueue<Activity> Items { get; } = new();
        public string Text => string.Join('\n', Items.SelectMany(item =>
            item.Events.SelectMany(evt => evt.Tags).Concat(item.TagObjects)).Select(tag => tag.Value));

        public Traces()
        {
            listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == HttpDiagnosticsExtensions.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                    options.Parent.TraceId == parent.TraceId ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
                ActivityStopped = activity =>
                {
                    if (activity.TraceId == parent.TraceId) Items.Enqueue(activity);
                }
            };
            ActivitySource.AddActivityListener(listener);
        }

        public void Dispose()
        {
            listener.Dispose();
            parent.Dispose();
        }
    }

    private sealed class CountingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int BytesRead { get; private set; }
        public bool Disposed { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = base.Read(buffer.Span);
            BytesRead += count;
            return ValueTask.FromResult(count);
        }
        protected override void Dispose(bool disposing) { Disposed |= disposing; base.Dispose(disposing); }
    }
}
