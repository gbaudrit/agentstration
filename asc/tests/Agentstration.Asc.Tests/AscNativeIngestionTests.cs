using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Asc.Server;
using Asc.Samples.LocalStorage;
using Asc.Samples.StructuredDocuments;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Agentstration.Asc.TestFixtures.AscNativeFixture;

namespace Agentstration.Asc.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class AscNativeIngestionTests
{
    private static readonly AscModelBinding Model = StructuredSampleAccess.ModelBinding;
    private static readonly AscStoreRef Store = StructuredSampleAccess.Store;
    private static readonly AscDocumentSelection Selection = new(Model.Target.EntitySetId) { Target = Model.Target };
    private readonly Clock clock = new();
    private readonly StructuredSampleAccess access = new();
    private readonly List<AscNativeAdapter> adapters = [Adapter(), AscNativeAdapter.Json];
    private DateTimeOffset Deadline => clock.GetUtcNow().AddMinutes(2);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private AscDocumentServer Server(bool enable = true, AscStructuredIngestionLimits? limits = null, AscNativeUploads? uploads = null,
        AscMcpServer? content = null)
    {
        var provider = new MemoryDocumentProvider(StructuredSampleAccess.Schema, clock);
        return new((_, store, selection, _) => ValueTask.FromResult(new AscDocumentBinding(Store, access.Policy, provider, (_, _) =>
        {
            AscValidation.Require(access.Enabled, "forbidden", "Access revoked.");
            return ValueTask.FromResult(new AscDocumentContext(store, selection, "subject", access.Revision, access.Policy));
        })
        { ModelBinding = Model, NativeInputs = enable ? adapters : null, RetainedInputs = content }), clock, ingestionLimits: limits)
        { EnableNativeIngestion = enable, Uploads = uploads };
    }

    private static Task<AscDocumentClient> ConnectAsync(McpClient peer, AscDocumentPublication? publication = null) =>
        AscDocumentClient.ConnectAsync(peer, "ascdoc", Store, Selection with
        { Publication = publication?.Id, PublicationDigest = publication?.Digest });

    private static async Task RefusedAsync(string expected, Func<Task> action)
    {
        var error = await Assert.ThrowsExactlyAsync<AscException>(action);
        Assert.AreEqual(expected, error.Code, error.Message);
        Assert.IsTrue(error.Message.Length <= 1024);
        Assert.DoesNotContain("private-value", error.Message);
    }

    [TestMethod]
    public Task InlineXmlAndJsonUseTheSameMappingWithExactPinsAndReplay() => WithPeerAsync(Server(), async peer =>
    {
        var client = await ConnectAsync(peer);
        var profiles = (await client.DescribeInputsAsync("profiles")).Profiles;
        var xml = profiles.Single(p => p.MediaType == Media);
        Assert.AreEqual("xml.to_json/1.0.0", xml.Adaptation!.EngineRevision);
        Assert.AreEqual("1", xml.Adaptation.Version);
        var request = Request(xml, "one", Deadline);
        var first = await client.IngestNativeAsync(request);
        var receipt = first.Receipt;
        Assert.AreEqual(xml, first.Profile);
        Assert.AreEqual(xml.Adaptation.Digest, receipt.Input.AdaptationDigest);
        Assert.AreEqual(request.Sha256, receipt.Input.Digest);
        Assert.AreEqual(Model.Source!.Digest, receipt.SourceDigest);
        Assert.AreEqual(Model.Mapping!.Digest, receipt.MappingDigest);
        Assert.AreEqual(AscStructuredEvidence.Digest(JsonElement.Parse(LogicalJson)), receipt.LogicalDigest);
        var equivalent = await client.IngestNativeAsync(Request(profiles.Single(p => p.Adaptation is null), "two", Deadline, LogicalJson));
        Assert.AreEqual(receipt.LogicalDigest, equivalent.Receipt.LogicalDigest);
        Assert.AreNotEqual(receipt.Input.Digest, equivalent.Receipt.Input.Digest);
        CollectionAssert.AreEqual(receipt.Members.Select(m => m.ContentDigest).ToArray(),
            equivalent.Receipt.Members.Select(m => m.ContentDigest).ToArray());

        var publication = receipt.Publication;
        var retained = await ConnectAsync(peer, publication);
        var proof = new AscDocumentPublicationRequest("seal", publication.Id, publication.Digest);
        await RefusedAsync("version_unavailable", () => retained.InspectAsync(proof));
        await retained.SealAsync(proof);
        var row = await retained.GetAsync(new("read", receipt.Members[0].RecordId));
        Assert.AreEqual("Aé", row.Value.GetProperty("title").GetString());

        adapters.Insert(0, Adapter("2"));
        var replay = await client.IngestNativeAsync(request);
        Assert.AreEqual(first.Profile, replay.Profile);
        Assert.AreEqual(publication, replay.Receipt.Publication);
        CollectionAssert.AreEqual(receipt.Members.ToArray(), replay.Receipt.Members.ToArray());
        await RefusedAsync("idempotency_conflict", () => client.IngestNativeAsync(Request(xml, "one", Deadline, Empty)));
        var empty = (await client.IngestNativeAsync(Request(xml, "empty", Deadline, Empty))).Receipt;
        Assert.AreEqual(0, empty.Publication.Count);
        await (await ConnectAsync(peer, empty.Publication)).SealAsync(new("seal-empty", "empty", empty.Publication.Digest));
    });

