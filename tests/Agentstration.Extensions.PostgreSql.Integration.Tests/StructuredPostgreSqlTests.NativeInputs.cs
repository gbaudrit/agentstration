using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Asc.Server;
using Asc.Samples.LocalStorage;
using static Agentstration.Asc.TestFixtures.AscNativeFixture;

namespace Agentstration.Extensions.PostgreSql.Tests;

public sealed partial class StructuredPostgreSqlTests
{
    [TestMethod]
    [DataRow("inline")]
    [DataRow("progressive")]
    [DataRow("retained")]
    public async Task NativeMcpInputRecoversThePreparedPublicationAfterLostAcknowledgement(string mode)
    {
        var connection = Connection();
        var binding = Binding();
        var context = Context(binding);
        var clock = TimeProvider.System;
        var deadline = clock.GetUtcNow().AddMinutes(4);
        var objects = new MemoryObjectProvider();
        var adapter = Adapter() with { Modes = ["inline", "progressive", "retained"] };
        AscNativeReceipt? original = null;
        AscNativeIngest? previous = null;
        await RunAsync(recovery: false);
        Assert.IsNotNull(original);
        await RunAsync(recovery: true);

        async Task RunAsync(bool recovery)
        {
            var provider = new PostgreSqlDocumentProvider(connection, binding, clock);
            if (!recovery) await provider.InitializeAsync(default);
            var grant = new AscAccessContext(ContentStore, context.Subject, "content-grant", ContentPolicy);
            await using var content = new AscMcpServer([new(ContentStore, ContentPolicy, objects, (_, _) => ValueTask.FromResult(grant))], clock);
            await using var uploads = new AscNativeUploads(clock, maximumChunkBytes: 64);
            var server = new AscDocumentServer((_, _, selection, _) =>
                ValueTask.FromResult(new AscDocumentBinding(context.Store, context.Policy, provider, (_, _) =>
                    ValueTask.FromResult(context with { Selection = selection }))
                {
                    ModelBinding = binding,
                    NativeInputs = recovery ? [Adapter("2"), adapter] : [adapter],
                    RetainedInputs = content
                }), clock)
            { EnableNativeIngestion = true, Uploads = uploads };
            await WithPeerAsync(server, async peer =>
            {
                var client = await AscDocumentClient.ConnectAsync(peer, "ascdoc", context.Store, context.Selection);
                var profile = (await client.DescribeInputsAsync("inputs")).Profiles.Single(p => p.Mode == mode && p.Adaptation!.Version == "1");
                var request = Request(profile, "publication", deadline);
                if (recovery && mode != "inline")
                    await RefusedAsync("invalid_reference", () => client.IngestNativeAsync(previous!));
                if (mode == "progressive")
                {
                    var bytes = Encoding.UTF8.GetBytes(RssXml);
                    var header = request with { ContentBase64 = null };
                    var first = await client.StageInputAsync(new("first", header, 0, 0, false, Convert.ToBase64String(bytes.AsSpan(0, 40))));
                    if (!recovery)
                    {
                        await RefusedAsync("sequence_conflict", () => client.IngestNativeAsync(header with { SessionRef = first.SessionRef }));
                        await AssertNoPublicationAsync(context, request.PublicationId);
                    }
                    var last = await client.StageInputAsync(new("last", header, 1, 40, true, Convert.ToBase64String(bytes.AsSpan(40)), first.SessionRef));
                    request = header with { SessionRef = last.SessionRef };
                }
                if (mode == "retained")
                {
                    AscRetainedInput source;
                    if (recovery)
                    {
                        var storage = await AscClient.ConnectAsync(peer, "asc", ContentStore);
                        var current = (await storage.ListAsync(new("list", "sources/", 1))).Objects.Single();
                        source = new(ContentStore, current.Key, current.Version!, current.Reference);
                    }
                    else source = await SeedAsync(peer, deadline);
                    request = request with { ContentBase64 = null, Retained = source };
                }
                if (!recovery)
                {
                    previous = request;
                    await RefusedAsync("invalid_result", () => client.IngestNativeAsync(request));
                    return;
                }
                var recovered = await client.IngestNativeAsync(request);
                Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(original, AscContract.JsonOptions),
                    JsonSerializer.SerializeToElement(recovered, AscContract.JsonOptions)));
                Assert.AreEqual(AscStructuredEvidence.Digest(JsonElement.Parse(LogicalJson)), recovered.Receipt.LogicalDigest);
                var publication = recovered.Receipt.Publication;
                var exact = await AscDocumentClient.ConnectAsync(peer, "ascdoc", context.Store, Retained(context, publication).Selection);
                var proof = new AscDocumentPublicationRequest("seal", publication.Id, publication.Digest);
                await RefusedAsync("version_unavailable", () => exact.InspectAsync(proof));
                Assert.AreEqual(publication, await exact.SealAsync(proof));
                var page = await exact.QueryAsync(new("read", exact.Description.QueryProfiles.Single().Reference, Json("{}")));
                CollectionAssert.AreEquivalent(new[] { "Aé", "B" }, page.Documents.Select(d => d.Value.GetProperty("title").GetString()).ToArray());
            }, content, recovery ? null : receipt => original = receipt);
        }
    }
}
