using System.Text.Json;
using Agentstration.Schemas;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.Schemas;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class SchemaConsoleTests
{
    private static string OpenFormatSelector(IRenderedComponent<SchemaEditor> page)
    {
        page.Find("[data-testid=schema-display-name]").Input("Keep this draft");
        page.Find("[data-wizard-step=configuration]").Click();
        var format = page.FindAll("select").Single(select => select.GetAttribute("value") == SchemaFormatIds.JsonSchema);
        return $"select[id='{format.Id}']";
    }

    [TestMethod]
    [DataRow("en-US", "Select a value")]
    [DataRow("fr-FR", "Sélectionner une valeur")]
    public void FormatAndDialectHaveOneEmptyChoiceBeforeAndAfterClearing(string culture, string prompt)
    {
        using var language = new TestCultureScope(culture);
        var client = new SchemaClientStub([]);
        using var context = Context(client);
        var page = context.Render<SchemaEditor>();
        var format = OpenFormatSelector(page);
        Assert.AreEqual("true", page.Find("[data-testid=schema-visual-mode]").GetAttribute("aria-selected"));
        Assert.AreEqual("false", page.Find("[data-testid=schema-definition-source-mode]").GetAttribute("aria-selected"));
        page.Find(format).Change("demo");
        var dialect = $"select[id='{page.Find("select[value=v1]").Id}']";
        void AssertEmptyChoices()
        {
            foreach (var selector in new[] { format, dialect })
            {
                var empty = page.FindAll($"{selector} option[value='']").Single();
                Assert.AreEqual(prompt, empty.TextContent);
                Assert.IsFalse(empty.HasAttribute("disabled"));
            }
        }

        AssertEmptyChoices();
        page.Find(dialect).Change("v2");
        page.Find(format).Change(string.Empty);
        Assert.AreEqual("true", page.Find("[data-testid=schema-definition-source-mode]").GetAttribute("aria-selected"));
        AssertEmptyChoices();
        Assert.IsNotEmpty(page.Find(format).Closest(".form-field")!.QuerySelector(".form-field-messages")!.TextContent.Trim());
        page.Find(format).Change("demo");
        Assert.AreEqual("v2", page.Find(dialect).GetAttribute("value"));
        page.Find(dialect).Change(string.Empty);
        Assert.IsNull(page.FindComponent<SchemaDocumentEditor>().Instance.Dialect);
        AssertEmptyChoices();
        Assert.IsNull(client.Created);
    }

    [TestMethod]
    public async Task ReselectingTheSameFormatValidatesAndSavesTheChosenDialect()
    {
        var client = new SchemaClientStub([]);
        using var context = Context(client);
        var page = context.Render<SchemaEditor>();
        var format = OpenFormatSelector(page);
        page.Find(format).Change("demo");
        page.Find("select[value=v1]").Change("v2");
        Assert.AreEqual("v2", client.LastValidation?.Dialect);

        await page.Find(format).ParentElement!.QuerySelector(".field-clear")!.ClickAsync(new());
        Assert.IsEmpty(page.FindAll(".schema-validation-result"));
        page.Find(format).Change("demo");
        Assert.AreEqual("v2", page.FindComponent<SchemaDocumentEditor>().Instance.Dialect);
        Assert.AreEqual("v2", client.LastValidation?.Dialect);
        await page.Find("[data-testid=schema-save]").ClickAsync(new());

        Assert.IsNotNull(client.Created);
        Assert.AreEqual("demo", client.Created.Properties.Format);
        Assert.AreEqual("v2", client.Created.Properties.Dialect);
        Assert.AreEqual("Keep this draft", client.Created.Properties.DisplayName);
    }

    [TestMethod]
    public async Task ClearingAnOptionalDialectUsesTheSameDefaultDuringValidationAndSave()
    {
        var client = new SchemaClientStub([]);
        using var context = Context(client);
        var page = context.Render<SchemaEditor>();
        var format = OpenFormatSelector(page);
        var dialect = page.FindAll("select").Single(select => select.GetAttribute("value") == BuiltinJsonSchemaFormatHandler.Draft202012);
        await dialect.ParentElement!.QuerySelector(".field-clear")!.ClickAsync(new());

        Assert.IsNotNull(client.LastValidation);
        Assert.IsNull(client.LastValidation.Dialect);
        Assert.HasCount(1, page.FindAll(".schema-validation-result.form-alert-success"));

        page.Find(format).ParentElement!.QuerySelector(".field-clear")!.Click();
        page.Find(format).Change(SchemaFormatIds.JsonSchema);
        Assert.IsNull(client.LastValidation.Dialect);
        Assert.IsNull(page.FindComponent<SchemaDocumentEditor>().Instance.Dialect);
        await page.Find("[data-testid=schema-save]").ClickAsync(new());
        Assert.IsNotNull(client.Created);
        Assert.IsNull(client.Created.Properties.Dialect);
    }

    [TestMethod]
    public void ClearedDialectDoesNotCarryOverToAnotherSchemaDraft()
    {
        var client = new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema)]);
        using var context = Context(client);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/schemas/new?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var page = context.Render<SchemaEditor>();
        var format = OpenFormatSelector(page);
        page.Find(format).Change("demo");
        page.Find("select[value=v1]").Change("v2");
        page.Find(format).ParentElement!.QuerySelector(".field-clear")!.Click();

        page.Render(p => p.Add(c => c.Name, "contact"));
        Assert.HasCount(1, page.FindAll("[data-testid=schema-identity-summary]"));
        page.Render(p => p.Add(c => c.Name, string.Empty));
        var nextFormat = OpenFormatSelector(page);
        page.Find(nextFormat).Change("demo");
        Assert.AreEqual("v1", page.FindComponent<SchemaDocumentEditor>().Instance.Dialect);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SwitchingToCsdlRevalidatesTheUnchangedDocumentAndShowsOnlySource(bool fromPreview)
    {
        var client = new SchemaClientStub([]);
        using var context = Context(client);
        var page = context.Render<SchemaEditor>();
        var format = OpenFormatSelector(page);
        var original = page.FindComponent<SchemaDocumentEditor>().Instance.Value;
        Assert.HasCount(1, page.FindAll(".schema-validation-result.form-alert-success"));
        if (fromPreview) page.Find("[data-testid=schema-preview-mode]").Click();

        page.Find(format).ParentElement!.QuerySelector(".field-clear")!.Click();
        Assert.IsEmpty(page.FindAll(".schema-validation-result"));
        Assert.AreEqual(SchemaFormatIds.JsonSchema, client.LastValidation?.Format);
        page.Find(format).Change(SchemaFormatIds.CsdlJson);

        Assert.IsNotNull(client.LastValidation);
        Assert.AreEqual(SchemaFormatIds.CsdlJson, client.LastValidation.Format);
        Assert.AreEqual(BuiltinCsdlJsonFormatHandler.Dialect, client.LastValidation.Dialect);
        Assert.IsTrue(JsonElement.DeepEquals(original, client.LastValidation.Definition));
        Assert.AreEqual("$.$Version", page.Find(".schema-validation-result[role=alert] code").TextContent);
        Assert.IsEmpty(page.FindAll("[data-testid=schema-visual-mode], [data-testid=schema-preview-mode]"));
        Assert.IsFalse(page.Find(".schema-definition-source").HasAttribute("hidden"));
    }

    [TestMethod]
    public async Task PendingSourceSurvivesFormatAndDialectChangesUntilApplied()
    {
        const string pending = """{"type":"object","title":"Pending"}""";
        var client = new SchemaClientStub([]);
        using var context = Context(client);
        var page = context.Render<SchemaEditor>();
        var format = OpenFormatSelector(page);
        page.Find("[data-testid=schema-definition-source-mode]").Click();
        var source = page.FindComponent<SchemaSourceEditor>();
        await page.InvokeAsync(() => source.Instance.ValueChanged.InvokeAsync(pending));

        page.Find(format).ParentElement!.QuerySelector(".field-clear")!.Click();
        page.Find(format).Change("demo");
        page.Find("select[value=v1]").Change("v2");
        await page.Find("[data-testid=schema-save]").ClickAsync(new());
        Assert.IsNull(client.Created);
        Assert.AreEqual(pending, page.FindComponent<SchemaSourceEditor>().Instance.Value);

        await page.Find("[data-testid=schema-apply-source]").ClickAsync(new());
        await page.Find("[data-testid=schema-save]").ClickAsync(new());
        Assert.IsNotNull(client.Created);
        Assert.AreEqual("Pending", client.Created.Properties.Content.GetProperty("title").GetString());
    }

    [TestMethod]
    public async Task NumericEnumsKeepTheirTypesInSourceAfterReselectingJsonSchema()
    {
        const string definition = """{"type":"object","properties":{"port":{"type":"integer","enum":[1,2]}}}""";
        var client = new SchemaClientStub([]);
        using var context = Context(client);
        var page = context.Render<SchemaEditor>();
        var format = OpenFormatSelector(page);
        page.Find("[data-testid=schema-definition-source-mode]").Click();
        var source = page.FindComponent<SchemaSourceEditor>();
        await page.InvokeAsync(() => source.Instance.ValueChanged.InvokeAsync(definition));
        await page.Find("[data-testid=schema-apply-source]").ClickAsync(new());
        Assert.IsEmpty(page.FindAll("[data-testid=schema-visual-mode]"));

        page.Find(format).ParentElement!.QuerySelector(".field-clear")!.Click();
        page.Find(format).Change(SchemaFormatIds.JsonSchema);
        Assert.IsEmpty(page.FindAll("[data-testid=schema-visual-mode]"));
        Assert.HasCount(1, page.FindAll(".schema-validation-result.form-alert-success"));

        await page.Find("[data-testid=schema-save]").ClickAsync(new());
        Assert.IsNotNull(client.Created);
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(definition), client.Created.Properties.Content));
    }

    [TestMethod]
    public void LateDefinitionValidationCannotReplaceTheCurrentDialectResult()
    {
        using var context = Context(new SchemaClientStub([]));
        var old = new TaskCompletionSource<SchemaFormatValidationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = new SchemaFormatValidationResult([new("$", "demo_invalid", "Invalid for v2")]);
        var editor = context.Render<SchemaDocumentEditor>(p => p
            .Add(c => c.Format, "demo")
            .Add(c => c.Dialect, "v1")
            .Add(c => c.Value, JsonSerializer.SerializeToElement(new { }))
            .Add(c => c.DefinitionValidator, request => request.Dialect == "v1" ? old.Task : Task.FromResult(current)));
        editor.Render(p => p.Add(c => c.Dialect, "v2"));
        Assert.Contains("Invalid for v2", editor.Find(".schema-validation-result").TextContent);

        var renders = editor.RenderCount;
        old.SetResult(SchemaFormatValidationResult.Valid);
        editor.WaitForState(() => editor.RenderCount > renders);
        Assert.Contains("Invalid for v2", editor.Find(".schema-validation-result").TextContent);
    }
}
