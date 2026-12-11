using System.Text.Json;
using Agentstration.ResourcePlanning;
using Agentstration.ResourcePlanning.Contracts;

namespace Agentstration.ResourcePlanning.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class FunctionalPlanSampleTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string SampleRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "samples", "resource-planning"));

    [TestMethod]
    public void RepresentativeFunctionalFixtureIsStableAndValid()
    {
        var json = File.ReadAllText(Path.Combine(SampleRoot, "fixtures", "customer-support-plan.json"));
        var plan = JsonSerializer.Deserialize<FunctionalResourcePlanV1>(json, JsonOptions);
        Assert.IsNotNull(plan);
        var content = FunctionalResourcePlanSerializer.Serialize(plan);
        Assert.IsTrue(new FunctionalResourcePlanValidator().Validate(content).IsValid);
        Assert.AreEqual(content.Document.GetRawText(), FunctionalResourcePlanSerializer.Serialize(plan).Document.GetRawText());
    }
}
