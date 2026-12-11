using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Schemas.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class SchemaResourceManifestTests
{
    [TestMethod]
    public void SchemaNativeContentRoundTripsThroughJsonAndYamlManifests()
    {
        var resource = new SchemaResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SchemaResourceKinds.Schema,
            Metadata = new() { Name = "manifest" },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new()
            {
                DisplayName = "Contact",
                Format = SchemaFormatIds.JsonSchema,
                Dialect = BuiltinJsonSchemaFormatHandler.Draft202012,
                Content = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"enabled":{"type":"boolean"}}}""")
            }
        };

        var json = ResourceManifestSerializer.ToJson(resource);
        var fromJson = ResourceManifestSerializer.FromJsonStrict<SchemaResource>(json);
        var yaml = ResourceManifestSerializer.ToYaml(resource);
        var fromYaml = ResourceManifestSerializer.FromYaml<SchemaResource>(yaml);

        Assert.AreEqual("boolean", fromJson.Definition.Content.GetProperty("properties")
            .GetProperty("enabled").GetProperty("type").GetString());
        Assert.AreEqual(fromJson.Definition.Content.GetRawText(), fromYaml.Definition.Content.GetRawText());
        Assert.AreEqual(resource.Definition.Format, fromYaml.Definition.Format);
        Assert.AreEqual(resource.Definition.Dialect, fromYaml.Definition.Dialect);
    }

}
