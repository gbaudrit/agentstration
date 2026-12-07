using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.Asc.Server;
using Agentstration.DataSpaces;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Builtins;
using Agentstration.Infrastructure.Storage;
using Agentstration.JsonSchemaToEdm;
using Agentstration.Schemas;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class RssStructuredIngestionTests
{
    private const string MediaType = "application/rss+xml";
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    public async Task SelectedFeedItemsReachPublicationWithExactEvidence(int count)
    {
        var fixture = new RssPublication(recordLimit: 2);
        var original = Feed(count);
        var logical = await AdaptAsync(original);
        var first = await fixture.IngestAsync(original, logical);
        var replay = await fixture.IngestAsync(original, logical);

        Assert.IsNull(first.Error);
        Assert.IsNull(replay.Error);
        Assert.IsNotNull(first.Data);
        Assert.IsNotNull(replay.Data);
        Assert.AreEqual(count, first.Data.Publication.Count);
        Assert.AreEqual(first.Data.Publication, replay.Data.Publication);
        CollectionAssert.AreEqual(first.Data.Members.ToArray(), replay.Data.Members.ToArray());
        Assert.AreEqual(AscValidation.Digest(original), first.Data.Input.Digest);
        Assert.AreEqual(AscStructuredEvidence.Digest(logical), first.Data.LogicalDigest);
        Assert.IsNotNull(fixture.Prepared);
        CollectionAssert.AreEqual(Enumerable.Range(0, count).Select(i => "Item " + i).ToArray(),
            fixture.Prepared.Documents.Select(item => item.Value.GetProperty("title").GetString()).ToArray());
        Assert.IsTrue(fixture.Prepared.Documents.All(item => !item.Value.TryGetProperty("description", out _)));
    }

    [TestMethod]
    public async Task RecordLimitRefusesTheBatchBeforePreparingPublication()
    {
        var fixture = new RssPublication(recordLimit: 1);
        var original = Feed(2);

        var reply = await fixture.IngestAsync(original, await AdaptAsync(original));

        Assert.IsNull(reply.Data);
        Assert.IsNotNull(reply.Error);
        Assert.AreEqual("structured_ingestion_records_limit", reply.Error.Code);
        Assert.AreEqual(AscProviderFailureKind.Rejected, reply.Error.ProviderFailure);
        Assert.Contains("DataSpace mapping: received 2", reply.Error.Message);
        Assert.Contains("limit is 1", reply.Error.Message);
        Assert.IsNull(fixture.Prepared);
    }

    [TestMethod]
    public async Task LogicalByteLimitAppliesBeforeUnmappedFieldsAreDiscarded()
    {
        var original = Feed(2, description: new string('é', 40_000));
        var error = await Assert.ThrowsExactlyAsync<DataSpaceException>(() =>
            AdaptAsync(original, new() { MaximumLogicalBytes = 100_000 }));

        Assert.AreEqual("structured_ingestion_logical_limit", error.Code);
    }

    [TestMethod]
    public async Task InvalidRssDateStopsAdaptation()
    {
        var original = Feed(1, date: "fixture-invalid-date");
        var error = await Assert.ThrowsExactlyAsync<TransformationFunctionException>(() => AdaptAsync(original));

        Assert.AreEqual("xml_date_invalid", error.Code);
    }

    [TestMethod]
    public async Task InvalidLogicalValueReportsItsSchemaPathWithoutPreparingPublication()
    {
        var fixture = new RssPublication(recordLimit: 2);
        var original = Feed(1);
        var logical = JsonNode.Parse((await AdaptAsync(original)).GetRawText())!.AsObject();
        logical["items"]![0]!["publishedAt"] = "fixture-invalid-date";

        var reply = await fixture.IngestAsync(original, JsonSerializer.SerializeToElement(logical));

        Assert.IsNull(reply.Data);
        Assert.IsNotNull(reply.Error);
        Assert.AreEqual("schema_validation", reply.Error.Code);
        Assert.AreEqual(new AscSchemaViolation("/items/0/publishedAt", "format"), reply.Error.SchemaViolation);
        Assert.DoesNotContain("fixture-invalid-date", reply.Error.Message);
        Assert.IsNull(fixture.Prepared);
    }

    private static byte[] Feed(int count, string description = "Discard this field", string date = "Tue, 17 Nov 2026 11:30:00 +0100")
    {
        var items = string.Concat(Enumerable.Range(0, count).Select(index =>
            $"""<item><title>Item {index}</title><description>{description}</description><pubDate>{date}</pubDate></item>"""));
        return Encoding.UTF8.GetBytes($"""
            <rss version="2.0"><channel><title>Synthetic feed</title><link>https://example.test/</link>
            <description>Fixture description</description>{items}</channel></rss>
            """);
    }

    private static async Task<JsonElement> AdaptAsync(byte[] original, AscStructuredIngestionLimits? limits = null)
    {
        limits ??= new();
        using var stream = new MemoryStream(original);
        var bytes = await StructuredIngestionInput.ReadAsync(stream, 4096, limits.MaximumInputBytes, default);
        var rules = Profile("03-rss-2-0-mapping.yaml").GetProperty("rules");
        return await StructuredIngestionInput.ToLogicalAsync(MediaType, bytes, limits,
            (value, ct) => new XmlToJsonFunction().ExecuteAsync(JsonSerializer.SerializeToElement(new { value, rules }), ct).AsTask(), default);
    }

    private static JsonElement Profile(string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "RssProfiles", name)));
        return document.RootElement.GetProperty("definition").GetProperty("content").Clone();
    }

    private sealed class RssPublication
    {
        private readonly AscDocumentServer server;
        private readonly AscDocumentContext context;
        private readonly RecordingProvider provider;

        public RssPublication(int recordLimit)
        {
            var source = Definition("json-schema", BuiltinJsonSchemaFormatHandler.Draft202012, Profile("02-rss-2-0-json.yaml"));
            var conversion = JsonSchemaConverter.Convert(source.Content, new("/items", [new("title")]),
                new(source.Dialect, EntityType: "Entry", EntitySet: "Entries"));
            Assert.IsNotNull(conversion.Csdl, JsonSerializer.Serialize(conversion.Diagnostics));
            Assert.IsNotNull(conversion.Mapping);
            var model = Definition(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, conversion.Csdl.Value);
            var mapping = Definition("structural-selection", "1", JsonSerializer.SerializeToElement(conversion.Mapping, JsonSerializerOptions.Web));
            var target = new AscDataSpaceTarget("rss-space", "rss-entries", "adoption", model.Digest);
            var adaptation = Definition("xml-json-transformation", "1", Profile("03-rss-2-0-mapping.yaml"));
            var binding = new AscModelBinding(target, "Entries", model, source, mapping, CsdlDocumentModel.Ingestion, adaptation);
            var policy = new AscDocumentPolicy(target.EntitySetId, Get: false, Query: false, Publish: true, QueryProfiles: []);
            context = new(new("rss-store", "binding", "revision"), new(target.EntitySetId) { Target = target },
                "fixture-subject", "grant", policy);
            var limits = new AscStructuredIngestionLimits { MaximumRecordsPerPublication = recordLimit };
            provider = new RecordingProvider(binding, limits);
            server = new((_, _, _, _) => ValueTask.FromResult(
                new AscDocumentBinding(context.Store, policy, provider, (_, _) => ValueTask.FromResult(context)) { ModelBinding = binding }),
                new FixedClock(), ingestionLimits: limits);
            AdaptationDigest = adaptation.Digest;
        }

        private string AdaptationDigest { get; }
        public AscDocumentPrepare? Prepared => provider.Prepared;

        public async Task<AscDocumentReply<AscIngestionReceipt>> IngestAsync(byte[] original, JsonElement logical)
        {
            const string publicationId = "rss-publication";
            var input = new AscStructuredIngest("ingest-rss", Now.AddMinutes(1), publicationId, logical,
                new(MediaType, AscValidation.Digest(original), AdaptationDigest));
            var invocation = new AscDocumentInvocation<AscStructuredIngest>(context.Store, context.Selection, input);
            var arguments = JsonSerializer.SerializeToElement(invocation, AscContract.JsonOptions)
                .Deserialize<Dictionary<string, JsonElement>>(AscContract.JsonOptions)!;
            await using var mcp = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new());
            var request = new RequestContext<CallToolRequestParams>(mcp, new JsonRpcRequest { Method = "tools/call" },
                new() { Name = "ascdoc_ingest", Arguments = arguments });
            var reply = await server.CallToolAsync(request, default);
            Assert.IsNotNull(reply.StructuredContent);
            return AscValidation.Parse<AscDocumentReply<AscIngestionReceipt>>(reply.StructuredContent.Value);
        }

        private static AscModelDefinition Definition(string format, string dialect, JsonElement value) =>
            new(format, dialect, "1", AscStructuredEvidence.Digest(value), value);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingProvider(AscModelBinding binding, AscStructuredIngestionLimits limits)
        : IAscDocumentProvider, IAscStructuredMaterializer, IAscDocumentPublisher
    {
        private readonly CsdlDocumentModel model = new(binding, limits);
        public AscDocumentPrepare? Prepared { get; private set; }
        public string ProviderId => "rss-fixture";
        public string ProviderVersion => "1";
        public JsonElement DocumentSchema => binding.Model.Content;
        public JsonElement ConfigurationSchema => JsonSerializer.SerializeToElement(new { });
        public IReadOnlyList<AscQueryProfileDescriptor> QueryProfiles => [];
        public IReadOnlyList<AscStructuredCapability> StructuredCapabilities =>
            [new(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, CsdlDocumentModel.Ingestion, new("odata", "1", "json"), [])];

        public ValueTask<AscStructuredCheck> CheckModelAsync(AscDocumentContext context, CancellationToken ct) =>
            ValueTask.FromResult(new AscStructuredCheck(binding.Model.Digest, true, []));

        public ValueTask<IReadOnlyList<AscDocumentInput>> MaterializeAsync(AscDocumentContext context, AscStructuredIngest input, CancellationToken ct) =>
            ValueTask.FromResult(model.Materialize(context, input, ct));

        public ValueTask<AscDocumentPublication> PrepareAsync(AscDocumentContext context, AscDocumentPrepare request, CancellationToken ct)
        {
            Prepared = request;
            return ValueTask.FromResult(new AscDocumentPublication(request.PublicationId, request.IngestionDigest!,
                request.Documents.Count, binding.Model.Digest));
        }

        public ValueTask<AscDocument> GetAsync(AscDocumentContext context, AscDocumentGet request, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<AscDocument> PutAsync(AscDocumentContext context, AscDocumentPut request, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<AscDocumentDeleted> DeleteAsync(AscDocumentContext context, AscDocumentDelete request, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<AscDocumentProviderPage> QueryAsync(AscDocumentContext context, AscDocumentQuery request, string? position, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<AscDocumentPublication> SealAsync(AscDocumentContext context, AscDocumentPublicationRequest request, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<AscDocumentPublication> InspectAsync(AscDocumentContext context, AscDocumentPublicationRequest request, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask RetireAsync(AscDocumentContext context, AscDocumentPublicationRequest request, CancellationToken ct) => throw new NotSupportedException();
    }
}
