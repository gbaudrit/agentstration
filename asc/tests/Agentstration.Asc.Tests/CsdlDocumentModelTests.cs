using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;

namespace Agentstration.Asc.Tests;

[TestClass]
public sealed class CsdlDocumentModelTests
{
    [TestMethod]
    public void ReadsHistoricalQuotedScalarsWithoutParsingTheContentsOfTextDefaults()
    {
        var defaults = Model("""
            "rank":{"$Type":"Edm.Int64","$DefaultValue":"7"},
            "score":{"$Type":"Edm.Decimal","$DefaultValue":"12.125"},
            "active":{"$Type":"Edm.Boolean","$DefaultValue":"true"},
            "label":{"$DefaultValue":"\"7\""},
            "date":{"$Type":"Edm.Date","$DefaultValue":"2026-03-01"},
            "when":{"$Type":"Edm.DateTimeOffset","$Precision":7,"$DefaultValue":"2026-03-01T10:20:30.123+01:00"},
            "reference":{"$Type":"Edm.Guid","$DefaultValue":"00112233-4455-6677-8899-aabbccddeeff"}
            """).HistoricalDefaults();
        Assert.AreEqual(7L, defaults.GetProperty("rank").GetProperty("value").GetInt64());
        Assert.AreEqual(12.125m, defaults.GetProperty("score").GetProperty("value").GetDecimal());
        Assert.IsTrue(defaults.GetProperty("active").GetProperty("value").GetBoolean());
        Assert.AreEqual("\"7\"", defaults.GetProperty("label").GetProperty("value").GetString());
        Assert.AreEqual("2026-03-01", defaults.GetProperty("date").GetProperty("value").GetString());
        Assert.AreEqual("2026-03-01T10:20:30.123+01:00", defaults.GetProperty("when").GetProperty("value").GetString());
        Assert.AreEqual(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), defaults.GetProperty("reference").GetProperty("value").GetGuid());
    }

    [TestMethod]
    public void RegeneratingLegacyDefaultsPreservesTheBusinessKeyAndHistoricalDefinition()
    {
        var previous = Model("""
            "active":{"$Type":"Edm.Boolean","$DefaultValue":"true"},
            "score":{"$Type":"Edm.Decimal","$DefaultValue":"12.125"},
            "when":{"$Type":"Edm.DateTimeOffset","$Precision":7,"$DefaultValue":"2026-03-01t10:20:30.1234567z"}
            """, """{"$Type":"Edm.Int64","$DefaultValue":"7"}""");
        const string properties = """
            "active":{"$Type":"Edm.Boolean","$DefaultValue":true},
            "score":{"$Type":"Edm.Decimal","$DefaultValue":12.125},
            "when":{"$Type":"Edm.DateTimeOffset","$Precision":7,"$DefaultValue":"2026-03-01T10:20:30.1234567Z"}
            """;
        var current = Model(properties, """{"$Type":"Edm.Int64","$DefaultValue":7}""");
        current.EnsureAdditiveFrom(previous);
        Assert.IsTrue(JsonElement.DeepEquals(previous.HistoricalDefaults(), current.HistoricalDefaults()));
        Assert.AreEqual("2026-03-01T10:20:30.1234567Z",
            previous.HistoricalDefaults().GetProperty("when").GetProperty("value").GetString());
        StringAssert.Contains(previous.Query.Schema.GetRawText(), "2026-03-01t10:20:30.1234567z");

        var changedKey = Model(properties, """{"$Type":"Edm.Int64","$DefaultValue":8}""");
        var error = Assert.ThrowsExactly<AscException>(() => changedKey.EnsureAdditiveFrom(previous));
        Assert.AreEqual("incompatible_model", error.Code);
    }

    [TestMethod]
    public void RepresentableDefaultsKeepTheirExactValuesWithinDeclaredFacets()
    {
        var defaults = Model("""
            "label":{"$MaxLength":3,"$DefaultValue":"ab🎉"},
            "amount":{"$Type":"Edm.Decimal","$Precision":4,"$Scale":2,"$DefaultValue":-99.990},
            "ratio":{"$Type":"Edm.Decimal","$Precision":2,"$Scale":2,"$DefaultValue":0.01},
            "when":{"$Type":"Edm.DateTimeOffset","$Precision":2,"$DefaultValue":"2026-03-01T10:20:30.120+01:00"}
            """).HistoricalDefaults();
        Assert.AreEqual("ab🎉", defaults.GetProperty("label").GetProperty("value").GetString());
        Assert.AreEqual(-99.99m, defaults.GetProperty("amount").GetProperty("value").GetDecimal());
        Assert.AreEqual(0.01m, defaults.GetProperty("ratio").GetProperty("value").GetDecimal());
        Assert.AreEqual("2026-03-01T10:20:30.120+01:00", defaults.GetProperty("when").GetProperty("value").GetString());
    }

    [TestMethod]
    [DataRow("""{"$Type":"Edm.Int64","$DefaultValue":"invalid"}""")]
    [DataRow("""{"$Type":"Edm.Int32","$DefaultValue":2147483648}""")]
    [DataRow("""{"$Type":"Edm.Decimal","$DefaultValue":"1.00000000000000000000000000001"}""")]
    [DataRow("""{"$Type":"Edm.Boolean","$Nullable":true,"$DefaultValue":"null"}""")]
    [DataRow("""{"$Type":"Edm.String","$DefaultValue":7}""")]
    [DataRow("""{"$Type":"Edm.DateTimeOffset","$DefaultValue":"2026-03-01T10:20:30"}""")]
    [DataRow("""{"$Type":"Edm.String","$MaxLength":3,"$DefaultValue":"abcd"}""")]
    [DataRow("""{"$Type":"Edm.Decimal","$Precision":4,"$Scale":2,"$DefaultValue":100}""")]
    [DataRow("""{"$Type":"Edm.Decimal","$Precision":4,"$Scale":2,"$DefaultValue":1.234}""")]
    [DataRow("""{"$Type":"Edm.Decimal","$Precision":3,"$DefaultValue":"12.34"}""")]
    [DataRow("""{"$Type":"Edm.DateTimeOffset","$Precision":2,"$DefaultValue":"2026-03-01T10:20:30.123+01:00"}""")]
    [DataRow("""{"$Type":"Edm.DateTimeOffset","$Precision":0,"$DefaultValue":"2026-03-01T10:20:30.001Z"}""")]
    public void MalformedDefaultsAreRejectedWhenCheckingTheModel(string property)
    {
        var error = Assert.ThrowsExactly<AscException>(() => Model("\"x\":" + property));
        Assert.AreEqual("unsupported_model", error.Code);
    }

    private static CsdlDocumentModel Model(string properties, string key = """{"$Type":"Edm.Guid"}""")
    {
        var content = JsonElement.Parse($$$"""
            {"$Version":"4.01","$EntityContainer":"Structured.Container",
              "Structured":{"Record":{"$Kind":"EntityType","$Key":["Id"],"Id":{{{key}}},{{{properties}}}},
                "Container":{"$Kind":"EntityContainer","Records":{"$Collection":true,"$Type":"Structured.Record"}}
              }}
            """);
        var definition = new AscModelDefinition(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect,
            "1.0.0", AscStructuredEvidence.Digest(content), content);
        return new(new(new("store", "records", "revision", definition.Digest), "Records", definition, null, null, null));
    }
}
