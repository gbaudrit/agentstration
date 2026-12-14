using System.Text;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSpaces;
using Agentstration.Infrastructure.Storage;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class StructuredIngestionInputTests
{
    [TestMethod]
    public async Task OriginalInputLimitCountsBytesAcrossChunks()
    {
        const int maximumBytes = 100_000;
        var original = Encoding.UTF8.GetBytes(new string('é', maximumBytes / 2));
        using var exact = new MemoryStream(original);
        CollectionAssert.AreEqual(original, await StructuredIngestionInput.ReadAsync(exact, 4096, maximumBytes, default));

        using var over = new MemoryStream([.. original, (byte)'x']);
        var error = await Assert.ThrowsExactlyAsync<DataSpaceException>(
            () => StructuredIngestionInput.ReadAsync(over, 4096, maximumBytes, default));
        Assert.AreEqual("structured_ingestion_input_limit", error.Code);
        Assert.Contains("100000", error.Message);
    }

    [TestMethod]
    public async Task OriginalInputReadHonorsCancellation()
    {
        using var stream = new MemoryStream("input"u8.ToArray());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => StructuredIngestionInput.ReadAsync(stream, 4, 10, cancellation.Token));
    }

    [TestMethod]
    [DataRow("application/rss+xml", "feed", "structured_ingestion_adaptation_required")]
    [DataRow("application/json", "{", "structured_ingestion_input_invalid")]
    [DataRow("text/plain", "feed", "structured_ingestion_media_type_unsupported")]
    public async Task InvalidOriginalInputReturnsStableDiagnostic(string mediaType, string input, string code)
    {
        var error = await Assert.ThrowsExactlyAsync<DataSpaceException>(() =>
            StructuredIngestionInput.ToLogicalAsync(mediaType, Encoding.UTF8.GetBytes(input), new(), null, default));

        Assert.AreEqual(code, error.Code);
    }
}
