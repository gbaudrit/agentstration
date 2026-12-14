using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Server;
using Asc.Samples.LocalStorage;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class AscByteRangeTests
{
    [TestMethod]
    [DataRow(0L, null, "abcdef")]
    [DataRow(2L, null, "cdef")]
    [DataRow(2L, 100L, "cdef")]
    [DataRow(6L, null, "")]
    [DataRow(3L, 0L, "")]
    public async Task BlobRangeReturnsTheSelectedBytes(long offset, long? length, string expectedContent)
    {
        var reply = await ReadRangeAsync(new(offset, length));

        Assert.IsNull(reply.Error, reply.Error?.Message);
        Assert.IsNotNull(reply.Data);
        var expectedBytes = Encoding.ASCII.GetBytes(expectedContent);
        Assert.AreEqual(offset, reply.Data.Offset);
        Assert.AreEqual(offset, reply.Data.SelectedOffset);
        Assert.AreEqual(expectedBytes.LongLength, reply.Data.SelectedLength);
        Assert.AreEqual(expectedBytes.Length, reply.Data.ByteLength);
        Assert.IsTrue(reply.Data.Final);
        CollectionAssert.AreEqual(expectedBytes, Convert.FromBase64String(reply.Data.ContentBase64));
    }

    [TestMethod]
    public async Task BlobRangeStartingBeyondEndOfObjectIsRejected()
    {
        var reply = await ReadRangeAsync(new(7));

        Assert.IsNull(reply.Data);
        Assert.IsNotNull(reply.Error);
        Assert.AreEqual("invalid_range", reply.Error.Code);
    }

    private static async Task<AscReply<AscReadBlobResult>> ReadRangeAsync(AscByteRange range)
    {
        var store = new AscStoreRef("range-store", "binding", "revision");
        var policy = new AscAccessPolicy(CanList: false, CanStat: false, CanRead: true, CanWrite: true,
            Prefix: "notes/", MaxReadBytes: 100, MaxWriteBytes: 100, MaxPageSize: 1);
        var grant = new AscAccessContext(store, "reader", "grant", policy);
        var binding = new AscStoreBinding(store, policy, new MemoryObjectProvider(), (_, _) => ValueTask.FromResult(grant));
        var clock = new FixedClock();
        var deadline = clock.GetUtcNow().AddMinutes(1);
        await using var server = new AscMcpServer([binding], clock);
        await using var mcp = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new());

        var write = new AscWriteBlobRequest("seed", 0, true, Convert.ToBase64String("abcdef"u8),
            Options: new("notes/range"), NotAfter: deadline);
        var written = await CallAsync<AscWriteResult>("asc_write_blob", write);
        Assert.IsNotNull(written.Data?.Receipt, written.Error?.Message);
        var read = new AscReadBlobRequest("range", Selection: new(written.Data.Receipt.Item.Reference, range,
            PreferredChunkSizeBytes: 100), NotAfter: deadline);
        return await CallAsync<AscReadBlobResult>("asc_read_blob", read);

        async Task<AscReply<T>> CallAsync<T>(string tool, object arguments)
        {
            var invocation = JsonSerializer.SerializeToElement(new AscInvocation<object>(store, arguments), AscContract.JsonOptions);
            var request = new RequestContext<CallToolRequestParams>(mcp, new JsonRpcRequest { Method = "tools/call" },
                new() { Name = tool, Arguments = invocation.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) });
            var result = await server.CallToolAsync(request, default);
            Assert.IsNotNull(result.StructuredContent);
            return AscValidation.Parse<AscReply<T>>(result.StructuredContent.Value);
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}
