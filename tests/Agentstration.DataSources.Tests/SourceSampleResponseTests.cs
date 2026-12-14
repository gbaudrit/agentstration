using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.DataSources.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class SourceSampleResponseTests
{
    [TestMethod]
    public async Task InvalidTransportRetainsInspectableValueAndRefusesReplay()
    {
        SourceSample captured;
        using (var response = JsonDocument.Parse("""{"dataset":42}"""))
        {
            captured = await CaptureAsync(response.RootElement);
        }

        Assert.AreEqual(SourceSampleState.Invalid, captured.State);
        Assert.AreEqual("source_sample_transport_invalid", captured.ErrorCode);
        Assert.IsNotNull(captured.Value);
        Assert.AreEqual(42, captured.Value.Value.GetProperty("dataset").GetInt32());
        var error = Assert.ThrowsExactly<DataSourceAcquisitionException>(() =>
            SourceSampleResponse.RequireConformantValue(captured));
        Assert.AreEqual("source_sample_not_conformant", error.Code);
    }

    [TestMethod]
    public async Task ConformantTransportMakesTheCapturedValueAvailableForReplay()
    {
        var captured = await CaptureAsync(JsonSerializer.SerializeToElement(new { dataset = "raw" }));

        Assert.AreEqual(SourceSampleState.Ready, captured.State);
        Assert.IsNull(captured.ErrorCode);
        Assert.AreEqual("raw", SourceSampleResponse.RequireConformantValue(captured).GetProperty("dataset").GetString());
    }

    private static Task<SourceSample> CaptureAsync(JsonElement response)
    {
        var operation = new ConnectedServiceOperationRevisionReference(
            new(ResourceScopeRef.Instance, ResourceNamespace.Default, "ConnectedServiceOperation", "fixture-read"),
            Guid.Parse("73b8147e-91f7-4124-83d0-13ba9259e5e3"), 1, "digest");
        var sample = new SourceSample("sample-1", Guid.Empty, Guid.Empty, Guid.Empty, ResourceScopeRef.Instance,
            new(operation, JsonSerializer.SerializeToElement(new { dataset = "raw" })), SourceSampleState.Running,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch + SourceSampleService.Lifetime);
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { dataset = new { type = "string", minLength = 1 } },
            required = new[] { "dataset" },
            additionalProperties = false
        });
        return SourceSampleResponse.CaptureAsync(sample, response, schema, "fixture-read", null,
            new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()]), CancellationToken.None);
    }
}