    [TestMethod]
    public Task InvalidOriginalOrUnnegotiatedCombinationFailsBeforePreparation() => WithPeerAsync(Server(), async peer =>
    {
        var client = await ConnectAsync(peer);
        var profiles = (await client.DescribeInputsAsync("profiles")).Profiles;
        var xml = profiles.Single(p => p.MediaType == Media);
        var original = Request(xml, "one", Deadline);
        await RefusedAsync("unsupported_capability", () => client.IngestAsync(new("forged", Deadline, "one",
            JsonElement.Parse(LogicalJson), new(Media, original.Sha256))));
        foreach (var profile in new[]
        {
            xml with { Adaptation = null }, xml with { MediaType = "text/csv" }, xml with { Encoding = "utf-16" },
            xml with { MappingDigest = xml.SourceDigest }, xml with { Mode = "upsert" },
            xml with { Adaptation = xml.Adaptation! with { EngineRevision = "other" } },
            xml with { Adaptation = xml.Adaptation! with { Digest = xml.SourceDigest } }
        })
            await RefusedAsync("unsupported_capability", () => client.IngestNativeAsync(original with { Profile = profile }));
        await RefusedAsync("integrity_mismatch", () => client.IngestNativeAsync(original with { Sha256 = xml.SourceDigest }));
        await RefusedAsync("integrity_mismatch", () => client.IngestNativeAsync(original with { Length = original.Length - 1 }));
        foreach (var invalid in new[] { "<private-value>", "<rss><private-value/></rss>", "<!DOCTYPE rss>" + RssXml })
            await RefusedAsync("invalid_input", () => client.IngestNativeAsync(Request(xml, "one", Deadline, invalid)));
        await RefusedAsync("unsupported_encoding", () => client.IngestNativeAsync(Request(xml, "one", Deadline,
            """<?xml version="1.0" encoding="utf-16"?>""" + RssXml)));
        var json = profiles.Single(p => p.Adaptation is null);
        await RefusedAsync("invalid_input", () => client.IngestNativeAsync(Request(json, "one", Deadline,
            """{"items":[{"title":"private-value"},{"title":null}]}""")));
        Assert.AreEqual(2, (await client.IngestNativeAsync(original)).Receipt.Publication.Count);
    });

