using System.Text.Json;
using Agentstration.Schemas;
using Agentstration.Web.Components.Schemas;
using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class SchemaConsoleTests
{
    [TestMethod]
    [DataRow("en-US", "Validate instance", "sample instance is valid", "declared format")]
    [DataRow("fr-FR", "Valider l’instance", "L’exemple est valide", "format déclaré")]
    public void InstancePreviewUsesTheRealUuidValidatorAndDiscardsStaleResults(string locale, string validate, string success, string failure)
    {
        using var culture = new TestCultureScope(locale);
        using var context = Context(new SchemaClientStub([]));
        var handler = new BuiltinJsonSchemaFormatHandler();
        var definition = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"id":{"type":["string","null"],"format":"uuid"}}}""");
        var calls = 0;
        var editor = context.Render<SchemaDocumentEditor>(parameters => parameters
            .Add(value => value.Value, definition)
            .Add(value => value.DefinitionValidator, async request => await handler.ValidateDefinitionAsync(request.Definition, request.Dialect, default))
            .Add(value => value.InstanceValidator, async request =>
            {
                calls++;
                return await handler.ValidateInstanceAsync(request.Definition, request.Instance, request.Dialect, default);
            }));

        Assert.HasCount(1, editor.FindAll("[data-testid='schema-source-only']"));
        editor.Find("[data-testid='schema-preview-mode']").Click();
        Assert.IsEmpty(editor.FindAll("[data-testid='schema-source-only']"));
        var preview = editor.Find("[data-testid='schema-instance-preview']");
        var button = preview.QuerySelector(".form-actions button")!;
        Assert.AreEqual(validate, button.TextContent.Trim());
        preview.QuerySelector("select")!.Change("0");
        preview.QuerySelector("input")!.Input("123e4567-e89b-12d3-a456-426614174000");
        button.Click();
        editor.WaitForAssertion(() => Assert.Contains(success, preview.QuerySelector(".schema-validation-result")!.TextContent));

        preview.QuerySelector("input")!.Input("bad");
        Assert.IsNull(preview.QuerySelector(".form-alert-success"));
        button.Click();
        editor.WaitForAssertion(() => Assert.Contains(failure, preview.QuerySelector(".schema-validation-result")!.TextContent));
        editor.Find("[data-testid='schema-instance-preview'] [data-testid='schema-raw-mode']").Click();
        preview.QuerySelector("textarea")!.Input("not-json");
        button = editor.Find("[data-testid='schema-instance-preview'] .form-actions button");
        Assert.IsTrue(button.HasAttribute("disabled"));
        button.Click();
        Assert.AreEqual(2, calls);
    }
}
