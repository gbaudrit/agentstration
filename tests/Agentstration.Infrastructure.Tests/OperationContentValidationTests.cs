using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Functions.Builtins;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class OperationContentValidationTests
{
    [TestMethod]
    [DataRow("<root>valid</root>", true)]
    [DataRow("<wrong/>", false)]
    [DataRow("<!DOCTYPE root [<!ENTITY x SYSTEM 'file:///etc/passwd'>]><root>&x;</root>", false)]
    public async Task XmlAdoptionValidatesNativeContentRatherThanTheJsonEnvelope(string xml, bool valid)
    {
        var snapshot = XmlSnapshot("""<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="root" type="xs:string"/></xs:schema>""");
        var response = JsonSerializer.SerializeToElement(new { mediaType = "application/xml; charset=utf-8", content = xml });
        var result = await OperationContentValidation.ValidateAsync(new("application/xml", "/content", snapshot), response,
            new SchemaFormatRegistry([new BuiltinXmlSchemaFormatHandler()]), default);
        Assert.AreEqual(valid, result.IsValid);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("application/xml", "application/rss+xml")]
    [DataRow("application/rss+xml", "application/xml")]
    public async Task AdoptedXmlMediaTypeValidatesAndMapsOnlyTheMatchingEnvelope(string mediaType, string otherMediaType)
    {
        var snapshot = XmlSnapshot("""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="root"><xs:complexType><xs:sequence>
                <xs:element name="item" minOccurs="0" maxOccurs="unbounded"><xs:complexType>
                  <xs:attribute name="id" type="xs:string" use="required"/>
                </xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """);
        var contract = new OperationContentContract(mediaType, "/content", snapshot);
        var formats = new SchemaFormatRegistry([new BuiltinXmlSchemaFormatHandler()]);
        var envelope = JsonSerializer.SerializeToElement(new { mediaType, content = """<root><item id="one"/><item id="two"/></root>""" });
        var rules = JsonSerializer.Deserialize<JsonElement>("""
            {"root":{"path":"/root","type":"object","fields":{
              "rows":{"path":"item","type":"array","fields":{"id":{"path":"@id","type":"string"}}}
            }}}
            """);

        var validation = await OperationContentValidation.ValidateAsync(contract, envelope, formats, default);
        Assert.IsTrue(validation.IsValid);
        var mapped = await new XmlToJsonFunction().ExecuteAsync(JsonSerializer.SerializeToElement(new { value = envelope.GetProperty("content"), rules }), default);
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>("""{"rows":[{"id":"one"},{"id":"two"}]}"""), mapped));

        var missingId = JsonSerializer.SerializeToElement(new { mediaType, content = "<root><item/></root>" });
        var invalid = await OperationContentValidation.ValidateAsync(contract, missingId, formats, default);
        Assert.AreEqual("xml_contract_invalid", invalid.Issues.Single().Code);

        var mismatch = await OperationContentValidation.ValidateAsync(contract with { MediaType = otherMediaType }, envelope, formats, default);
        var issue = mismatch.Issues.Single();
        Assert.AreEqual("operation_content_boundary_invalid", issue.Code);
        Assert.AreEqual("/content", issue.Path);
    }

    private static SchemaBindingSnapshot XmlSnapshot(string xsd)
    {
        var schema = JsonSerializer.SerializeToElement(xsd);
        return new("operation.content", BuiltinXmlSchemaFormatHandler.Format, BuiltinXmlSchemaFormatHandler.Dialect,
            schema, JsonSchemaSelection.DefinitionHash(BuiltinXmlSchemaFormatHandler.Format, BuiltinXmlSchemaFormatHandler.Dialect, schema));
    }
}
