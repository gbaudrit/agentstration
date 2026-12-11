using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Builtins;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Schemas;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class XmlMappingTests
{
    [TestMethod]
    public async Task GenericMappingHasNoFeedSpecificRulesAndRejectsLimitsAndInvalidConversions()
    {
        var function = new XmlToJsonFunction();
        var rules = JsonSerializer.Deserialize<JsonElement>("""
            {"root":{"path":"/catalog","type":"object","fields":{"entries":{"path":"entry","type":"array","fields":{"id":{"path":"@id","type":"string"},"note":{"path":"note","type":"string","optional":true},"when":{"path":"when","type":"dateTime","optional":true}}}}}}
            """);
        var result = await function.ExecuteAsync(JsonSerializer.SerializeToElement(new { value = "<catalog><entry id='opaque'><note /></entry></catalog>", rules }), default);
        Assert.AreEqual("opaque", result.GetProperty("entries")[0].GetProperty("id").GetString());
        Assert.AreEqual("", result.GetProperty("entries")[0].GetProperty("note").GetString());
        Assert.IsFalse(result.GetProperty("entries")[0].TryGetProperty("when", out _));
        foreach (var xml in new[] { "<catalog><entry id='x'><when>2026-11-17T10:30:00</when></entry></catalog>", new string('x', 65_537) })
            await Assert.ThrowsExactlyAsync<TransformationFunctionException>(async () => await function.ExecuteAsync(JsonSerializer.SerializeToElement(new { value = xml, rules }), default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await function.ExecuteAsync(JsonSerializer.SerializeToElement(new { value = "<catalog />", rules }), cancelled.Token));
        var scanRules = JsonSerializer.SerializeToElement(new
        {
            root = new
            {
                path = "/catalog",
                type = "object",
                fields = Enumerable.Range(0, 100).ToDictionary(i => "field" + i, _ => new { path = "absent", type = "string", optional = true })
            }
        });
        var excessiveScan = JsonSerializer.SerializeToElement(new { value = "<catalog>" + string.Concat(Enumerable.Repeat("<unrelated />", 4000)) + "</catalog>", rules = scanRules });
        Assert.AreEqual("xml_mapping_limit", (await Assert.ThrowsExactlyAsync<DataContractException>(async () => await function.ExecuteAsync(excessiveScan, default))).Code);
        var provider = new TransformationSchemaFormatHandler();
        var changed = ReadMapping();
        changed["rules"]!["root"]!["type"] = 42;
        Assert.IsFalse((await provider.ValidateDefinitionAsync(JsonSerializer.SerializeToElement(changed), null, default)).IsValid);
    }

    [TestMethod]
    [DataRow("channel/title/title", "xml_path_missing")]
    [DataRow("channel/item/title", "xml_path_ambiguous")]
    [DataRow("channel/absent", "xml_path_missing")]
    [DataRow("channel/title[1]", "xml_path_invalid")]
    [DataRow("//title", "xml_path_invalid")]
    [DataRow("channel/unknown:title", "xml_namespace_invalid")]
    [DataRow("channel/", "xml_path_invalid")]
    public async Task MappingRejectsUnsupportedMissingAndAmbiguousPaths(string path, string code)
    {
        var rules = ReadMapping()["rules"]!;
        rules["root"]!["fields"]!["title"]!["path"] = path;
        const string feed = """
            <rss version="2.0" xmlns:dc="http://purl.org/dc/elements/1.1/">
              <channel><title>Synthetic feed</title><link>https://example.test/news</link><description>Fixture</description>
                <item><title>Item 0</title></item><item><title>Item 1</title></item>
              </channel>
            </rss>
            """;
        var input = JsonSerializer.SerializeToElement(new { value = feed, rules });
        var error = await Assert.ThrowsExactlyAsync<TransformationFunctionException>(async () => await new XmlToJsonFunction().ExecuteAsync(input, default));
        Assert.AreEqual(code, error.Code);
    }

    private static JsonNode ReadMapping()
    {
        var manifest = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "RssProfiles", "03-rss-2-0-mapping.yaml"));
        var content = ResourceManifestSerializer.FromYaml<BootstrapResourceDocument>(manifest).Definition.GetProperty("content");
        return JsonNode.Parse(content.GetRawText())!;
    }
}
