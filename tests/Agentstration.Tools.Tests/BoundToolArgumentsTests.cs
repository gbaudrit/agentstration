using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Tools.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class BoundToolArgumentsTests
{
    [TestMethod]
    public void EquivalentRecallUsesTheResourceFromEachAdmission()
    {
        var source = Json("""
            { "type":"object","properties":{"storeUid":{"type":"string","format":"uuid"},"query":{"type":"string"}},
              "required":["storeUid","query"],"additionalProperties":false }
            """);
        ToolResourceInput[] mapping = [new("/storeUid", "target", "Store")];
        var first = Store("incidents");
        var second = Store("procedures");
        var input = Json(""" { "query":"on call" } """);
        var schema = BoundToolArguments.PublicSchema(source, mapping);
        Assert.IsFalse(schema.GetProperty("properties").TryGetProperty("storeUid", out _));
        Assert.AreEqual(first.Uid, BoundToolArguments.Bind(input, source, mapping, Roles(first)).GetProperty("storeUid").GetGuid());
        Assert.AreEqual(second.Uid, BoundToolArguments.Bind(input, source, mapping, Roles(second)).GetProperty("storeUid").GetGuid());

        var forged = JsonSerializer.SerializeToElement(new { storeUid = second.Uid, query = "on call" });
        var exception = Assert.ThrowsExactly<ToolDefinitionValidationException>(() => BoundToolArguments.Bind(forged, source, mapping, Roles(first)));
        Assert.AreEqual("tool_definition_fixed_argument_override", exception.Code);
        foreach (var invalid in new[]
        {
            Json(""" { "query":"on call", "query":"other" } """),
            Json(""" { "query":"on call", "storeUid":"one", "storeUid":"two" } """),
            Json(""" { "query":"on call", "StoreUID":"other" } """)
        })
            Assert.ThrowsExactly<ToolDefinitionValidationException>(() => BoundToolArguments.Bind(invalid, source, mapping, Roles(first)));
        Assert.ThrowsExactly<ToolDefinitionValidationException>(() => BoundToolArguments.Bind(input, source, mapping, Roles(first with { Uid = Guid.Empty })));
    }

    [TestMethod]
    public void AResourceOfTheSameKindDoesNotSatisfyAnotherRole()
    {
        var source = Json("""
            { "type":"object","properties":{"origin":{"type":"string"},"destination":{"type":"string"}},
              "required":["origin","destination"],"additionalProperties":false }
            """);
        ToolResourceInput[] mapping = [new("/origin", "source", "Store"), new("/destination", "target", "Store")];
        var first = Store("source");
        var second = Store("target");
        var input = Json("{}");
        var roles = Roles(second);
        Assert.ThrowsExactly<ToolDefinitionValidationException>(() => BoundToolArguments.Bind(input, source, mapping, roles));
        roles["source"] = first;
        var resolved = BoundToolArguments.Bind(input, source, mapping, roles);
        Assert.AreEqual(first.Uid, resolved.GetProperty("origin").GetGuid());
        Assert.AreEqual(second.Uid, resolved.GetProperty("destination").GetGuid());
        roles["source"] = first with { Address = new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Storage", "similar") };
        Assert.ThrowsExactly<ToolDefinitionValidationException>(() => BoundToolArguments.Bind(input, source, mapping, roles));
    }

    private static Dictionary<string, ToolBoundResource> Roles(ToolBoundResource target) =>
        new(StringComparer.Ordinal) { ["target"] = target };

    private static ToolBoundResource Store(string name) =>
        new(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Store", name), Guid.NewGuid());

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
