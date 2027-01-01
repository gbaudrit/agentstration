using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Agentstration.Http.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Agentstration.Http.Diagnostics.Tests;

[TestClass]
[DoNotParallelize]
public sealed class HttpDiagnosticsTests
{
    private const string RequestJson = "{\"input\":\"diagnostic-request\",\"api_key\":\"request-secret\",\"nested\":[{\"secretCapability\":\"grant-secret\"}]}";
    private const string ResponseJson = "{\"output\":\"diagnostic-response\",\"access_token\":\"response-secret\"}";

    [TestMethod]
    public async Task SafeAwpErrorAliasRemainsDiagnosableWhileGenericCodesStayRedacted()
    {
        var logs = new Logs();
        var builder = Builder(logs);
        await using var app = builder.Build();
        app.UseAgentstrationHttpDiagnostics();
        app.MapGet("/api/awp/v1/probe", () => Results.Problem(statusCode: 422, extensions: new Dictionary<string, object?>
        {
            ["code"] = "generic-sensitive-code",
            ["errorCode"] = "tool_argument_minimum_length",
            ["contractFailure"] = new { path = "$.request.snapshotId" }
        }));
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/api/awp/v1/probe");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("generic-sensitive-code", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain("generic-sensitive-code", logs.Text);
        Assert.Contains("tool_argument_minimum_length", logs.Text);
        Assert.Contains("$.request.snapshotId", logs.Text);
    }

