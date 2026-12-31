using System.Text.Json;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.Schemas;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed partial class SchemaConsoleTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(
        Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));

    [TestMethod]
    public void LibraryShowsScopeNamespaceAndFormatForDrafts()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = Context(new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema)])).WithResourceListContext();

        var rendered = context.Render<Agentstration.Web.Components.Pages.Schemas>();

        rendered.WaitForAssertion(() =>
        {
            Assert.HasCount(1, rendered.FindAll("[data-testid='schema-row']"));
            StringAssert.Contains(rendered.Markup, "shared.contracts/contact");
            StringAssert.Contains(rendered.Markup, SchemaFormatIds.JsonSchema);
            StringAssert.Contains(rendered.Markup, Scope.Value);
            StringAssert.Contains(rendered.Find("[data-testid='schema-details-link']").GetAttribute("href"), "/schemas/contact");
            Assert.HasCount(4, rendered.FindAll("[data-testid='schema-row'] td"));
            Assert.AreEqual("W", rendered.Find(".scope-letter").TextContent);
            Assert.AreEqual("Generation", rendered.Find(".collection-version-label").TextContent);
            Assert.AreEqual("2", rendered.Find(".collection-version code").TextContent);
            Assert.HasCount(0, rendered.FindAll("[data-testid='schema-row'] .text-button"));
        });
    }

    [TestMethod]
    public void CreationDerivesTechnicalNameFromDisplayName()
    {
        using var context = Context(new SchemaClientStub([]));

        var rendered = context.Render<SchemaEditor>();

        rendered.Find("[data-testid='schema-display-name']").Input("Customer address");

        Assert.AreEqual("customer-address", rendered.Find("[data-testid='schema-name']").GetAttribute("value"));
    }

    [TestMethod]
    public void DetailsSeparateDefinitionDesignerAndYamlTabs()
    {
        using var context = Context(new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema)]));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");

        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));
        var strings = context.Services.GetRequiredService<IStringLocalizer<SchemasStrings>>();

        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll("[data-testid='schema-identity-summary']")));
        Assert.HasCount(1, rendered.FindAll("[data-testid='schema-editor'] .resource-icon svg"));
        CollectionAssert.AreEqual(
            new[] { strings["Tab.Overview"].Value, strings["Identity"].Value, strings["Configuration"].Value, strings["Tab.Versions"].Value, "Access", strings["Tab.Yaml"].Value },
            rendered.FindAll(".resource-navigation-rail [data-resource-section]").Select(tab => tab.TextContent.Trim()).ToArray());

        DataSourceScreenTestSupport.Select(rendered, "definition/identity");
        Assert.HasCount(1, rendered.FindAll("[data-testid='schema-definition']"));
        Assert.HasCount(0, rendered.FindAll("[data-testid='schema-visual-editor']"));

        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        Assert.HasCount(1, rendered.FindAll("[data-testid='schema-designer']"));
        Assert.HasCount(1, rendered.FindAll("[data-testid='schema-visual-editor']"));
        Assert.HasCount(1, rendered.FindAll("[data-testid='schema-preview-mode']"));

        rendered.Find("[data-testid='schema-definition-source-mode']").Click();
        Assert.HasCount(1, rendered.FindAll("[data-testid='schema-source-editor']"));
        rendered.Find("[data-testid='schema-preview-mode']").Click();
        Assert.HasCount(1, rendered.FindAll("[data-testid='schema-source-editor']"));
        Assert.IsTrue(rendered.Find(".schema-definition-source").HasAttribute("hidden"));

        DataSourceScreenTestSupport.Select(rendered, "yaml");
        var yamlEditor = rendered.Find("[data-testid='schema-yaml-source']");
        var yaml = yamlEditor.GetAttribute("value") ?? yamlEditor.TextContent;
        StringAssert.Contains(yaml, "kind: Schema");
        StringAssert.Contains(yaml, "name: contact");
    }

    [TestMethod]
    public void VersionsTabPublishesTheRequestedImmutableVersion()
    {
        var client = new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema)]);
        using var context = Context(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        DataSourceScreenTestSupport.Select(rendered, "versions");
        rendered.Find("[data-testid='schema-publish-version']").Change("2.1.0");
        rendered.Find("[data-testid='schema-publish']").Click();

        rendered.WaitForAssertion(() => Assert.AreEqual("2.1.0", client.PublishedVersion));
        var versionLink = rendered.WaitForElement("[data-testid='schema-version-link']");
        var href = versionLink.GetAttribute("href");
        StringAssert.Contains(href, "version=2.1.0#versions");
        versionLink.Click();
        rendered.WaitForAssertion(() =>
        {
            Assert.AreEqual("2.1.0", client.RequestedVersion);
            var editor = rendered.FindComponent<SchemaDocumentEditor>();
            Assert.IsTrue(editor.Instance.ReadOnly);
            StringAssert.Contains(editor.Instance.Value.GetRawText(), "object");
            Assert.HasCount(0, rendered.FindAll("[data-testid='schema-add-property']"));
            Assert.IsTrue(rendered.Find("[data-testid='schema-publish-version']").GetAttribute("aria-describedby") == "schema-version-help");
        });
    }

    [TestMethod]
    public void YamlTabUpdatesTheDraftThroughTheSameConcurrencyAwareClient()
    {
        var client = new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema)]);
        using var context = Context(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        DataSourceScreenTestSupport.Select(rendered, "yaml");
        var editor = rendered.Find("[data-testid='schema-yaml-source']");
        var yaml = editor.GetAttribute("value") ?? editor.TextContent;
        editor.Input(yaml.Replace("displayName: Contact", "displayName: Updated contact", StringComparison.Ordinal));
        rendered.Find("[data-testid='schema-yaml-save']").Click();

        rendered.WaitForAssertion(() => Assert.AreEqual("Updated contact", client.UpdatedProperties?.DisplayName));
    }

    [TestMethod]
    public async Task ClearedSchemaFormatCanBeReselectedAndSavedWithoutLosingTheDraft()
    {
        var client = new SchemaClientStub([]);
        using var context = Context(client);
        var page = context.Render<SchemaEditor>();
        page.Find("[data-testid=schema-display-name]").Input("Keep this draft");
        page.Find("[data-wizard-step=configuration]").Click();
        page.Find("[data-testid=schema-add-property]").Click();
        var format = page.FindAll("select").Single(select => select.GetAttribute("value") == SchemaFormatIds.JsonSchema);
        var id = format.Id;
        await format.ParentElement!.QuerySelector(".field-clear")!.ClickAsync(new());
        await page.Find("[data-testid=schema-save]").ClickAsync(new());

        page.WaitForAssertion(() =>
        {
            Assert.IsNull(client.Created);
            Assert.IsFalse(page.Find($"select[id='{id}']").HasAttribute("disabled"));
            Assert.IsNotEmpty(page.Find($"[id='{id}-messages']").TextContent.Trim());
            Assert.IsEmpty(page.FindAll(".form-alert-warning"));
        });
        page.Find($"select[id='{id}']").Change(SchemaFormatIds.JsonSchema);
        await page.Find("[data-testid=schema-save]").ClickAsync(new());

        Assert.IsNotNull(client.Created);
        Assert.AreEqual("Keep this draft", client.Created.Properties.DisplayName);
        Assert.AreEqual(SchemaFormatIds.JsonSchema, client.Created.Properties.Format);
        Assert.IsTrue(client.Created.Properties.Content.GetProperty("properties").TryGetProperty("field1", out _));
    }

    [TestMethod]
    public async Task ReselectingXmlAfterClearingTheFormatKeepsTheAppliedSchema()
    {
        const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="retained" type="xs:string" /></xs:schema>""";
        var client = new SchemaClientStub([]);
        using var context = Context(client);
        var page = context.Render<SchemaEditor>();
        page.Find("[data-testid=schema-display-name]").Input("XML draft");
        page.Find("[data-wizard-step=configuration]").Click();
        var id = page.FindAll("select").Single(select => select.GetAttribute("value") == SchemaFormatIds.JsonSchema).Id;
        var selector = $"select[id='{id}']";
        page.Find(selector).Change(BuiltinXmlSchemaFormatHandler.Format);
        var editor = page.FindComponent<SchemaSourceEditor>();
        await page.InvokeAsync(() => editor.Instance.ValueChanged.InvokeAsync(schema));
        await page.Find("[data-testid=schema-apply-source]").ClickAsync(new());

        await page.Find(selector).ParentElement!.QuerySelector(".field-clear")!.ClickAsync(new());
        page.Find(selector).Change(BuiltinXmlSchemaFormatHandler.Format);
        await page.Find("[data-testid=schema-save]").ClickAsync(new());

        Assert.IsNotNull(client.Created);
        Assert.AreEqual(BuiltinXmlSchemaFormatHandler.Format, client.Created.Properties.Format);
        Assert.AreEqual(schema, client.Created.Properties.Content.GetString());
    }

    [TestMethod]
    public void UnknownFormatRemainsInspectableWithExplicitDiagnostic()
    {
        using var context = Context(new SchemaClientStub([Schema("application/protobuf")]));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");

        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        rendered.WaitForAssertion(() =>
        {
            StringAssert.Contains(rendered.Markup, "application/protobuf");
            Assert.HasCount(1, rendered.FindAll(".form-alert-warning"));
        });
        DataSourceScreenTestSupport.Select(rendered, "definition/identity");
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        Assert.IsTrue(rendered.FindAll("select[disabled]").Any(input => input.GetAttribute("value") == "application/protobuf"));
        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        StringAssert.Contains(rendered.FindComponent<SchemaDocumentEditor>().Instance.Value.GetRawText(), "object");
    }

    [TestMethod]
    public void DefinitionEditorAddsAPropertyAndPreservesItForDraftSave()
    {
        var client = new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema)]);
        using var context = Context(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.Find("[data-testid='schema-add-property']").Click();
        rendered.Find("form").Submit();

        rendered.WaitForAssertion(() => Assert.IsTrue(client.UpdatedProperties?.Content
            .GetProperty("properties").TryGetProperty("field1", out _)));
    }

    [TestMethod]
    public void DefinitionEditorRenamesAPropertyAndItsRequiredReference()
    {
        const string content = "{\"type\":\"object\",\"properties\":{\"field1\":{\"type\":\"string\"}},\"required\":[\"field1\"]}";
        var client = new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema, content)]);
        using var context = Context(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.Find("[data-testid='schema-property-name']").Change("customerName");
        rendered.Find("[data-testid='field-presentation']").Change("reference");
        rendered.Find("form").Submit();

        rendered.WaitForAssertion(() =>
        {
            var updated = client.UpdatedProperties!.Content;
            Assert.IsTrue(updated.GetProperty("properties").TryGetProperty("customerName", out var customer));
            Assert.AreEqual("reference", customer.GetProperty("x-agentstration.presentation").GetString());
            Assert.IsFalse(updated.GetProperty("properties").TryGetProperty("field1", out _));
            CollectionAssert.AreEqual(new[] { "customerName" }, updated.GetProperty("required")
                .EnumerateArray().Select(value => value.GetString()).ToArray());
        });
    }

    [TestMethod]
    public void DefinitionEditorRejectsDuplicatePropertyNamesAtTheSameLevel()
    {
        const string content = "{\"type\":\"object\",\"properties\":{\"first\":{\"type\":\"string\"},\"second\":{\"type\":\"string\"}}}";
        using var context = Context(new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema, content)]));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.Find("[data-testid='schema-property-name']").Change("second");

        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll("[role='alert']")));
        var properties = rendered.FindComponent<SchemaDocumentEditor>().Instance.Value.GetProperty("properties");
        Assert.IsTrue(properties.TryGetProperty("first", out _));
        Assert.IsTrue(properties.TryGetProperty("second", out _));
    }

    [TestMethod]
    public void DefinitionEditorBuildsNestedObjectProperties()
    {
        var client = new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema)]);
        using var context = Context(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.Find("[data-testid='schema-add-property']").Click();
        rendered.Find("[data-testid='schema-property-type']").Change("object");
        rendered.Find("[data-testid='schema-property-name']").Change("address");
        rendered.Find("[data-testid='schema-add-child-property']").Click();
        rendered.Find("[data-testid='schema-property-name']").Change("city");
        rendered.Find("form").Submit();

        rendered.WaitForAssertion(() =>
        {
            var address = client.UpdatedProperties!.Content.GetProperty("properties").GetProperty("address");
            Assert.AreEqual("object", address.GetProperty("type").GetString());
            Assert.AreEqual("string", address.GetProperty("properties").GetProperty("city").GetProperty("type").GetString());
        });
    }

    [TestMethod]
    public void DefinitionEditorReordersSiblingProperties()
    {
        const string content = "{\"type\":\"object\",\"properties\":{\"first\":{\"type\":\"string\"},\"second\":{\"type\":\"number\"}}}";
        var client = new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema, content)]);
        using var context = Context(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.FindAll("[data-testid='schema-property-node']")[1].Click();
        rendered.Find("[data-testid='schema-property-move-up']").Click();
        rendered.Find("form").Submit();

        rendered.WaitForAssertion(() => CollectionAssert.AreEqual(
            new[] { "second", "first" },
            client.UpdatedProperties!.Content.GetProperty("properties").EnumerateObject().Select(value => value.Name).ToArray()));
    }

    [TestMethod]
    public void SourceEditorReceivesTheCurrentDefinition()
    {
        const string content = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"}}}";
        using var context = Context(new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema, content)]));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.Find("[data-testid='schema-definition-source-mode']").Click();

        var source = rendered.FindComponent<SchemaSourceEditor>().Instance.Value;
        StringAssert.Contains(source, "\"properties\"");
        StringAssert.Contains(source, "\"name\"");
    }

    [TestMethod]
    public void ComplexJsonSchemaUsesSourceOnlyWithoutChangingTheDocument()
    {
        const string advanced = "{\"type\":\"object\",\"oneOf\":[{\"required\":[\"email\"]},{\"required\":[\"phone\"]}]}";
        using var context = Context(new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema, advanced)]));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");

        Assert.HasCount(1, rendered.FindAll("[data-testid='schema-source-only']"));
        Assert.HasCount(0, rendered.FindAll("[data-testid='schema-visual-mode']"));
        Assert.IsTrue(JsonElement.DeepEquals(JsonDocument.Parse(advanced).RootElement,
            rendered.FindComponent<SchemaDocumentEditor>().Instance.Value));
    }

    [TestMethod]
    public async Task MalformedSourceShowsAnErrorWithoutReplacingTheCurrentDefinition()
    {
        using var context = Context(new SchemaClientStub([Schema(SchemaFormatIds.JsonSchema)]));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));

        DataSourceScreenTestSupport.Select(rendered, "definition/configuration");
        rendered.Find("[data-testid='schema-definition-source-mode']").Click();
        var sourceEditor = rendered.FindComponent<SchemaSourceEditor>();
        await rendered.InvokeAsync(() => sourceEditor.Instance.ValueChanged.InvokeAsync("not-json"));
        rendered.Find("[data-testid='schema-apply-source']").Click();

        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll("[role='alert']")));
        Assert.AreEqual("object", rendered.FindComponent<SchemaDocumentEditor>().Instance.Value
            .GetProperty("type").GetString());
    }

    [TestMethod]
    public void ClearingDescriptionPreservesSchemaContentAndUsesTheExistingSave()
    {
        using var culture = new TestCultureScope("en-US");
        var resource = Schema(SchemaFormatIds.JsonSchema) with
        {
            Definition = Schema(SchemaFormatIds.JsonSchema).Definition with { Description = "Saved description" }
        };
        var client = new SchemaClientStub([resource]);
        using var context = Context(client);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}");
        var editor = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));
        DataSourceScreenTestSupport.Select(editor, "definition/identity");
        var field = editor.Find("[data-testid=schema-definition] .form-field:has(textarea)");
        field.QuerySelector(".field-clear")!.Click();
        Assert.IsNull(client.UpdatedProperties);
        editor.Find("form").Submit();

        editor.WaitForAssertion(() => Assert.IsNotNull(client.UpdatedProperties));
        var saved = client.UpdatedProperties;
        Assert.IsNotNull(saved);
        Assert.IsNull(saved.Description);
        Assert.AreEqual("object", saved.Content.GetProperty("type").GetString());
        Assert.AreEqual(resource.Definition.Format, saved.Format);
        Assert.AreEqual(resource.Definition.Dialect, saved.Dialect);
    }

    [TestMethod]
    [DataRow("en-US", true, "Expose as function", false)]
    [DataRow("en-US", true, "Expose as function", true)]
    [DataRow("fr-FR", true, "Exposer comme fonction", false)]
    [DataRow("fr-FR", false, "Exposer comme fonction", false)]
    public async Task ExposureIsExplicitLocalizedAndUsesTheSelectedPublishedVersion(string locale, bool canWrite, string label, bool pendingPublication)
    {
        using var culture = new TestCultureScope(locale);
        var schema = Schema("xml-json-transformation");
        var client = new SchemaClientStub([schema]);
        await client.PublishAsync(Scope, schema.Namespace, schema.Name, new("1.2.3"));
        using var context = Context(client);
        var state = new ConsoleContextState(new ExposureContext(canWrite));
        await state.EnsureLoadedAsync(default);
        context.Services.AddSingleton(state);
        var functions = new ExposureClient();
        context.Services.AddSingleton<ITransformationFunctionsClient>(functions);
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo(
            $"/schemas/contact?namespace=shared.contracts&scopeRef={Uri.EscapeDataString(Scope.Value)}&version=1.2.3#versions");
        var rendered = context.Render<SchemaEditor>(parameters => parameters.Add(value => value.Name, "contact"));
        var action = rendered.WaitForElement("[data-testid=schema-expose]");
        Assert.AreEqual(label, action.TextContent);
        Assert.IsNull(functions.Request, "Inspecting a published declaration never exposes it implicitly.");
        Assert.AreEqual(!canWrite, rendered.Find("[data-testid=schema-exposure] fieldset").HasAttribute("disabled"));
        if (!canWrite) return;
        rendered.Find("[data-testid=exposure-name]").Change("catalog-conversion");
        rendered.Find("[data-testid=exposure-display-name]").Change("Catalog conversion");
        rendered.Find("[data-testid=exposure-version]").Change("2.0.0");
        rendered.Find("[data-testid=schema-exposure]").Input("typed");
        if (pendingPublication) rendered.Find(".schema-publish-card").Input("2.0.0");
        Assert.IsTrue(rendered.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!());
        action.Click();
        rendered.WaitForAssertion(() =>
        {
            Assert.IsNotNull(functions.Request);
            Assert.AreEqual(pendingPublication, rendered.FindComponent<UnsavedNavigationGuard>().Instance.HasUnsavedChanges!());
            if (!pendingPublication) StringAssert.Contains(context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri, "/transformation-functions/catalog-conversion?");
        });
        Assert.AreEqual("1.2.3", functions.Request!.Schema.Version);
        Assert.AreEqual("2.0.0", functions.Request.Version);
        Assert.AreEqual(Scope, functions.Request.ScopeRef);
        Assert.AreEqual(schema.Namespace, functions.Request.Namespace);
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public async Task NativeXmlEditorPreservesTextAndUsesTheFormatValidator(string locale)
    {
        using var culture = new TestCultureScope(locale);
        using var context = Context(new SchemaClientStub([]));
        JsonElement? saved = null;
        ValidateSchemaDefinitionRequest? validated = null;
        var initial = JsonSerializer.SerializeToElement("<schema />");
        var rendered = context.Render<SchemaDocumentEditor>(parameters => parameters
            .Add(p => p.Format, BuiltinXmlSchemaFormatHandler.Format)
            .Add(p => p.Value, initial)
            .Add(p => p.ValueChanged, value => saved = value)
            .Add(p => p.DefinitionValidator, request => { validated = request; return Task.FromResult(SchemaFormatValidationResult.Valid); }));
        var editor = rendered.FindComponent<SchemaSourceEditor>();
        Assert.AreEqual("<schema />", editor.Instance.Value);
        Assert.AreEqual("xml", editor.Instance.Language);
        await rendered.InvokeAsync(() => editor.Instance.ValueChanged.InvokeAsync("<replacement />"));
        rendered.Find("[data-testid=schema-apply-source]").Click();
        rendered.WaitForAssertion(() => Assert.AreEqual("<replacement />", saved!.Value.GetString()));
        Assert.AreEqual(JsonValueKind.String, validated!.Definition.ValueKind);
        Assert.AreEqual("<replacement />", validated.Definition.GetString());
    }

    [TestMethod]
    [DataRow("en-US", "Loading the source editor…")]
    [DataRow("fr-FR", "Chargement de l’éditeur source…")]
    public void NativeSourceEditorWaitsForTheLocalMonacoModule(string locale, string loading)
    {
        using var culture = new TestCultureScope(locale);
        using var context = Context(new SchemaClientStub([]));
        var ready = context.JSInterop.Setup<bool?>("agentstrationMonaco.ready");
        var rendered = context.Render<SchemaSourceEditor>(p => p.Add(v => v.Value, "<schema />").Add(v => v.Language, "xml"));
        Assert.Contains(loading, rendered.Markup);
        Assert.IsEmpty(rendered.FindComponents<BlazorMonaco.Editor.StandaloneCodeEditor>());
        ready.SetResult(true);
        rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindComponents<BlazorMonaco.Editor.StandaloneCodeEditor>()));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeSourceEditorKeepsSourceAvailableWhenMonacoCannotLoad(bool readOnly)
    {
        using var context = Context(new SchemaClientStub([]));
        context.JSInterop.Setup<bool?>("agentstrationMonaco.ready").SetResult(false);
        string? changed = null;
        var rendered = context.Render<SchemaSourceEditor>(p => p
            .Add(v => v.Value, "<schema />").Add(v => v.Language, "xml").Add(v => v.ReadOnly, readOnly)
            .Add(v => v.ValueChanged, value => changed = value));
        Assert.IsEmpty(rendered.FindComponents<BlazorMonaco.Editor.StandaloneCodeEditor>());
        var source = rendered.Find("textarea");
        Assert.AreEqual("<schema />", source.GetAttribute("value") ?? source.TextContent);
        Assert.AreEqual(readOnly, source.HasAttribute("readonly"));
        await source.InputAsync("<replacement />");
        Assert.AreEqual(readOnly ? null : "<replacement />", changed);
    }

    private sealed class ExposureContext(bool canWrite) : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new ConsoleContextSnapshot(
            Guid.NewGuid(), "Author", Guid.NewGuid(), "tenant", "Tenant", Scope.TargetId!.Value, "workspace", "Workspace",
            canWrite ? new HashSet<string> { "resources/read", "resources/write" } : new HashSet<string> { "resources/read" }, []));
    }

    private sealed class ExposureClient : ITransformationFunctionsClient
    {
        public ExposeTransformationSchemaRequest? Request { get; private set; }
        public Task<TransformationFunctionResource> ExposeAsync(ExposeTransformationSchemaRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new TransformationFunctionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = FunctionResourceKinds.TransformationFunction,
                ScopeRef = request.ScopeRef,
                Metadata = new() { Name = request.Name, Namespace = request.Namespace },
                Definition = new(request.DisplayName, [])
            });
        }
        public Task<IReadOnlyList<TransformationFunctionResource>> ListAsync(ResourceScopeRef? scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<FunctionKindResource>> ListKindsAsync(ResourceScopeRef? scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<NativeFunctionDescriptor>> ImplementationsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<FunctionChoice>> ChoicesAsync(ResourceScopeRef scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<ResourceSnapshot<TransformationFunctionResource>> GetAsync(FunctionReference reference, CancellationToken ct) => throw new NotSupportedException();
        public Task<ResourceSnapshot<FunctionKindResource>> GetKindAsync(FunctionReference reference, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveAsync(TransformationFunctionResource resource, string? etag, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveKindAsync(FunctionKindResource resource, string? etag, CancellationToken ct) => throw new NotSupportedException();
    }

    private static BunitContext Context(ISchemasClient client)
    {
        var context = new BunitContext().WithCollectionPresentation();
        var navigation = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        navigation.Setup<string>("navigate", _ => true).SetResult("http://localhost/#overview");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton(client);
        context.Services.AddSingleton<IResourceScopeInventoryClient>(new ScopeInventoryClient());
        return context;
    }

    private static SchemaResource Schema(string format, string content = "{\"type\":\"object\"}") => new()
    {
        Uid = Guid.Parse("11111111-aaaa-bbbb-cccc-555555555555"),
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = SchemaResourceKinds.Schema,
        Metadata = new() { Name = "contact", Namespace = new("shared.contracts") },
        ScopeRef = Scope,
        Generation = 2,
        Definition = new()
        {
            DisplayName = "Contact",
            Format = format,
            Dialect = format == SchemaFormatIds.JsonSchema ? "https://json-schema.org/draft/2020-12/schema" : null,
            Content = JsonDocument.Parse(content).RootElement.Clone()
        }
    };

    private sealed class SchemaClientStub(IReadOnlyList<SchemaResource> schemas) : ISchemasClient
    {
        public string? PublishedVersion { get; private set; }
        public string? RequestedVersion { get; private set; }
        public SchemaProperties? UpdatedProperties { get; private set; }
        public string? UpdatedEtag { get; private set; }
        public ValidateSchemaDefinitionRequest? LastValidation { get; private set; }
        public Exception? ReadFailure { get; set; }
        public Exception? WriteFailure { get; set; }
        public ResourceSnapshot<SchemaResource>? ReadOverride { get; set; }
        private SchemaResource? savedResource;
        private string readEtag = "\"etag\"";
        private readonly List<SchemaVersionResource> versions = [];

        public Task<IReadOnlyList<SchemaResource>> GetSchemasAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(schemas);
        public Task<IReadOnlyList<SchemaFormatDescriptor>> GetFormatsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SchemaFormatDescriptor>>([
                new BuiltinJsonSchemaFormatHandler().Descriptor,
                new BuiltinXmlSchemaFormatHandler().Descriptor,
                new BuiltinCsdlJsonFormatHandler().Descriptor,
                new("demo", "Demo", new("demo", "1.0"), ["v1", "v2"], SchemaFormatCapabilities.ValidateDefinition, true)
            ]);
        public Task<SchemaFormatValidationResult> ValidateDefinitionAsync(ValidateSchemaDefinitionRequest request,
            CancellationToken cancellationToken = default)
        {
            LastValidation = request;
            ISchemaFormatHandler? handler = request.Format switch
            {
                SchemaFormatIds.JsonSchema => new BuiltinJsonSchemaFormatHandler(),
                SchemaFormatIds.CsdlJson => new BuiltinCsdlJsonFormatHandler(),
                _ => null
            };
            return handler is null ? Task.FromResult(SchemaFormatValidationResult.Valid)
                : handler.ValidateDefinitionAsync(request.Definition, request.Dialect, cancellationToken).AsTask();
        }
        public Task<SchemaFormatValidationResult> ValidateInstanceAsync(ValidateSchemaInstanceRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(SchemaFormatValidationResult.Valid);
        public Task<ResourceSnapshot<SchemaResource>> GetSchemaAsync(ResourceScopeRef scopeRef,
            ResourceNamespace ns, string name, CancellationToken cancellationToken = default) =>
            ReadFailure is not null ? Task.FromException<ResourceSnapshot<SchemaResource>>(ReadFailure) : Task.FromResult(ReadOverride ?? new ResourceSnapshot<SchemaResource>(savedResource ?? schemas.Single(), readEtag));
        public CreateSchemaRequest? Created { get; private set; }
        public Task<ResourceSnapshot<SchemaResource>> CreateAsync(CreateSchemaRequest request,
            CancellationToken cancellationToken = default)
        {
            Created = request;
            savedResource = Schema(request.Properties.Format) with
            {
                Metadata = new() { Name = request.Name, Namespace = request.Namespace ?? ResourceNamespace.Default },
                ScopeRef = request.ScopeRef,
                Definition = request.Properties
            };
            return Task.FromResult(new ResourceSnapshot<SchemaResource>(savedResource, readEtag));
        }
        public Task<ResourceSnapshot<SchemaResource>> UpdateAsync(ResourceScopeRef scopeRef,
            ResourceNamespace ns, string name, PutSchemaRequest request, string etag,
            CancellationToken cancellationToken = default)
        {
            if (WriteFailure is not null) return Task.FromException<ResourceSnapshot<SchemaResource>>(WriteFailure);
            UpdatedProperties = request.Properties; UpdatedEtag = etag;
            savedResource = (savedResource ?? schemas.Single()) with { Definition = request.Properties }; readEtag = "\"etag-2\""; ReadOverride = null;
            return Task.FromResult(
                new ResourceSnapshot<SchemaResource>(savedResource, readEtag));
        }

        public Task<IReadOnlyList<SchemaVersionResource>> GetVersionsAsync(ResourceScopeRef scopeRef,
            ResourceNamespace ns, string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SchemaVersionResource>>(versions);

        public Task<SchemaVersionResource> GetVersionAsync(ResourceScopeRef scopeRef, ResourceNamespace ns,
            string name, string version, CancellationToken cancellationToken = default)
        {
            RequestedVersion = version;
            return Task.FromResult(versions.Single(value => value.Version == version));
        }

        public Task<SchemaVersionResource> PublishAsync(ResourceScopeRef scopeRef, ResourceNamespace ns,
            string name, PublishSchemaVersionRequest request, CancellationToken cancellationToken = default)
        {
            PublishedVersion = request.Version;
            var current = savedResource ?? schemas.Single();
            var version = new SchemaVersionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SchemaResourceKinds.SchemaVersion,
                Metadata = new() { Name = $"{name}-{request.Version}", Namespace = ns },
                ScopeRef = scopeRef,
                SchemaUid = current.Uid,
                SchemaName = name,
                SchemaNamespace = ns,
                SchemaGeneration = current.Generation,
                Version = request.Version,
                Format = current.Definition.Format,
                Dialect = current.Definition.Dialect,
                Content = current.Definition.Content,
                DefinitionHash = "sha256:test",
                PublishedAt = DateTimeOffset.UtcNow
            };
            versions.Add(version);
            return Task.FromResult(version);
        }
    }

    private sealed class ScopeInventoryClient : IResourceScopeInventoryClient
    {
        public Task<ResourceScopeInventoryResponse> GetAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ResourceScopeTargetResponse>> GetTargetsAsync(string kind, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ResourceScopeTargetResponse>>([
                new(Scope, ResourceScopeKind.Workspace, "Default", true)
            ]);
    }
}
