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
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class RssStructuredIngestionTests
{
    private const string MediaType = "application/rss+xml";
    private const string PublicationId = "rss-publication";
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    public async Task SelectedFeedItemsReachPublicationWithExactEvidence(int count)
    {
        var fixture = new RssPublication(recordLimit: 2);
        fixture.AcceptPreparation();
        var original = Feed(count);
        var logical = await AdaptAsync(original);

        var first = await fixture.IngestAsync(original, logical);
        var prepared = fixture.Prepared;
        var replay = await fixture.IngestAsync(original, logical);

        Assert.IsNull(first.Error);
        Assert.IsNull(replay.Error);
        Assert.IsNotNull(first.Data);
        Assert.IsNotNull(replay.Data);
        Assert.AreEqual(PublicationId, first.Data.Publication.Id);
        Assert.AreEqual(count, first.Data.Publication.Count);
        Assert.AreEqual(first.Data.Publication, replay.Data.Publication);
        CollectionAssert.AreEqual(first.Data.Members.ToArray(), replay.Data.Members.ToArray());
        Assert.AreEqual(AscValidation.Digest(original), first.Data.Input.Digest);
        Assert.AreEqual(AscStructuredEvidence.Digest(logical), first.Data.LogicalDigest);
        Assert.IsNotNull(prepared);
        CollectionAssert.AreEqual(Enumerable.Range(0, count).Select(i => "Item " + i).ToArray(),
            prepared.Documents.Select(item => item.Value.GetProperty("title").GetString()).ToArray());
        Assert.IsTrue(prepared.Documents.All(item => !item.Value.TryGetProperty("description", out _)));
    }

    [TestMethod]
    public async Task ChunkedXmlAndEquivalentJsonHaveDistinctInputEvidenceAndIdenticalSelectedRecords()
    {
        var original = Feed(2, description: "é");
        var logical = await AdaptAsync(original);
        var chunked = await AdaptAsync(original, chunkBytes: 1);
        Assert.IsTrue(JsonElement.DeepEquals(logical, chunked));

        var xml = new RssPublication(recordLimit: 2);
        xml.AcceptPreparation();
        var fromXml = await xml.IngestAsync(original, chunked);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(logical);
        var data = await StructuredIngestionInput.ToLogicalAsync("application/json", bytes, new(), null, default);
        var json = new RssPublication(recordLimit: 2, nativeXml: false);
        json.AcceptPreparation();
        var fromJson = await json.IngestAsync(bytes, data);

        Assert.IsNotNull(fromXml.Data, fromXml.Error?.Code);
        Assert.IsNotNull(fromJson.Data, fromJson.Error?.Code);
        Assert.AreEqual(AscValidation.Digest(original), fromXml.Data.Input.Digest);
        Assert.AreEqual(AscValidation.Digest(bytes), fromJson.Data.Input.Digest);
        Assert.IsNotNull(fromXml.Data.Input.AdaptationDigest);
        Assert.IsNull(fromJson.Data.Input.AdaptationDigest);
        Assert.AreNotEqual(fromXml.Data.Publication.Digest, fromJson.Data.Publication.Digest);
        Assert.AreEqual(fromXml.Data.LogicalDigest, fromJson.Data.LogicalDigest);
        Assert.AreEqual(fromXml.Data.MappingDigest, fromJson.Data.MappingDigest);
        Assert.HasCount(2, fromXml.Data.Members);
        CollectionAssert.AreEqual(fromXml.Data.Members.ToArray(), fromJson.Data.Members.ToArray());
    }

    [TestMethod]
    public async Task MissingOrDifferentAdaptationEvidenceCannotPrepareTheLogicalBatch()
    {
        var fixture = new RssPublication(recordLimit: 2);
        var original = Feed(2);
        var logical = await AdaptAsync(original);
        var missing = new AscInputEvidence(MediaType, AscValidation.Digest(original));
        var different = missing with { AdaptationDigest = AscValidation.Digest("another declaration"u8) };

        foreach (var evidence in new[] { missing, different })
        {
            var reply = await fixture.IngestAsync(original, logical, evidence);
            Assert.IsNull(reply.Data);
            Assert.AreEqual("invalid_input", reply.Error?.Code);
        }
        fixture.VerifyNoPublicationPrepared();
    }

    [TestMethod]
    public async Task RecordLimitRefusesTheBatchBeforePreparingPublication()
    {
        var fixture = new RssPublication(recordLimit: 1);
        var original = Feed(2);

        var logical = await AdaptAsync(original);

        var reply = await fixture.IngestAsync(original, logical);

        Assert.IsNull(reply.Data);
        Assert.IsNotNull(reply.Error);
        Assert.AreEqual("structured_ingestion_records_limit", reply.Error.Code);
        Assert.AreEqual(AscProviderFailureKind.Rejected, reply.Error.ProviderFailure);
        Assert.Contains("ASC structured ingestion: received 2", reply.Error.Message);
        Assert.Contains("limit is 1", reply.Error.Message);
        fixture.VerifyNoPublicationPrepared();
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
        fixture.VerifyNoPublicationPrepared();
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

    private static async Task<JsonElement> AdaptAsync(byte[] original, AscStructuredIngestionLimits? limits = null, int chunkBytes = 4096)
    {
        limits ??= new();
        using var stream = new MemoryStream(original);
        var bytes = await StructuredIngestionInput.ReadAsync(stream, chunkBytes, limits.MaximumInputBytes, default);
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
        private readonly Mock<IAscDocumentPublisher> publisher;

        public RssPublication(int recordLimit, bool nativeXml = true)
        {
            var source = Definition("json-schema", BuiltinJsonSchemaFormatHandler.Draft202012, Profile("02-rss-2-0-json.yaml"));
            var conversion = JsonSchemaConverter.Convert(source.Content, new("/items", [new("title")]),
                new(source.Dialect, EntityType: "Entry", EntitySet: "Entries"));
            Assert.IsNotNull(conversion.Csdl, JsonSerializer.Serialize(conversion.Diagnostics));
            Assert.IsNotNull(conversion.Mapping);
            var model = Definition(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, conversion.Csdl.Value);
            var mapping = Definition("structural-selection", "1", JsonSerializer.SerializeToElement(conversion.Mapping, JsonSerializerOptions.Web));
            var target = new AscDataSpaceTarget("rss-space", "rss-entries", "adoption", model.Digest);
            var adaptation = nativeXml ? Definition("xml-json-transformation", "1", Profile("03-rss-2-0-mapping.yaml")) : null;
            var binding = new AscModelBinding(target, "Entries", model, source, mapping, CsdlDocumentModel.Ingestion, adaptation);
            var policy = new AscDocumentPolicy(target.EntitySetId, Get: false, Query: false, Publish: true, QueryProfiles: []);
            context = new(new("rss-store", "binding", "revision"), new(target.EntitySetId) { Target = target },
                "fixture-subject", "grant", policy);
            var limits = new AscStructuredIngestionLimits { MaximumRecordsPerPublication = recordLimit };
            var documentModel = new CsdlDocumentModel(binding, limits);
            var provider = new Mock<IAscDocumentProvider>(MockBehavior.Loose);
            var materializer = provider.As<IAscStructuredMaterializer>();
            materializer.SetupGet(service => service.StructuredCapabilities).Returns(
                [new(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, CsdlDocumentModel.Ingestion, new("odata", "1", "json"), [])]);
            materializer.Setup(service => service.CheckModelAsync(It.Is<AscDocumentContext>(candidate => MatchesTarget(candidate)),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AscStructuredCheck(binding.Model.Digest, true, []));
            materializer.Setup(service => service.MaterializeAsync(It.Is<AscDocumentContext>(candidate => MatchesTarget(candidate)),
                    It.Is<AscStructuredIngest>(request => request.PublicationId == PublicationId), It.IsAny<CancellationToken>()))
                .Returns((AscDocumentContext requestContext, AscStructuredIngest request, CancellationToken token) =>
                    ValueTask.FromResult(documentModel.Materialize(requestContext, request, token)));

            publisher = provider.As<IAscDocumentPublisher>();
            server = new((_, _, _, _) => ValueTask.FromResult(
                new AscDocumentBinding(context.Store, policy, provider.Object, (_, _) => ValueTask.FromResult(context)) { ModelBinding = binding }),
                new FixedClock(), ingestionLimits: limits);
            AdaptationDigest = adaptation?.Digest;
        }

        private string? AdaptationDigest { get; }
        public AscDocumentPrepare? Prepared { get; private set; }

        public void AcceptPreparation() =>
            publisher.Setup(service => service.PrepareAsync(It.Is<AscDocumentContext>(candidate => MatchesTarget(candidate)),
                    It.Is<AscDocumentPrepare>(request => request.PublicationId == PublicationId), It.IsAny<CancellationToken>()))
                .Callback<AscDocumentContext, AscDocumentPrepare, CancellationToken>((_, request, _) =>
                    Prepared = request with { Documents = request.Documents.ToArray() })
                .ReturnsAsync((AscDocumentContext _, AscDocumentPrepare request, CancellationToken _) =>
                    new AscDocumentPublication(request.PublicationId, request.IngestionDigest!,
                        request.Documents.Count, context.Selection.Target!.ModelDigest));

        private bool MatchesTarget(AscDocumentContext candidate) =>
            candidate.Store == context.Store && candidate.Selection == context.Selection;

        public void VerifyNoPublicationPrepared() =>
            publisher.Verify(service => service.PrepareAsync(It.IsAny<AscDocumentContext>(),
                It.IsAny<AscDocumentPrepare>(), It.IsAny<CancellationToken>()), Times.Never);

        public async Task<AscDocumentReply<AscIngestionReceipt>> IngestAsync(byte[] original, JsonElement logical, AscInputEvidence? evidence = null)
        {
            var input = new AscStructuredIngest("ingest-rss", Now.AddMinutes(1), PublicationId, logical,
                evidence ?? new(AdaptationDigest is null ? "application/json" : MediaType, AscValidation.Digest(original), AdaptationDigest));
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
}
