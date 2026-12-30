using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task PublishedRelayRecoversASealedReplyWithoutLoggingProtectedContent()
    {
        var connection = StructuredStorageFixture.RequirePostgreSql();
        var directory = Directory.CreateTempSubdirectory("relay-restart-");
        try { await VerifyRelayRecoveryAsync(connection, directory); }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task VerifyRelayRecoveryAsync(string connection, DirectoryInfo directory)
    {
        using var probe = new DeferredKnowledgeProbe();
        using var logs = new RelayLogs();
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> CreateAuthority() =>
            DeferredKnowledgeFactory(probe, null, directory.FullName).WithWebHostBuilder(builder =>
                builder.ConfigureLogging(logging => logging.AddProvider(logs).AddFilter<RelayLogs>(null, LogLevel.Trace)));
        await using var first = CreateAuthority();
        var context = await GetBootstrapContextAsync(first);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        using var caller = first.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        using var forwarding = new SwitchableTestTransport(first.Server.CreateHandler());
        using var secretClient = new HttpClient(forwarding, disposeHandler: false);
        await using var storage = await StructuredStorageFixture.StartAsync(first.Services, secretClient, scope, true, legacyCollections: false);
        var schema = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""{"type":"object","required":["title"],"properties":{"title":{"type":"string"}}}"""));
        var design = await storage.AdoptAsync(first.Services, scope, "relay-recovery", schema, ["title"]);
        var publisher = first.Services.GetRequiredService<IStoreIngestionToolPublisher>();
        await publisher.PublishAsync(design.Destination, new("recover", "Ingest", "1.0.0", design, false), default);
        var definitions = first.Services.GetRequiredService<ToolDefinitionService>();
        var resource = (await definitions.GetPublicationAsync("recover.v1.0.0", default, scope, default))!.Value;
        var relay = (RelayToolDefinitionProperties)resource.Definition;
        var binding = (LiteralToolArgumentBinding)relay.Bindings.Single();
        Assert.AreEqual("/exposure", binding.Path);
        var exposure = binding.Value.GetString()!;
        Assert.IsFalse(relay.InputSchema.GetProperty("properties").TryGetProperty("exposure", out _));
        Assert.IsFalse(relay.InputSchema.GetProperty("properties").TryGetProperty("operation", out _));
        logs.Exposure = exposure;
        const string privateTitle = RelayLogs.Title;
        var args = JsonSerializer.SerializeToElement(new { data = new { title = privateTitle }, idempotencyKey = "same" });
        var call = new ToolDefinitionInvocation(context.TenantId, new(context.WorkspaceId), context.PrincipalId, default,
            "recover.v1.0.0", "call-1", "same-run", args, ToolDefinitionCallerKind.Flow, "flow:owned",
            new(FlowRunId: "owned", FlowStepId: "send", InvocationId: "send-1"))
        { DefinitionScopeRef = scope };
        async Task VerifyPublicationAsync(StructuredIngestionReceipt receipt)
        {
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                SELECT publication_id, digest, sealed,
                    (SELECT count(*) FROM asc_jsonb.documents WHERE space_id=@space)
                FROM asc_jsonb.publications WHERE space_id=@space
                """, db);
            cmd.Parameters.AddWithValue("space", design.Destination.Uid.ToString("N"));
            await using var rows = await cmd.ExecuteReaderAsync();
            Assert.IsTrue(await rows.ReadAsync());
            Assert.AreEqual(receipt.PublicationId, rows.GetString(0));
            Assert.AreEqual(receipt.Digest, rows.GetString(1));
            Assert.IsTrue(rows.GetBoolean(2));
            Assert.AreEqual(1L, rows.GetInt64(3));
            Assert.IsFalse(await rows.ReadAsync());
        }
        var executor = first.Services.GetRequiredService<IToolDefinitionExecutor>();
        ToolDefinitionInvocationResult? lost = null;
        async Task LoseFirstReplyAsync()
        {
            lost = await executor.ExecuteAsync(call, default);
            throw new TimeoutException("The response was lost before reaching the caller.");
        }

        await Assert.ThrowsExactlyAsync<TimeoutException>(LoseFirstReplyAsync);
        Assert.IsNotNull(lost);
        Assert.AreEqual(resource.Uid, lost.Receipt.Relay!.PublicationUid);
        var original = lost.Output!.Value;
        var receipt = original.GetProperty("receipt").Deserialize<StructuredIngestionReceipt>(JsonSerializerOptions.Web)!;
        await VerifyPublicationAsync(receipt);
        Assert.AreEqual("owned", original.GetProperty("producer").GetProperty("runId").GetString());
        Assert.AreEqual("send", original.GetProperty("producer").GetProperty("flowStepId").GetString());
        Assert.IsFalse(original.GetRawText().Contains(privateTitle, StringComparison.Ordinal));
        var serialized = JsonSerializer.Serialize(call, JsonSerializerOptions.Web);
        await first.DisposeAsync();
        await using var restarted = CreateAuthority();
        forwarding.SwitchTo(restarted.Server.CreateHandler());
        var restoredContext = await GetBootstrapContextAsync(restarted);
        Assert.AreEqual(context.WorkspaceId, restoredContext.WorkspaceId);
        using var again = restarted.Services.GetRequiredService<IRequestContextScopeFactory>().Push(restoredContext);
        var retry = restarted.Services.GetRequiredService<IToolDefinitionExecutor>();
        var replay = JsonSerializer.Deserialize<ToolDefinitionInvocation>(serialized, JsonSerializerOptions.Web)! with { CallId = "call-2" };
        var recovered = await retry.ExecuteAsync(replay, default);
        Assert.IsTrue(JsonElement.DeepEquals(original, recovered.Output!.Value));
        Assert.AreEqual(lost.Receipt.Relay, recovered.Receipt.Relay);
        await VerifyPublicationAsync(receipt);
        var conflict = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() => retry.ExecuteAsync(replay with
        { CallId = "call-3", Arguments = JsonSerializer.SerializeToElement(new { data = new { title = "conflict" }, idempotencyKey = "same" }) }, default));
        Assert.AreEqual("store_provider_idempotency_conflict", conflict.Code);
        await VerifyPublicationAsync(receipt);
        var ingestion = restarted.Services.GetRequiredService<IStructuredIngestion>();
        var plan = await ingestion.AdmitAsync(design, new(scope, ResourceNamespace.Default, ToolResourceKinds.ToolDefinition, "recover"), default);
        var retained = (await ingestion.RetainAsync(plan, receipt, default)).Store!;
        Assert.AreEqual(receipt.Digest, retained.PublicationDigest);
        Assert.AreEqual(receipt.Members.Single().Id, retained.Members.Single().Id);
        Assert.AreEqual(design.Destination.Uid, retained.StoreUid);
        Assert.AreEqual(design.Destination.ModelRevisionUid, retained.ModelRevisionUid);
        Assert.AreEqual(design.EntitySetUid, retained.EntitySetUid);
        Assert.IsGreaterThan(0, logs.TraceEvents);
        Assert.IsFalse(logs.Disclosed);
        Assert.IsFalse(logs.ContainsMarker(JsonSerializer.Serialize(new[] { lost, recovered }, JsonSerializerOptions.Web)));
    }

    // Only keep counters. Neither the log messages nor the protected material go to test output.
    private sealed class RelayLogs : ILoggerProvider
    {
        public const string Title = "relay-value-d8f241f2";
        public string? Exposure { get; set; }
        private int traces;
        private int disclosures;
        public int TraceEvents => Volatile.Read(ref traces);
        public bool Disclosed => Volatile.Read(ref disclosures) != 0;

        public bool ContainsMarker(string text) => text.Contains(Title, StringComparison.Ordinal)
            || Exposure is { Length: > 0 } plan && text.Contains(plan, StringComparison.Ordinal)
            || text.Contains("public-disposable-structured-product-fixture", StringComparison.Ordinal)
            || text.Contains("public-disposable-database-fixture", StringComparison.Ordinal);

        public ILogger CreateLogger(string categoryName) => new Counter(this, categoryName);
        public void Dispose() { }

        private sealed class Counter(RelayLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<T>(T state) where T : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<T>(LogLevel level, EventId id, T state, Exception? error, Func<T, Exception?, string> formatter)
            {
                if (level == LogLevel.Trace && category.StartsWith("ModelContextProtocol.Client.", StringComparison.Ordinal))
                    Interlocked.Increment(ref owner.traces);
                if (owner.ContainsMarker(formatter(state, error) + error?.ToString()))
                    Interlocked.Increment(ref owner.disclosures);
            }
        }
    }
}
