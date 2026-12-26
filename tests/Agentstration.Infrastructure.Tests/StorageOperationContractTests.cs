using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Infrastructure.Storage;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class StorageOperationContractTests
{
    [TestMethod]
    public void ReadTextValidatesTheDeclaredTransferAlternatives()
    {
        var schema = AscSchemas.Input("read_text");
        var store = new AscStoreRef("fixture-store", "fixture-binding", "fixture-revision");
        var deadline = new DateTimeOffset(2026, 10, 4, 8, 0, 0, TimeSpan.Zero);
        var first = new AscReadTextRequest("fixture-read", Selection: new("fixture-object"), NotAfter: deadline);
        var input = JsonSerializer.SerializeToElement(new AscInvocation<AscReadTextRequest>(store, first), AscContract.JsonOptions);
        StorageAscRemoteAdapter.ValidateNativePayload(input, schema, 100_000, "invalid_request");

        var inconsistent = first with { SessionRef = "fixture-session", Sequence = 1 };
        var invalid = JsonSerializer.SerializeToElement(new AscInvocation<AscReadTextRequest>(store, inconsistent), AscContract.JsonOptions);
        var error = Assert.ThrowsExactly<AscException>(() =>
            StorageAscRemoteAdapter.ValidateNativePayload(invalid, schema, 100_000, "invalid_request"));
        Assert.AreEqual("invalid_request", error.Code);
    }
}
