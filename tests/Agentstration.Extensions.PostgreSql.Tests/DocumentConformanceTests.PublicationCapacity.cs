using System.Collections.Concurrent;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Asc.Samples.StructuredDocuments;
using ModelContextProtocol;

namespace Agentstration.Extensions.PostgreSql.Tests;

public sealed partial class DocumentConformanceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfigurablePublicationOf120DocumentsIsAtomicAndReplayable(bool postgres)
    {
        var limits = new AscStructuredIngestionLimits { MaximumRecordsPerPublication = 120, MaximumJsonArrayItems = 12 };
        await using var host = await Host.StartAsync(postgres, serverLimits: limits, providerLimits: limits);
        var documents = Enumerable.Range(1, 120).Select(index => new AscDocumentInput($"document-{index:D3}", Json("{}"))).ToArray();
        var prepare = new AscDocumentPrepare("large-prepare", DateTimeOffset.UtcNow.AddMinutes(2), "large", documents);
        var progress = new PublicationObserver();
        var publication = await host.Client.PrepareAsync(prepare, postgres ? progress : null, default);
        if (postgres)
        {
            await progress.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(progress.Values.Any(value => value is > 0 and < 120));
        }
        Assert.AreEqual(120, publication.Count);
        Assert.AreEqual(publication, await host.Client.PrepareAsync(prepare with { RequestId = "large-replay" }));
        var reader = await AscDocumentClient.ConnectAsync(host.Mcp, "ascdoc", StructuredSampleAccess.Store, new("sample", publication.Id));
        await Error("version_unavailable", () => reader.QueryAsync(host.Query("{}")));
        await reader.SealAsync(new("seal-large", publication.Id, publication.Digest));
        var page = await reader.QueryAsync(host.Query("{}"));
        Assert.HasCount(50, page.Documents);
        var middle = await reader.QueryAsync(host.Query("{}") with { Cursor = page.Cursor, RequestId = "large-middle" });
        Assert.HasCount(50, middle.Documents);
        var tail = await reader.QueryAsync(host.Query("{}") with { Cursor = middle.Cursor, RequestId = "large-tail" });
        Assert.HasCount(20, tail.Documents);
        Assert.IsNull(tail.Cursor);
    }

    [TestMethod]
    [DataRow(false, "ASC prepare")]
    [DataRow(true, "PostgreSQL prepare")]
    public async Task EffectivePublicationLimitReportsCountAndLeavesNoReadablePublication(bool providerLimit, string stage)
    {
        var server = new AscStructuredIngestionLimits { MaximumRecordsPerPublication = providerLimit ? 120 : 119 };
        var provider = new AscStructuredIngestionLimits { MaximumRecordsPerPublication = 119 };
        await using var host = await Host.StartAsync(providerLimit, serverLimits: server, providerLimits: provider);
        var documents = Enumerable.Range(1, 120).Select(index => new AscDocumentInput($"document-{index:D3}", Json("""{"status":"content-withheld"}"""))).ToArray();
        var prepare = new AscDocumentPrepare("refuse", DateTimeOffset.UtcNow.AddMinutes(2), "refused", documents);
        var error = await Assert.ThrowsAsync<AscException>(() => host.Client.PrepareAsync(prepare));
        Assert.AreEqual("structured_ingestion_records_limit", error.Code);
        Assert.Contains(stage, error.Message);
        Assert.Contains("120", error.Message);
        Assert.Contains("119", error.Message);
        Assert.DoesNotContain("content-withheld", error.Message);
        var reader = await AscDocumentClient.ConnectAsync(host.Mcp, "ascdoc", StructuredSampleAccess.Store, new("sample", "refused"));
        await Error("version_unavailable", () => reader.QueryAsync(host.Query("{}")));
        var valid = await host.Client.PrepareAsync(prepare with { Documents = documents[..119], RequestId = "within-limit" });
        await reader.SealAsync(new("seal-valid", valid.Id, valid.Digest));
        Assert.HasCount(50, (await reader.QueryAsync(host.Query("{}"))).Documents);
    }
    [TestMethod]
    public void MappedRecordCountUsesPublicationLimitAndNestedArraysKeepTheirBound()
    {
        var limits = new AscStructuredIngestionLimits { MaximumRecordsPerPublication = 3, MaximumJsonArrayItems = 2 };
        AscDocumentValidation.ValidateIngestionInput(Json("""{"items":[{},{},{}]}"""), "/items", limits);
        var overflow = Assert.Throws<AscException>(() => AscDocumentValidation.ValidateIngestionInput(
            Json("""{"items":[{},{},{},{}]}"""), "/items", limits));
        Assert.AreEqual("structured_ingestion_records_limit", overflow.Code);
        StringAssert.Contains(overflow.Message, "received 4 documents");
        StringAssert.Contains(overflow.Message, "limit is 3");
        var nested = Assert.Throws<AscException>(() => AscDocumentValidation.ValidateIngestionInput(
            Json("""{"items":[{"nested":[1,2,3]}]}"""), "/items", limits));
        Assert.AreEqual("limit_exceeded", nested.Code);
    }

    private sealed class PublicationObserver : IProgress<ProgressNotificationValue>
    {
        public ConcurrentQueue<double> Values { get; } = new();
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Report(ProgressNotificationValue value)
        {
            Values.Enqueue(value.Progress);
            if (value.Progress == 120 && value.Total == 120) Completed.TrySetResult();
        }
    }
}