    [TestMethod]
    public Task NativeMappingsAreOptionalOnExistingDocumentHosts() => WithPeerAsync(Server(false), async peer =>
    {
        var client = await ConnectAsync(peer);
        Assert.IsTrue((await client.CheckModelAsync("check")).Accepted);
        await RefusedAsync("unsupported_capability", () => client.DescribeInputsAsync("inputs"));
        var legacy = await client.IngestAsync(new("logical", Deadline, "legacy", JsonElement.Parse(LogicalJson),
            new("application/json", AscValidation.Digest(System.Text.Encoding.UTF8.GetBytes(LogicalJson)))));
        Assert.AreEqual(2, legacy.Publication.Count);
    });

    [TestMethod]
    public async Task PrivateChunksPinAuthorityOffsetsAndDigestAndRejectLateWrites()
    {
        await using var uploads = new AscNativeUploads(clock, maximumChunkBytes: 64);
        adapters[0] = adapters[0] with { Modes = ["inline", "progressive"] };
        await WithPeerAsync(Server(uploads: uploads), async peer =>
        {
            var client = await ConnectAsync(peer);
            var description = await client.DescribeInputsAsync("inputs");
            Assert.AreEqual(64, description.MaximumChunkBytes);
            var inline = description.Profiles.Single(p => p.Adaptation is not null && p.Mode == "inline");
            var progressive = description.Profiles.Single(p => p.Mode == "progressive");
            Assert.AreEqual(inline.Adaptation, progressive.Adaptation);
            var expected = await client.IngestNativeAsync(Request(inline, "inline", Deadline));
            var header = Request(progressive, "upload", Deadline) with { ContentBase64 = null };
            var bytes = System.Text.Encoding.UTF8.GetBytes(RssXml);
            var split = Array.IndexOf(bytes, (byte)0xA9);
            var first = new AscNativeChunk("c0", header, 0, 0, false, Convert.ToBase64String(bytes.AsSpan(0, split)));
            var opened = await client.StageInputAsync(first);
            Assert.AreEqual(opened, await client.StageInputAsync(first));
            await RefusedAsync("idempotency_conflict", () => client.StageInputAsync(first with { ContentBase64 = "YQ==" }));
            var complete = header with { SessionRef = opened.SessionRef };
            await RefusedAsync("sequence_conflict", () => client.IngestNativeAsync(complete));
            var last = new AscNativeChunk("c1", header, 1, split, true, Convert.ToBase64String(bytes.AsSpan(split)), opened.SessionRef);
            await RefusedAsync("sequence_conflict", () => client.StageInputAsync(last with { Offset = split - 1 }));
            await RefusedAsync("sequence_conflict", () => client.StageInputAsync(last with { Sequence = 2 }));
            access.Revision = "changed";
            await RefusedAsync("invalid_reference", () => client.StageInputAsync(last));
            access.Revision = "initial";
            access.Enabled = false;
            await RefusedAsync("forbidden", () => client.StageInputAsync(last));
            access.Enabled = true;
            var ended = await client.StageInputAsync(last);
            Assert.AreEqual(ended, await client.StageInputAsync(last));
            await RefusedAsync("sequence_conflict", () => client.StageInputAsync(last with { Sequence = 2 }));
            var actual = await client.IngestNativeAsync(complete);
            Assert.AreEqual(expected.Receipt.Input, actual.Receipt.Input);
            Assert.AreEqual(expected.Receipt.LogicalDigest, actual.Receipt.LogicalDigest);
            CollectionAssert.AreEqual(expected.Receipt.Members.Select(m => m.ContentDigest).ToArray(),
                actual.Receipt.Members.Select(m => m.ContentDigest).ToArray());
            Assert.AreEqual(actual.Receipt.Publication, (await client.IngestNativeAsync(complete)).Receipt.Publication);
        });
    }

