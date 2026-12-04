using System.Text.Json;
using Agentstration.Schemas;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.Schemas;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class SchemaConsoleTests
{
    [TestMethod]
    public void EditingAPreviewDoesNotModifyTheResourceDefinitionOrItsEditContext()
    {
        using var context = Context(new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema,
            """{"type":"object","properties":{"id":{"type":"string","format":"uuid"}}}""")]));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        var form = rendered.FindComponent<ResourceDefinitionForm>().Instance.EditContext;
        var original = rendered.FindComponent<SchemaDocumentEditor>().Instance.Value.GetRawText();
        rendered.Find("[data-testid='schema-preview-mode']").Click();
        rendered.Find("[data-testid='schema-instance-preview'] input").Input("123e4567-e89b-12d3-a456-426614174000");

        Assert.IsFalse(form.IsModified());
        Assert.IsFalse(rendered.FindComponent<ConsoleResourceDetailsTemplate>().Instance.HasDraft);
        Assert.AreEqual(original, rendered.FindComponent<SchemaDocumentEditor>().Instance.Value.GetRawText());
    }

    [TestMethod]
    [DataRow("en-US", "Validate instance", "sample instance is valid", "declared format", "This definition cannot be edited in the visual editor. Edit it as JSON, then use Preview to enter and validate sample data.")]
    [DataRow("fr-FR", "Valider l’instance", "L’exemple est valide", "format déclaré", "Cette définition n’est pas modifiable dans l’éditeur graphique. Modifiez-la en JSON, puis utilisez l’onglet « Aperçu » pour saisir et valider un exemple de données.")]
    public void InstancePreviewUsesTheRealUuidValidatorAndDiscardsStaleResults(string locale, string validate, string success, string failure, string sourceHint)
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
        var sourceNote = editor.Find("[data-testid='schema-source-only']");
        Assert.AreEqual(sourceHint, sourceNote.TextContent.Trim());
        Assert.IsFalse(sourceNote.ClassList.Contains("inline-warning"));
        Assert.IsNull(sourceNote.GetAttribute("role"));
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
