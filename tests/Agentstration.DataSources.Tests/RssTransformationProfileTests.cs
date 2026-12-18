using System.Text.Json;
using Agentstration.Functions;
using Agentstration.Functions.Builtins;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Schemas;

namespace Agentstration.DataSources.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class RssTransformationProfileTests
{
    [TestMethod]
    public async Task PermissiveRssProfileTransformsLargeImagesAndItemsWithoutGuidsOrTitles()
    {
        const string xml = """
            <rss version="2.0"><channel>
              <generator>Fixture</generator><title>Feed</title><link>https://example.test/</link><description>Feed description</description>
              <image><url>https://example.test/logo.png</url><title>Logo</title><link>https://example.test/</link><width>256</width><height>256</height></image>
              <item><description>Body without title or GUID</description></item>
              <item><title>Headline without description or GUID</title></item>
            </channel></rss>
            """;
        var inputSchema = ReadProfileContent("01-rss-2-0-xml.yaml");
        var rules = ReadProfileContent("03-rss-2-0-mapping.yaml").GetProperty("rules");
        var outputSchema = ReadProfileContent("02-rss-2-0-json.yaml");

        var inputValidation = await new BuiltinXmlSchemaFormatHandler().ValidateInstanceAsync(
            inputSchema, JsonSerializer.SerializeToElement(xml), BuiltinXmlSchemaFormatHandler.Dialect, default);
        Assert.IsTrue(inputValidation.IsValid, string.Join(", ", inputValidation.Issues.Select(issue => issue.Code)));
        var result = await new XmlToJsonFunction().ExecuteAsync(JsonSerializer.SerializeToElement(new { value = xml, rules }), default);
        TransformationFunctionService.ValidateValue(outputSchema, result, "function-output");

        var items = result.GetProperty("items");
        Assert.AreEqual(2, items.GetArrayLength());
        Assert.AreEqual("Body without title or GUID", items[0].GetProperty("description").GetString());
        Assert.IsFalse(items[0].TryGetProperty("title", out _));
        Assert.IsFalse(items[0].TryGetProperty("guid", out _));
        Assert.AreEqual("Headline without description or GUID", items[1].GetProperty("title").GetString());
        Assert.IsFalse(items[1].TryGetProperty("description", out _));
        Assert.IsFalse(items[1].TryGetProperty("guid", out _));
    }

    private static JsonElement ReadProfileContent(string fileName)
    {
        var manifest = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "RssProfiles", fileName));
        return ResourceManifestSerializer.FromYaml<BootstrapResourceDocument>(manifest).Definition.GetProperty("content");
    }
}
