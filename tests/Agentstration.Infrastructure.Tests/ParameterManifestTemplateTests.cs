using System.Text.Json;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class ParameterManifestTemplateTests
{
    private readonly ParameterManifestDefinitionValidator validator = new();

    [TestMethod]
    [DataRow("string", ResourceManifestBindingKind.Text, "\"Title\"")]
    [DataRow("integer", ResourceManifestBindingKind.WholeNumber, "42")]
    [DataRow("number", ResourceManifestBindingKind.DecimalNumber, "2.5")]
    [DataRow("boolean", ResourceManifestBindingKind.Logical, "true")]
    public void RequiredValueAcceptsOnlyTheMatchingScalarSlot(string valueType, ResourceManifestBindingKind kind, string literal)
    {
        var template = Template(valueType);
        Assert.IsEmpty(validator.ValidateTemplate(template, [Use("/value", kind)]));
        Assert.IsNotEmpty(validator.Validate(template));

        using var value = JsonDocument.Parse(literal);
        var resolved = JsonSerializer.SerializeToElement(new { displayName = "Caption", valueType, value = value.RootElement });
        Assert.IsEmpty(validator.Validate(resolved));
    }

    [TestMethod]
    [DataRow("/description", "string", ResourceManifestBindingKind.Text, true, "Caption")]
    [DataRow("/value", "string", ResourceManifestBindingKind.WholeNumber, true, "Caption")]
    [DataRow("/value", "string", ResourceManifestBindingKind.SecretReference, true, "Caption")]
    [DataRow("/value", "string", ResourceManifestBindingKind.Text, false, "Caption")]
    [DataRow("/value", "array", ResourceManifestBindingKind.Text, true, "Caption")]
    [DataRow("/value", "string", ResourceManifestBindingKind.Text, true, "")]
    public void RejectsUnsupportedSlotsAndInvalidNativeFields(
        string path, string valueType, ResourceManifestBindingKind kind, bool required, string displayName)
    {
        var issues = validator.ValidateTemplate(Template(valueType, displayName), [Use(path, kind, required)]);
        Assert.AreEqual("parameter_definition_invalid", issues.Single().Code);
    }

    [TestMethod]
    public async Task CataloguePreparesThePinnedParameterTemplateWithoutChangingItsAuthoredValue()
    {
        var manifest = new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = ParameterResourceKinds.Parameter,
            metadata = new { name = "caption" },
            bindings = new[] { new ResourceManifestBindingSlot { Name = "caption", Kind = ResourceManifestBindingKind.Text } },
            definition = Template("string")
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web);
        using var json = JsonDocument.Parse(bytes);
        var entry = new ResourceManifestCatalogEntry
        {
            Identity = new(ParameterResourceKinds.Parameter, ResourceNamespace.Default, "caption", "1.0.0"),
            Path = "caption.json",
            ContentDigest = ResourceManifestCatalogReader.Digest(bytes),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(json.RootElement)
        };
        var pin = new ResourceManifestCatalogPin(new("local", "parameters"), ResourceManifestCatalogReader.Digest("fixture index"u8));

        var reader = new ResourceManifestCatalogReader([validator]);
        var actual = reader.ReadManifest(pin, entry, bytes);
        var target = ResourceScopeRef.Workspace(Guid.Parse("9b10b80f-3404-487e-883a-7fd3ab5067f0"));
        var prepared = await new ResourceManifestBindingPreparer(reader).PrepareAsync(actual, target,
            [new("caption", new(Literal: JsonSerializer.SerializeToElement("Profile caption")))],
            [new("caption", new(Literal: JsonSerializer.SerializeToElement("Operator caption")))], default);

        Assert.AreEqual(entry.ContentDigest, actual.Entry.ContentDigest);
        Assert.AreEqual(entry.CanonicalDigest, actual.Entry.CanonicalDigest);
        Assert.AreEqual("/value", actual.BindingUses.Single().Path);
        Assert.AreEqual("caption", actual.BindingUses.Single().Slot.Name);
        Assert.AreEqual("caption", actual.Manifest.GetProperty("definition").GetProperty("value").GetProperty("binding").GetString());
        Assert.AreEqual("Operator caption", prepared.Document.Definition.GetProperty("value").GetString());
        Assert.IsEmpty(validator.Validate(prepared.Document.Definition));
        Assert.AreEqual(target, prepared.Target.ScopeRef);
        Assert.AreNotEqual(entry.CanonicalDigest, prepared.EvidenceDigest);
    }

    private static JsonElement Template(string valueType, string displayName = "Caption") =>
        JsonSerializer.SerializeToElement(new { displayName, valueType, value = new { binding = "caption" } });

    private static ResourceManifestBindingUse Use(string path, ResourceManifestBindingKind kind, bool required = true) =>
        new(path, new ResourceManifestBindingSlot { Name = "caption", Kind = kind, Required = required });
}
