using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Moq;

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
        var error = await Assert.ThrowsExactlyAsync<StoreException>(
            () => StructuredIngestionInput.ReadAsync(over, 4096, maximumBytes, default));
        Assert.AreEqual("structured_ingestion_input_limit", error.Code);
        Assert.Contains("100000", error.Message);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("version")]
    [DataRow("offset")]
    [DataRow("end")]
    [DataRow("digest")]
    public async Task ChangedRetainedContentIsRefusedBeforeResolvingTheDestination(string change)
    {
        var fixture = new DataSourceAcquisitionFixture();
        using var request = fixture.Context.PushInstance(fixture.Caller);
        var owner = fixture.Owner;
        var ns = ResourceNamespace.Default;
        var target = new StorageContentRequest(new(new(owner, ns, "Storage", "input"), Guid.NewGuid(), 1, "binding"),
            new(owner, fixture.Source.Address), new(MaximumReadBytes: 3));
        var input = new StructuredRetainedInput(target, "retained", AscValidation.Digest("[1,2]"u8), "application/json");
        var item = new StorageObject("dataset", "1", 5, input.ExpectedSha256, input.Reference);
        var content = new Mock<IStorageContentGateway>(MockBehavior.Strict);
        content.Setup(port => port.StatAsync(target, input.Reference, default)).ReturnsAsync(item);
        content.Setup(port => port.ReadAsync(target, input.Reference, 0, 3, default))
            .ReturnsAsync(new StorageObjectContent(item, 0, Convert.ToBase64String("[1,"u8), false));
        content.Setup(port => port.ReadAsync(target, input.Reference, 3, 2, default))
            .ReturnsAsync(new StorageObjectContent(change == "version" ? item with { Version = "2" } : item,
                change == "offset" ? 0 : 3, Convert.ToBase64String(change == "digest" ? "3]"u8 : "2]"u8), change != "end"));
        var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
        authorization.Setup(port => port.EnsurePermissionAsync(fixture.Caller, AuthorizationPermissions.RunsExecute, default))
            .Returns(Task.CompletedTask);
        authorization.Setup(port => port.EnsurePermissionAsync(fixture.Caller, AuthorizationPermissions.ResourcesWrite, default))
            .Returns(Task.CompletedTask);
        // Model resolution and publication must remain unreachable for a changed retained source.
        var ingestion = new StructuredContentIngestion(null!, null!, null!, null!, null!, content.Object, null!, null!,
            fixture.Context, authorization.Object, new(), new(), null!, null!, null!, new ResourceGovernanceContext());
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"array","items":{"type":"integer"}}""");
        var plan = new AcceptedStructuredIngestion(new(new(owner, ns, "Store", "items"), Guid.NewGuid(), Guid.NewGuid()),
            Guid.NewGuid(), new("input", "json-schema", null, schema, "source"), JsonSerializer.SerializeToElement(new { }), "1",
            new(owner, ns, fixture.Source.Kind, fixture.Source.Name), null);

        var error = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            ingestion.PrepareRetainedAsync(plan, "publication", input, DateTimeOffset.UnixEpoch.AddMinutes(1), default));

        Assert.AreEqual("structured_ingestion_reference_changed", error.Code);
        content.Verify(port => port.ReadAsync(target, input.Reference, 3, 2, default), Times.Once);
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
        var error = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            StructuredIngestionInput.ToLogicalAsync(mediaType, Encoding.UTF8.GetBytes(input), new(), null, default));

        Assert.AreEqual(code, error.Code);
    }
}