    [TestMethod]
    [DataRow(Empty, null)]
    [DataRow("<rss><channel><item><title>A</title></item></channel></rss>", "A")]
    public async Task InterruptedExpiredAndCorruptUploadsCannotPrepareAndCleanupPreservesSealedData(string xml, string? expectedTitle)
    {
        await using var uploads = new AscNativeUploads(clock, maximumChunkBytes: 64, limits: new(MaximumSessions: 1));
        adapters[0] = adapters[0] with { Modes = ["progressive"] };
        await WithPeerAsync(Server(uploads: uploads), async peer =>
        {
            var client = await ConnectAsync(peer);
            var profile = (await client.DescribeInputsAsync("inputs")).Profiles.Single(p => p.Mode == "progressive");
            var header = Request(profile, "abandoned", Deadline, xml) with { ContentBase64 = null };
            var bytes = System.Text.Encoding.UTF8.GetBytes(xml);
            var first = new AscNativeChunk("first", header, 0, 0, false, Convert.ToBase64String(bytes.AsSpan(0, 3)));
            var opened = await client.StageInputAsync(first);
            var aborted = await client.AbortInputAsync(new("abort", header, opened.SessionRef));
            Assert.AreEqual("aborted", aborted.State);
            var last = new AscNativeChunk("last", header, 1, 3, true, Convert.ToBase64String(bytes.AsSpan(3)), opened.SessionRef);
            await RefusedAsync("sequence_conflict", () => client.StageInputAsync(last));
            await RefusedAsync("sequence_conflict", () => client.IngestNativeAsync(header with { SessionRef = opened.SessionRef }));
            var bad = first with
            {
                RequestId = "bad",
                Final = true,
                ContentBase64 = Convert.ToBase64String(bytes),
                Input = header with { Sha256 = Model.Source!.Digest }
            };
            await RefusedAsync("integrity_mismatch", () => client.StageInputAsync(bad));

            var completed = await client.StageInputAsync(bad with { RequestId = "good", Input = header });
            var receipt = (await client.IngestNativeAsync(header with { SessionRef = completed.SessionRef })).Receipt;
            var prepared = receipt.Publication;
            var retained = await ConnectAsync(peer, prepared);
            var proof = new AscDocumentPublicationRequest("seal", prepared.Id, prepared.Digest);
            await retained.SealAsync(proof);

            var interrupted = await client.StageInputAsync(first with { RequestId = "interrupted" });
            await RefusedAsync("capacity_exceeded", () => client.StageInputAsync(first with { RequestId = "another" }));
            clock.Now = header.NotAfter;
            await RefusedAsync("request_expired", () => client.StageInputAsync(last with { SessionRef = interrupted.SessionRef }));
            var fresh = first with { RequestId = "another", Input = header with { NotAfter = Deadline, PublicationId = "fresh" } };
            await client.StageInputAsync(fresh);
            await RefusedAsync("invalid_reference", () => client.StageInputAsync(last with
            { SessionRef = interrupted.SessionRef, Input = fresh.Input }));
            Assert.AreEqual(prepared, await retained.InspectAsync(proof));
            if (expectedTitle is null)
                Assert.IsEmpty(receipt.Members);
            else
            {
                var member = await retained.GetAsync(new("after-cleanup", receipt.Members.Single().RecordId));
                Assert.AreEqual(expectedTitle, member.Value.GetProperty("title").GetString());
            }
        });
    }

