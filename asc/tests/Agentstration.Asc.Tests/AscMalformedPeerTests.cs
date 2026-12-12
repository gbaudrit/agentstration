using System.IO.Pipelines;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Asc.Server;
using Asc.Samples.LocalStorage;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class AscMalformedPeerTests
{
    private static readonly AscStoreRef Store = SampleAccess.FirstStore;
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddMinutes(1);

    [TestMethod]
    [DataRow("version", "incompatible_version")]
    [DataRow("schema", "incompatible_schema")]
    [DataRow("mapping", "unsupported_operation")]
    [DataRow("missing", "invalid_result")]
    [DataRow("wrongType", "invalid_result")]
    [DataRow("extra", "invalid_result")]
    [DataRow("capability", "unsupported_capability")]
    [DataRow("identity", "invalid_result")]
    [DataRow("case", "invalid_result")]
    [DataRow("null", "invalid_result")]
    [DataRow("envelope", "invalid_result")]
    public Task ClientRefusesIncompatibleOrMalformedPeerDescriptions(string mode, string error) =>
        RunWithPeerAsync(async mcp =>
        {
            var failure = await Assert.ThrowsExactlyAsync<AscException>(() => AscClient.ConnectAsync(mcp, "asc", Store));
            Assert.AreEqual(error, failure.Code);
        }, mode);

    [TestMethod]
    [DataRow("readDigest")]
    [DataRow("readOffset")]
    [DataRow("readFinal")]
    [DataRow("writeDigest")]
    [DataRow("writeTarget")]
    [DataRow("writeNull")]
    public Task CorruptTransferEvidenceCannotBecomeAValidResult(string mode) =>
        RunWithPeerAsync(async mcp =>
        {
            var client = await AscClient.ConnectAsync(mcp, "asc", Store);
            var request = new AscWriteBlobRequest("write", 0, true, "YQ==", Options: new("notes/a"), NotAfter: Deadline);
            AscException failure;
            if (mode.StartsWith("write", StringComparison.Ordinal))
            {
                failure = await Assert.ThrowsExactlyAsync<AscException>(() => client.WriteBlobAsync(request));
            }
            else
            {
                var written = await client.WriteBlobAsync(request);
                Assert.IsNotNull(written.Receipt);
                var read = new AscReadBlobRequest("read",
                    Selection: new(written.Receipt.Item.Reference, PreferredChunkSizeBytes: 100), NotAfter: Deadline);
                failure = await Assert.ThrowsExactlyAsync<AscException>(() => client.ReadBlobAsync(read));
            }

            Assert.AreEqual("invalid_result", failure.Code);
        }, mode);

    [TestMethod]
    [DataRow(1L, 1L)]
    [DataRow(0L, 1L)]
    public Task TextByteRangesRejectBrokenUtf8Boundaries(long offset, long length) =>
        AssertInvalidTextAsync("éx"u8.ToArray(), new(offset, length));

    [TestMethod]
    public Task InvalidUtf8CannotProduceFinalTextSuccess() => AssertInvalidTextAsync([0xFF], null);

    private static Task AssertInvalidTextAsync(byte[] content, AscByteRange? range) =>
        RunWithPeerAsync(async mcp =>
        {
            var client = await AscClient.ConnectAsync(mcp, "asc", Store);
            var written = await client.WriteBlobAsync(new("seed", 0, true, Convert.ToBase64String(content),
                Options: new("notes/text"), NotAfter: Deadline));
            Assert.IsNotNull(written.Receipt);

            var read = new AscReadTextRequest("invalid-text", Selection: new(written.Receipt.Item.Reference, range),
                NotAfter: Deadline);
            var failure = await Assert.ThrowsExactlyAsync<AscException>(() => client.ReadTextAsync(read));
            Assert.AreEqual("invalid_text", failure.Code);
        });

    private static async Task RunWithPeerAsync(Func<McpClient, Task> scenario, string? fault = null)
    {
        var policy = SampleAccess.Policy;
        var grant = new AscAccessContext(Store, "reader", "grant", policy);
        var binding = new AscStoreBinding(Store, policy, new MemoryObjectProvider(), (_, _) => ValueTask.FromResult(grant));
        await using var asc = new AscMcpServer([binding], new FixedClock());
        var requests = new Pipe();
        var responses = new Pipe();
        await using var serverInput = requests.Reader.AsStream();
        await using var serverOutput = responses.Writer.AsStream();
        await using var clientInput = responses.Reader.AsStream();
        await using var clientOutput = requests.Writer.AsStream();
        await using var peer = McpServer.Create(new StreamServerTransport(serverInput, serverOutput), new()
        {
            ProtocolVersion = AscContract.McpProtocolVersion,
            Handlers = new()
            {
                ListToolsHandler = async (request, ct) =>
                {
                    var result = await asc.ListToolsAsync(request, ct);
                    if (fault == "schema")
                    {
                        result.Tools.Single(tool => tool.Name == "asc_describe").InputSchema =
                            JsonSerializer.SerializeToElement(new { type = "object" });
                    }
                    if (fault == "mapping")
                        result.Tools = result.Tools.Where(tool => tool.Name != "asc_read_text").ToList();

                    return result;
                },
                CallToolHandler = async (request, ct) =>
                {
                    var result = await asc.CallToolAsync(request, ct);
                    if (fault is not null)
                        ChangeResponse(request.Params!.Name, fault, result);

                    return result;
                }
            }
        });
        using var stop = new CancellationTokenSource();
        var serve = peer.RunAsync(stop.Token);
        try
        {
            await using var client = await McpClient.CreateAsync(new StreamClientTransport(clientOutput, clientInput),
                new() { ProtocolVersion = AscContract.McpProtocolVersion });
            await scenario(client);
        }
        finally
        {
            await stop.CancelAsync();
            await serve;
        }
    }

    private static void ChangeResponse(string operation, string fault, CallToolResult result)
    {
        var body = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!.AsObject();
        switch (operation, fault)
        {
            case ("asc_describe", "version"): body["ascVersion"] = "99.0"; break;
            case ("asc_describe", "missing"): body.Remove("data"); break;
            case ("asc_describe", "wrongType"): body["data"]!["providerId"] = 42; break;
            case ("asc_describe", "extra"): body["extra"] = "unknown"; break;
            case ("asc_describe", "capability"): body["data"]!["capabilities"]!["retention"] = true; break;
            case ("asc_describe", "identity"): body["requestId"] = "different"; break;
            case ("asc_describe", "case"):
                body["RequestId"] = body["requestId"]!.DeepClone();
                body.Remove("requestId");
                break;
            case ("asc_describe", "null"): body["data"]!["transfers"] = null; break;
            case ("asc_describe", "envelope"):
                body["error"] = new JsonObject { ["code"] = "forbidden", ["message"] = "Denied" };
                break;
            case ("asc_read_blob", "readDigest"): body["data"]!["contentBase64"] = "Yg=="; break;
            case ("asc_read_blob", "readOffset"): body["data"]!["offset"] = 99; break;
            case ("asc_read_blob", "readFinal"): body["data"]!["final"] = false; break;
            case ("asc_write_blob", "writeDigest"): body["data"]!["receipt"]!["sha256"] = new string('0', 64); break;
            case ("asc_write_blob", "writeTarget"): body["data"]!["receipt"]!["item"]!["key"] = "notes/other"; break;
            case ("asc_write_blob", "writeNull"): body["data"]!["receipt"] = null; break;
            default: return;
        }
        result.StructuredContent = JsonSerializer.SerializeToElement(body);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}
