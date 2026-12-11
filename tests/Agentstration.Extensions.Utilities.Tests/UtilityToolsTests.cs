using System.Globalization;
using System.Text.Json;

namespace Agentstration.Extensions.Utilities.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class UtilityToolsTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void HashMatchesTheKnownSha256Vector(bool dryRun)
    {
        var digest = UtilityTools.ComputeHash("abc", dryRun);

        Assert.AreEqual("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", digest);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void JsonCompactionPreservesNestedValues(bool dryRun)
    {
        var compact = UtilityTools.CompactJson(""" { "a" : 1, "nested" : [ true, null ] } """, dryRun);

        Assert.AreEqual("""{"a":1,"nested":[true,null]}""", compact);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UppercaseReturnsInvariantText(bool dryRun)
    {
        Assert.AreEqual("UTILITIES", UtilityTools.Uppercase("utilities", dryRun));
    }

    [TestMethod]
    public void UppercaseUsesInvariantCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            Assert.AreEqual("IDI", UtilityTools.Uppercase("idi"));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [TestMethod]
    [DataRow("[]", null, "definition_type", "$")]
    [DataRow("""{"type":17}""", null, "unsupported_type", "$.type")]
    [DataRow("""{"type":"unknown"}""", null, "unsupported_type", "$.type")]
    [DataRow("""{"type":"object"}""", "https://example.invalid/dialect", "unsupported_dialect", "$schema")]
    public void InvalidSchemaProducesTheSameIssueForDefinitionAndInstance(string json, string? dialect, string code, string path)
    {
        var definition = JsonSerializer.Deserialize<JsonElement>(json);
        var instance = JsonSerializer.SerializeToElement(42);

        var definitionResult = UtilityTools.ValidateSchemaDefinition(definition, dialect);
        var instanceResult = UtilityTools.ValidateSchemaInstance(definition, instance, dialect);

        Assert.HasCount(1, definitionResult.Issues);
        var issue = definitionResult.Issues.Single();
        Assert.AreEqual(code, issue.Code);
        Assert.AreEqual(path, issue.Path);
        CollectionAssert.AreEqual(definitionResult.Issues.ToArray(), instanceResult.Issues.ToArray());
    }
}
