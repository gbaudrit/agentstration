using System.Text.Json;
using Agentstration.Schemas;

namespace Agentstration.Schemas.Tests;

[TestClass]
public sealed class CsdlJsonFormatTests
{
    private static readonly JsonElement Definition = Read("""
        {
          "$Version":"4.01","$EntityContainer":"Fixture.Container",
          "Fixture":{
            "Entry":{"$Kind":"EntityType","$Key":["Id"],"Id":{"$Type":"Edm.Guid"}},
            "Container":{"$Kind":"EntityContainer","Entries":{"$Collection":true,"$Type":"Fixture.Entry"}}
          }
        }
        """);

    [TestMethod]
    public async Task ValidatesCsdlDefinitionWithoutAdvertisingInstanceValidation()
    {
        var handler = new BuiltinCsdlJsonFormatHandler();
        Assert.AreEqual("csdl-json", handler.Descriptor.Format);
        Assert.IsFalse(handler.Descriptor.Capabilities.HasFlag(SchemaFormatCapabilities.ValidateInstance));
        Assert.IsTrue((await handler.ValidateDefinitionAsync(Definition, "4.01", default)).IsValid);
        var unsupported = await handler.ValidateDefinitionAsync(Definition, "4.0", default);
        Assert.AreEqual("csdl_dialect_unsupported", unsupported.Issues.Single().Code);
    }

    [TestMethod]
    public async Task FailsClosedOnExternalReferencesAndDuplicateNames()
    {
        var handler = new BuiltinCsdlJsonFormatHandler();
        var reference = Read("""{"$Version":"4.01","$Reference":{"https://example.test/model":{}}}""");
        Assert.AreEqual("csdl_external_reference_unsupported",
            (await handler.ValidateDefinitionAsync(reference, "4.01", default)).Issues.Single().Code);
        var duplicate = Read("""{"$Version":"4.01","$Version":"4.01"}""");
        Assert.AreEqual("csdl_invalid_shape",
            (await handler.ValidateDefinitionAsync(duplicate, "4.01", default)).Issues.Single().Code);
    }

    private static JsonElement Read(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
