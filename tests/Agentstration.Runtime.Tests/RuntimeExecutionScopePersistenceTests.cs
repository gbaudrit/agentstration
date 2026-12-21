using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed partial class RuntimeExecutionScopePersistenceTests
{
    [TestMethod]
    public void RunSerializationRoundTripsOnlyTheCanonicalVersion()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var expected = Run(RuntimeRunScope.Instance(Guid.NewGuid()), "versioned-run");
        var json = JsonSerializer.Serialize(expected, options);
        using var document = JsonDocument.Parse(json);
        Assert.AreEqual("agentstration.io/v1", document.RootElement.GetProperty("apiVersion").GetString());
        Assert.AreEqual("agentstration.io/v1", JsonSerializer.Deserialize<RuntimeRun>(json, options)!.ApiVersion);
    }

    [TestMethod]
    [DataRow("2026-08-01")]
    [DataRow("2026-09-22")]
    public void RunRejectsDatedVersionsOnConstructionAndDeserialization(string version)
    {
        var run = Run(RuntimeRunScope.Instance(Guid.NewGuid()), "unsupported-version");
        var exception = Assert.ThrowsExactly<RuntimeRunValidationException>(() => _ = run with { ApiVersion = version });
        Assert.AreEqual("api_version_not_supported", exception.Code);

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(run, options).Replace("agentstration.io/v1", version, StringComparison.Ordinal);
        exception = Assert.ThrowsExactly<RuntimeRunValidationException>(() => JsonSerializer.Deserialize<RuntimeRun>(json, options));
        Assert.AreEqual("api_version_not_supported", exception.Code);
    }
}