    [TestMethod]
    [DataRow("Agentstration.Web")]
    [DataRow("Agentstration.Console.Web")]
    [DataRow("Agentstration.Workplace.Web")]
    [DataRow("Agentstration.Runtime.Worker.MicrosoftAgentFramework")]
    public async Task HostDefaultsCaptureHealthAndDescribeEmptyGetRequest(string host)
    {
        using var traces = new Traces();
        var logs = new Logs();
        var builder = Builder(logs,
            settingsFile: Path.Combine(AppContext.BaseDirectory, "TestAssets", host + ".json"));
        builder.Services.AddHealthChecks();
        await using var app = builder.Build();
        app.UseAgentstrationHttpDiagnostics();
        app.MapHealthChecks("/health");
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/health");
        Assert.AreEqual("Healthy", await response.Content.ReadAsStringAsync());
        StringAssert.Contains(logs.Text, "[empty body]");
        StringAssert.Contains(logs.Text, "Healthy");
        var activity = traces.Items.Single();
        Assert.AreEqual("Health", activity.GetTagItem("agentstration.http.category"));
        Assert.HasCount(2, activity.Events);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IncomingCategoryBooleanControlsPayloads(bool enabled)
    {
        var logs = new Logs();
        var builder = Builder(logs, extra: new() { ["Categories:Api"] = enabled.ToString() });
        await using var app = builder.Build();
        app.UseAgentstrationHttpDiagnostics();
        app.MapGet("/api/probe", async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(ResponseJson);
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/api/probe");
        Assert.AreEqual(ResponseJson, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(enabled, logs.Text.Contains("diagnostic-response", StringComparison.Ordinal));
        Assert.AreEqual(enabled, !logs.Items.IsEmpty);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void AppHostDefaultsDisableEveryCategory()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "TestAssets", "Agentstration.AppHost.json")).Build();
        var options = configuration.GetSection(HttpDiagnosticsOptions.SectionName).Get<HttpDiagnosticsOptions>()!;
        Assert.IsFalse(options.Enabled);
        Assert.AreEqual(Enum.GetValues<HttpDiagnosticCategory>().Length, options.Categories.Count);
        Assert.IsTrue(options.Categories.Values.All(enabled => !enabled));
    }

    [TestMethod]
    public async Task IncomingCapturePreservesBytesRedactsSecretsAndAttachesPayloadsToTrace()
    {
        using var traces = new Traces();
        var logs = new Logs();
        var builder = Builder(logs);
        await using var app = builder.Build();
        app.UseAgentstrationHttpDiagnostics();
        string? received = null;
        app.MapPost("/probe", async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            received = await reader.ReadToEndAsync(context.RequestAborted);
            context.Response.StatusCode = 422;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(ResponseJson, context.RequestAborted);
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.PostAsync("/probe?token=query-secret", Json(RequestJson));
        Assert.AreEqual(RequestJson, received);
        Assert.AreEqual(ResponseJson, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var diagnostic = traces.Items.Single(item => item.OperationName == "http.incoming.diagnostics");
        Assert.HasCount(2, diagnostic.Events);
        Assert.AreEqual(ActivityStatusCode.Error, diagnostic.Status);
        AssertSafe(logs.Text + traces.Text);
        StringAssert.Contains(logs.Text, "diagnostic-request");
        StringAssert.Contains(logs.Text, "diagnostic-response");
        StringAssert.Contains(logs.Text, diagnostic.TraceId.ToString());
    }

    [TestMethod]
    public async Task IncomingPipeWriterPreservesBufferedOutputAndDuplicateJsonPropertiesAreSafe()
    {
        var logs = new Logs();
        var builder = Builder(logs);
        await using var app = builder.Build();
        app.UseAgentstrationHttpDiagnostics();
        const string value = "{\"token\":\"response-secret\",\"token\":\"response-secret\",\"output\":\"diagnostic-response\"}";
        app.MapGet("/probe", context =>
        {
            context.Response.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(value);
            bytes.CopyTo(context.Response.BodyWriter.GetMemory(bytes.Length));
            context.Response.BodyWriter.Advance(bytes.Length);
            return Task.CompletedTask;
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/probe");
        Assert.AreEqual(value, await response.Content.ReadAsStringAsync());
        StringAssert.Contains(logs.Text, "diagnostic-response");
        Assert.DoesNotContain("response-secret", logs.Text);
    }

    [TestMethod]
    public async Task ModelInputComparisonResponseCannotEnterHttpDiagnostics()
    {
        var logs = new Logs();
        var builder = Builder(logs);
        await using var app = builder.Build();
        app.UseAgentstrationHttpDiagnostics();
        const string path = "/api/tool-governance/flow/run/model-calls/id/comparison";
        app.MapGet(path, () => new { before = "sensitive-model-input" });
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(path);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "sensitive-model-input");
        Assert.DoesNotContain("sensitive-model-input", logs.Text);
    }

    [TestMethod]
    [DataRow("register")]
    [DataRow("resolve")]
    public async Task RuntimeReferenceTransportKeepsOnlyMetadataInDevelopment(string operation)
    {
        using var traces = new Traces();
        var logs = new Logs();
        var builder = Builder(logs, extra: new() { ["LogMetadata"] = "true", ["Categories:Api"] = "true" });
        AddProbe(builder);
        await using var app = builder.Build();
        app.UseAgentstrationHttpDiagnostics();
        var path = "/api/internal/runtime/v1/references/" + operation;
        string? received = null;
        app.MapPost(path, async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            received = await reader.ReadToEndAsync(context.RequestAborted);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(ResponseJson, context.RequestAborted);
        });
        await app.StartAsync();

        using var incoming = app.GetTestClient();
        using var incomingResponse = await incoming.PostAsync(path, Json(RequestJson));
        Assert.AreEqual(RequestJson, received);
        Assert.AreEqual(ResponseJson, await incomingResponse.Content.ReadAsStringAsync());
        using var outgoing = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient("probe");
        using var outgoingResponse = await outgoing.PostAsync("http://localhost" + path, Json(RequestJson));
        Assert.AreEqual(ResponseJson, await outgoingResponse.Content.ReadAsStringAsync());

        StringAssert.Contains(logs.Text, "HTTP incoming");
        StringAssert.Contains(logs.Text, "HTTP outgoing");
        CollectionAssert.AreEquivalent(new[] { "http.incoming.diagnostics", "http.outgoing.diagnostics" },
            traces.Items.Select(activity => activity.OperationName).ToArray());
        Assert.IsTrue(traces.Items.All(activity => !activity.Events.Any()));
        foreach (var value in new[] { "diagnostic-request", "diagnostic-response", "request-secret", "grant-secret", "response-secret" })
            Assert.DoesNotContain(value, logs.Text + traces.Text);
    }

    [TestMethod]
    public async Task IncomingResponseFlushesBeforeEndpointFinishes()
    {
        var logs = new Logs();
        var builder = Builder(logs);
        await using var app = builder.Build();
        app.UseAgentstrationHttpDiagnostics();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/probe", async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"output\":");
            await context.Response.Body.FlushAsync();
            await release.Task.WaitAsync(context.RequestAborted);
            await context.Response.WriteAsync("\"diagnostic-response\"}");
        });
        await app.StartAsync();
        using var client = app.GetTestClient();
        try
        {
            using var response = await client.GetAsync("/probe", HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(10));
            using var stream = await response.Content.ReadAsStreamAsync();
            var prefix = new byte[10];
            await stream.ReadExactlyAsync(prefix).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual("{\"output\":", Encoding.UTF8.GetString(prefix));
            release.SetResult();
            using var reader = new StreamReader(stream);
            Assert.AreEqual("\"diagnostic-response\"}", await reader.ReadToEndAsync());
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MasterSwitchControlsBothBodies(bool enabled)
    {
        var logs = new Logs();
        var builder = Builder(logs, enabled: enabled);
        AddProbe(builder);
        await using var app = builder.Build();
        using var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient("probe");
        using var result = await client.PostAsync("http://localhost/probe", Json(RequestJson));
        _ = await result.Content.ReadAsStringAsync();
        Assert.AreEqual(enabled, logs.Text.Contains("diagnostic-request", StringComparison.Ordinal));
        Assert.AreEqual(enabled, logs.Text.Contains("diagnostic-response", StringComparison.Ordinal));
        Assert.AreEqual(enabled, logs.Items.Any(item => item.Contains("payload", StringComparison.Ordinal)));
        Assert.AreEqual(enabled, logs.Text.Contains("HTTP outgoing", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task DisabledDiagnosticsLeaveTransportAndExistingActivityAlone()
    {
        using var traces = new Traces();
        var logs = new Logs();
        var builder = Builder(logs, enabled: false);
        AddProbe(builder);
        await using var app = builder.Build();
        using var parent = new Activity("existing-http-context").Start();
        using var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient("probe");
        using var response = await client.PostAsync("http://localhost/probe", Json(RequestJson));
        Assert.AreEqual(ResponseJson, await response.Content.ReadAsStringAsync());
        Assert.IsEmpty(logs.Items);
        Assert.IsEmpty(traces.Items);
        Assert.AreSame(parent, Activity.Current);
    }

    [TestMethod]
    public async Task ExcludedPathsComeFromConfigurationWithoutImplicitArrayEntries()
    {
        var logs = new Logs();
        var builder = Builder(logs, extra: new() { ["ExcludedPaths:0"] = "/unused" });
        AddProbe(builder);
        await using var app = builder.Build();
        using var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient("probe");
        using var response = await client.GetAsync("http://localhost/health");
        _ = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(logs.Text, "diagnostic-response");
    }

    [TestMethod]
    public void RegistrationBindsOutgoingDiagnosticSettingsFromConfiguration()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Development
        });
        const string prefix = "Observability:Http:";
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [prefix + "Enabled"] = "true",
            [prefix + "LogMetadata"] = "false",
            [prefix + "MaximumBodyBytes"] = "256",
            [prefix + "IncludedPaths:0"] = "/probe",
            [prefix + "ExcludedPaths:0"] = "/probe/ignored",
            [prefix + "IncludedHosts:0"] = "localhost",
            [prefix + "Categories:Health"] = "false",
            [prefix + "Categories:Api"] = "true",
            [prefix + "Categories:Awp"] = "false",
            [prefix + "Categories:Aep"] = "false",
            [prefix + "Categories:Bff"] = "false",
            [prefix + "Categories:Other"] = "false"
        });

        builder.AddAgentstrationHttpDiagnostics();
        using var services = builder.Services.BuildServiceProvider();
        var options = services.GetRequiredService<HttpDiagnosticsOptions>();

        Assert.IsTrue(options.Enabled);
        Assert.IsFalse(options.LogMetadata);
        Assert.AreEqual(256, options.MaximumBodyBytes);
        CollectionAssert.AreEqual(new[] { "/probe" }, options.IncludedPaths);
        CollectionAssert.AreEqual(new[] { "/probe/ignored" }, options.ExcludedPaths);
        CollectionAssert.AreEqual(new[] { "localhost" }, options.IncludedHosts);
        Assert.HasCount(6, options.Categories);
        Assert.IsTrue(options.Categories[HttpDiagnosticCategory.Api]);
        Assert.IsFalse(options.Categories[HttpDiagnosticCategory.Health]);
        Assert.IsFalse(options.Categories[HttpDiagnosticCategory.Awp]);
        Assert.IsFalse(options.Categories[HttpDiagnosticCategory.Aep]);
        Assert.IsFalse(options.Categories[HttpDiagnosticCategory.Bff]);
        Assert.IsFalse(options.Categories[HttpDiagnosticCategory.Other]);
    }

