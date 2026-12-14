using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;

namespace Agentstration.Extensions.PostgreSql.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed partial class DocumentConformanceTests
{
    [TestMethod]
    public void SchemaValidationSupportsNullableScalarsAndRejectsMalformedOrUnsupportedContracts()
    {
        var schema = Json("""{"type":"object","properties":{"value":{"type":["number","null"]}},"required":["value"],"additionalProperties":false}""");
        DocumentModel.Validate(schema, Json("""{"value":null}"""));
        DocumentModel.Validate(schema, Json("""{"value":0.125}"""));
        Assert.AreEqual("schema_validation", Assert.Throws<AscException>(() => DocumentModel.Validate(schema, Json("{}"))).Code);
        foreach (var malformed in new[] { """{"type":42}""", """{"required":"value"}""", """{"properties":[]}""", """{"minLength":-1}""", """{"minimum":2,"maximum":1}""" })
            Assert.Throws<AscException>(() => DocumentModel.ValidateSchema(Json(malformed)));
        Assert.AreEqual("unsupported_schema", Assert.Throws<AscException>(() => DocumentModel.ValidateSchema(Json("""{"$ref":"https://external.invalid/schema"}"""))).Code);
    }

    [TestMethod]
    public void OrderingRequiresADeclaredScalarAtTheActualQueryModelLevel()
    {
        var envelope = new ODataDocumentProfile(AlertEnvelopeModel);
        var failure = Assert.Throws<AscException>(() => envelope.Parse(Json(AlertQuery)));
        Assert.AreEqual("unsupported_query", failure.Code);
        StringAssert.Contains(failure.Message, "Sorting requires a declared scalar field");
        var records = new ODataDocumentProfile(AlertRecordModel).Parse(Json(AlertQuery));
        Assert.HasCount(7, records.Select);
        Assert.IsTrue(records.Sort.Single().Descending);
    }

    [TestMethod]
    [DataRow("{\"type\":\"object\",\"properties\":{\"x\":{\"$ref\":\"https://example.invalid/schema\"}}}", "unsupported_schema", "$ref")]
    [DataRow("{\"type\":\"object\",\"properties\":{\"x\":{\"$ref\":\"#/$defs/missing\"}}}", "invalid_schema", "$ref")]
    [DataRow("{\"type\":\"object\",\"$defs\":{\"loop\":{\"$ref\":\"#/$defs/loop\"}}}", "unsupported_schema", "$ref")]
    [DataRow("{\"type\":\"object\",\"properties\":{\"x\":{\"format\":\"unknown\"}}}", "unsupported_schema", "format")]
    public void UnsupportedSchemaConstructsCarryAnExactDiagnosticWithoutResolvingRemoteContent(string schema, string code, string keyword)
    {
        var error = Assert.Throws<AscException>(() => DocumentModel.ValidateSchema(Json(schema)));
        Assert.AreEqual(code, error.Code);
        Assert.AreEqual(keyword, error.SchemaKeyword);
        Assert.IsNotNull(error.SchemaPath);
        Assert.IsTrue(error.SchemaPath.Contains(keyword, StringComparison.Ordinal));
    }
}