    [TestMethod]
    public async Task RetainedReadsRequireALiveSubjectBoundGrantAndAnExactVersion()
    {
        var grant = new AscAccessContext(ContentStore, "subject", "lease", ContentPolicy);
        var binding = new AscStoreBinding(ContentStore, ContentPolicy, new MemoryObjectProvider(), (_, _) => ValueTask.FromResult(grant));
        await using var content = new AscMcpServer([binding], clock);
        adapters[0] = adapters[0] with { Modes = ["inline", "retained"] };
        await WithPeerAsync(Server(content: content), async peer =>
        {
            var client = await ConnectAsync(peer);
            var profiles = (await client.DescribeInputsAsync("inputs")).Profiles;
            var profile = profiles.Single(p => p.Mode == "retained");
            var source = await SeedAsync(peer, Deadline);
            var request = Request(profile, "reference", Deadline) with { ContentBase64 = null, Retained = source };
            foreach (var invalid in new[]
            {
                source with { Reference = "https://example.invalid/private-value" },
                source with { Version = "2" }, source with { Key = "sources/foreign.xml" }
            })
                await RefusedAsync("invalid_reference", () => client.IngestNativeAsync(request with { Retained = invalid }));
            await RefusedAsync("forbidden", () => client.IngestNativeAsync(request with
            { Retained = source with { Store = ContentStore with { StoreId = "foreign" } } }));
            await RefusedAsync("integrity_mismatch", () => client.IngestNativeAsync(request with { Sha256 = Model.Source!.Digest }));
            await RefusedAsync("invalid_input", () => client.IngestNativeAsync(request with { ContentBase64 = "YQ==" }));
            grant = grant with { Subject = "foreign" };
            await RefusedAsync("forbidden", () => client.IngestNativeAsync(request));
            grant = grant with { Subject = "subject", Policy = ContentPolicy with { CanRead = false } };
            await RefusedAsync("forbidden", () => client.IngestNativeAsync(request));
            grant = grant with { Policy = ContentPolicy, AuthorizationRevision = "new-lease" };
            await RefusedAsync("invalid_reference", () => client.IngestNativeAsync(request));
            grant = grant with { AuthorizationRevision = "lease" };
            var accepted = await client.IngestNativeAsync(request);
            Assert.AreEqual(source.IdentityDigest(), accepted.RetainedDigest);
            var inline = profiles.Single(p => p.Mode == "inline" && p.Adaptation is not null);
            var expected = await client.IngestNativeAsync(Request(inline, "inline", Deadline));
            Assert.AreEqual(expected.Receipt.Input, accepted.Receipt.Input);
            Assert.AreEqual(expected.Receipt.LogicalDigest, accepted.Receipt.LogicalDigest);
            CollectionAssert.AreEqual(expected.Receipt.Members.Select(m => m.ContentDigest).ToArray(),
                accepted.Receipt.Members.Select(m => m.ContentDigest).ToArray());
            Assert.AreEqual(accepted.Receipt.Publication, (await client.IngestNativeAsync(request)).Receipt.Publication);
            clock.Now = clock.Now.AddMinutes(16);
            await RefusedAsync("invalid_reference", () => client.IngestNativeAsync(request with { NotAfter = Deadline }));
        }, content);
    }

    [TestMethod]
    public async Task OriginalChunkStagingAndConversionLimitsApplyBeforePreparation()
    {
        await using var uploads = new AscNativeUploads(clock, maximumChunkBytes: 16,
            limits: new(MaximumSessions: 1, MaximumReplayBytes: 48));
        adapters[0] = AscNativeAdapter.Xml(Media, "feed", "1", Schema, Rules, new(MaximumArrayItems: 1))
            with
        { Modes = ["inline", "progressive"] };
        await WithPeerAsync(Server(limits: new() { MaximumInputBytes = 100 }, uploads: uploads), async peer =>
        {
            var client = await ConnectAsync(peer);
            var description = await client.DescribeInputsAsync("inputs");
            Assert.AreEqual(100, description.MaximumInputBytes);
            var inline = description.Profiles.Single(p => p.Mode == "inline" && p.Adaptation is not null);
            var progressive = description.Profiles.Single(p => p.Mode == "progressive");
            await RefusedAsync("limit_exceeded", () => client.IngestNativeAsync(Request(inline, "bounded", Deadline, new string('x', 101))));
            await RefusedAsync("limit_exceeded", () => client.IngestNativeAsync(Request(inline, "bounded", Deadline)));
            var header = Request(progressive, "bounded", Deadline, Empty) with { ContentBase64 = null };
            var first = new AscNativeChunk("initial", header, 0, 0, false, "PHJzcw==");
            await RefusedAsync("limit_exceeded", () => client.StageInputAsync(first with { ContentBase64 = Convert.ToBase64String(new byte[17]) }));
            await RefusedAsync("capacity_exceeded", () => client.StageInputAsync(first with { Input = header with { Length = 49 } }));
            await RefusedAsync("sequence_conflict", () => client.StageInputAsync(first with { Offset = 1 }));
            var started = await client.StageInputAsync(first);
            Assert.AreEqual(4L, started.WrittenBytes);
            Assert.AreEqual(0, (await client.IngestNativeAsync(Request(inline, "bounded", Deadline, Empty))).Receipt.Publication.Count);
        });
    }