    [TestMethod]
    [DataRow("Production", "Enabled", "true")]
    [DataRow("Development", "MaximumBodyBytes", "1")]
    [DataRow("Development", "MaximumBodyBytes", "1048577")]
    [DataRow("Development", "IncludedPaths:0", "relative")]
    [DataRow("Development", "IncludedHosts:0", "https://localhost")]
    [DataRow("Development", "Categories:Invalid", "true")]
    [DataRow("Development", "Categories:Health", "Invalid")]
    [DataRow("Development", "Categories:Health", "Off")]
    [DataRow("Development", "Categories:Health", "Bodies")]
    [DataRow("Development", "Categories:Health", "100")]
    [DataRow("Production", "Categories:Health", "true")]
    public void InvalidConfigurationFailsAtStartup(string environment, string key, string value)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => Builder(new Logs(), environment: environment, extra: new() { [key] = value }));
    }

    private static WebApplicationBuilder Builder(Logs logs, bool enabled = true, string environment = "Development", Dictionary<string, string?>? extra = null,
        string? settingsFile = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        if (settingsFile is not null) builder.Configuration.AddJsonFile(settingsFile);
        var configuration = new Dictionary<string, string?>
        {
            ["Enabled"] = enabled.ToString()
        };
        if (extra is not null) foreach (var entry in extra) configuration[entry.Key] = entry.Value;
        builder.Configuration.AddInMemoryCollection(configuration.Select(entry =>
            new KeyValuePair<string, string?>(HttpDiagnosticsOptions.SectionName + ":" + entry.Key, entry.Value)));
        builder.AddAgentstrationHttpDiagnostics();
        return builder;
    }

    private static void AddProbe(WebApplicationBuilder builder) =>
        builder.Services.AddHttpClient("probe").ConfigurePrimaryHttpMessageHandler(() => new Stub(async (request, ct) =>
        {
            if (request.Content is not null) _ = await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = Json(ResponseJson) };
        }));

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

    private sealed class Logs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Items { get; } = new();
        public string Text => string.Join('\n', Items);
        public ILogger CreateLogger(string categoryName) => categoryName.StartsWith("Agentstration.Http.Diagnostics", StringComparison.Ordinal) ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Items.Enqueue(formatter(state, exception));
        public void Dispose() { }
    }

    private sealed class Traces : IDisposable
    {
        public ConcurrentQueue<Activity> Items { get; } = new();
        private readonly ActivityListener listener;
        public string Text => string.Join('\n', Items.SelectMany(item => item.Events.SelectMany(evt => evt.Tags).Concat(item.TagObjects)).Select(tag => tag.Value));
        public Traces()
        {
            listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == HttpDiagnosticsExtensions.ActivitySourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Items.Enqueue
            };
            ActivitySource.AddActivityListener(listener);
        }
        public void Dispose() => listener.Dispose();
    }
}