    [TestMethod]
    public async Task CancelledNativeAdmissionDoesNotReserveAPublication()
    {
        var server = Server();
        await WithPeerAsync(server, async peer =>
        {
            var client = await ConnectAsync(peer);
            var profile = (await client.DescribeInputsAsync("inputs")).Profiles.Single(p => p.MediaType == Media);
            var input = Request(profile, "cancelled", Deadline);
            using var interrupted = new CancellationTokenSource();
            await interrupted.CancelAsync();
            await using var mcp = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new());
            var invocation = JsonSerializer.SerializeToElement(new AscDocumentInvocation<AscNativeIngest>(Store, Selection, input), AscContract.JsonOptions);
            var request = new RequestContext<CallToolRequestParams>(mcp, new JsonRpcRequest { Method = "tools/call" },
                new() { Name = "ascdoc_ingest_native", Arguments = invocation.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) });
            var cancelled = await server.CallToolAsync(request, interrupted.Token);
            Assert.AreEqual("cancelled", cancelled.StructuredContent!.Value.GetProperty("error").GetProperty("code").GetString());
            var receipt = await client.IngestNativeAsync(Request(profile, "cancelled", Deadline, Empty));
            Assert.AreEqual(0, receipt.Receipt.Publication.Count);
        });
    }

    [TestMethod]
    [DataRow("policy", "forbidden")]
    [DataRow("subject", "forbidden")]
    [DataRow("revision", "invalid_reference")]
    public async Task DynamicRetainedAuthorizationIsResolvedAgainAfterReading(string change, string expected)
    {
        var grant = new AscAccessContext(ContentStore, "subject", "lease", ContentPolicy);
        var original = new AscStoreBinding(ContentStore, ContentPolicy, new MemoryObjectProvider(), (_, _) => ValueTask.FromResult(grant));
        var withdrawn = change switch
        {
            "policy" => original with { Policy = ContentPolicy with { CanRead = false } },
            "subject" => original with { Authorize = (_, _) => ValueTask.FromResult(grant with { Subject = "other" }) },
            _ => original with { Authorize = (_, _) => ValueTask.FromResult(grant with { AuthorizationRevision = "new" }) }
        };
        // The original delegate still grants access. Only resolving the live binding observes revocation.
        var resolutions = 0;
        await using var content = new AscMcpServer((call, _, _) =>
            ValueTask.FromResult(call.Params!.Name == "ascdoc_ingest_native" && ++resolutions > 1 ? withdrawn : original), clock);
        adapters[0] = adapters[0] with { Modes = ["inline", "retained"] };
        await WithPeerAsync(Server(content: content), async peer =>
        {
            var client = await ConnectAsync(peer);
            var profiles = (await client.DescribeInputsAsync("inputs")).Profiles;
            var retained = profiles.Single(p => p.Mode == "retained");
            var request = Request(retained, "revoked", Deadline) with { ContentBase64 = null, Retained = await SeedAsync(peer, Deadline) };
            await RefusedAsync(expected, () => client.IngestNativeAsync(request));
            var inline = profiles.Single(p => p.Mode == "inline" && p.Adaptation is not null);
            // Reusing the exact publication and request identities with different input proves no preparation survived.
            var accepted = await client.IngestNativeAsync(Request(inline, "revoked", Deadline, Empty));
            Assert.AreEqual(0, accepted.Receipt.Publication.Count);
        }, content);
    }

    [TestMethod]
    public async Task TimerRemovesAnInterruptedUploadWithoutAnotherTransfer()
    {
        // Freeze document admission so only the upload clock controls expiry and collection.
        var staging = new CollectionClock { Now = clock.Now };
        await using var uploads = new AscNativeUploads(staging);
        adapters[0] = adapters[0] with { Modes = ["progressive"] };
        await WithPeerAsync(Server(uploads: uploads), async peer =>
        {
            var client = await ConnectAsync(peer);
            var profile = (await client.DescribeInputsAsync("inputs")).Profiles.Single(p => p.Mode == "progressive");
            var header = Request(profile, "abandoned", Deadline, Empty) with { ContentBase64 = null };
            var opened = await client.StageInputAsync(new("first", header, 0, 0, false, "PHJzcw=="));
            var probe = new AscNativeAbort("probe", header, opened.SessionRef);
            staging.Now = Deadline;
            // Abort goes directly to session control, without the opportunistic collection on chunk calls.
            await RefusedAsync("request_expired", () => client.AbortInputAsync(probe));
            staging.FirePeriodicTimer();
            await RefusedAsync("invalid_reference", () => client.AbortInputAsync(probe));
        });
    }

    private sealed class CollectionClock : TimeProvider
    {
        private Action? tick;
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
        public void FirePeriodicTimer() => tick?.Invoke();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period > TimeSpan.Zero)
            {
                var due = Now + dueTime;
                tick = () => { if (Now >= due) callback(state); };
            }
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    [TestMethod]
    public async Task SaturatedReplayReceiptsCannotStrandANewUploadOrItsBuffer()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(Empty);
        await using var uploads = new AscNativeUploads(clock, limits:
            new(MaximumSessions: 1, MaximumReceipts: 2, MaximumReplayBytes: 2 * bytes.Length, ReceiptWindowSeconds: 1));
        adapters[0] = adapters[0] with { Modes = ["progressive"] };
        await WithPeerAsync(Server(uploads: uploads), async peer =>
        {
            var client = await ConnectAsync(peer);
            var profile = (await client.DescribeInputsAsync("inputs")).Profiles.Single(p => p.Mode == "progressive");
            var input = Request(profile, "initial", Deadline, Empty) with { ContentBase64 = null };
            var chunk = new AscNativeChunk("start", input, 0, 0, false, Convert.ToBase64String(bytes.AsSpan(0, 4)));
            var first = await client.StageInputAsync(chunk);
            await client.StageInputAsync(new("last", input, 1, 4, true, Convert.ToBase64String(bytes.AsSpan(4)), first.SessionRef));
            var rejected = chunk with { Input = input with { PublicationId = "rejected" } };
            await RefusedAsync("capacity_exceeded", () => client.StageInputAsync(rejected));
            clock.Now = clock.Now.AddSeconds(2);
            // Only chunk receipts expired. The original upload still occupies its buffer until the immutable deadline.
            var valid = chunk with { Input = input with { PublicationId = "new" } };
            var opened = await client.StageInputAsync(valid);
            Assert.AreEqual(4L, opened.WrittenBytes);
        });
    }

    [TestMethod]
    public async Task FailedFirstChunkReturnsItsSlotAndBufferImmediately()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(Empty);
        await using var uploads = new AscNativeUploads(clock, limits:
            new(MaximumSessions: 1, MaximumReceipts: 1, MaximumReplayBytes: bytes.Length));
        adapters[0] = adapters[0] with { Modes = ["progressive"] };
        await WithPeerAsync(Server(uploads: uploads), async peer =>
        {
            var client = await ConnectAsync(peer);
            var profile = (await client.DescribeInputsAsync("inputs")).Profiles.Single(p => p.Mode == "progressive");
            var header = Request(profile, "first", Deadline, Empty) with { ContentBase64 = null };
            var complete = new AscNativeChunk("only", header, 0, 0, true, Convert.ToBase64String(bytes));
            await RefusedAsync("integrity_mismatch", () => client.StageInputAsync(complete with
            { Input = header with { Sha256 = Model.Source!.Digest } }));
            var accepted = await client.StageInputAsync(complete);
            Assert.IsTrue(accepted.Final);
        });
    }
}
