using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.Pages;
using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class DataSourceDatasetEditorTests
{
    [TestMethod]
    public async Task RequiredChildrenOfAnAbsentOptionalObjectBecomeRequiredOnlyWhenTheObjectIsUsed()
    {
        using var handler = new DatasetHandler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"query":{"type":"object","properties":{"where":{"type":"string"},"select":{"type":"string"}},"required":["where"],"additionalProperties":false}},"additionalProperties":false}""");
        var rendered = context.Render<DataSourceOperationParametersEditor>(p => p
            .Add(c => c.Schema, schema).Add(c => c.Value, JsonSerializer.SerializeToElement(new { })));
        Assert.IsNull(rendered.Find("[data-testid='dataset-parameter-query-where-binding-literal'] input").GetAttribute("aria-required"));
        await rendered.Find("[data-testid='dataset-parameter-query-select-binding-literal'] input").InputAsync("id");
        Assert.AreEqual("true", rendered.Find("[data-testid='dataset-parameter-query-where-binding-literal'] input").GetAttribute("aria-required"));
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public async Task NestedValuesIndependentlyMixLiteralParameterAndSecretUsingSharedControls(string cultureName)
    {
        using var culture = new TestCultureScope(cultureName);
        using var handler = new DatasetHandler(withParameters: true);
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        using var context = await SetupAsync(http);
        IReadOnlyList<DataSourceParameterBinding> saved = [];
        JsonElement literal = default;
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"query":{"type":"object","properties":{"select":{"type":"string"},"where":{"type":"string","description":"Filter","minLength":1},"token":{"type":"string"}},"required":["where"],"additionalProperties":false}},"required":["query"],"additionalProperties":false}""");
        var rendered = context.Render<DataSourceOperationParametersEditor>(p => p
            .Add(c => c.Schema, schema).Add(c => c.Value, JsonSerializer.SerializeToElement(new { }))
            .Add(c => c.Scope, ResourceScopeRef.Instance).Add(c => c.BindingsChanged, value => saved = value)
            .Add(c => c.ValueChanged, value => literal = value));

        Assert.IsEmpty(rendered.FindAll(".panel, .panel-header, .binding-identity"));
        Assert.IsEmpty(rendered.FindAll("[data-testid='dataset-parameter-query-value-requirement']"));
        var field = rendered.Find("[data-testid='dataset-parameter-query-where-binding-literal'] .form-field");
        var input = field.QuerySelector("input")!;
        Assert.IsNotNull(field.QuerySelector($"label[for='{input.Id}'] .field-required"));
        Assert.AreEqual("true", input.GetAttribute("aria-required"));
        Assert.HasCount(1, field.QuerySelectorAll(".metric-help"));
        Assert.IsNotNull(field.QuerySelector(".schema-inline-value > .clearable-field select"));
        Assert.IsNotNull(field.QuerySelector(".schema-inline-control input"));
        Assert.IsEmpty(field.QuerySelectorAll(".schema-inline-control svg"));
        Assert.IsEmpty(rendered.FindAll(".operation-parameter-fields .schema-presence-action"));
        await rendered.Find("[data-testid='dataset-parameter-query-select-binding-literal'] input").InputAsync("id, title");
        foreach (var (name, kind) in new[] { ("where", "Parameter"), ("token", "Secret") })
        {
            await rendered.Find($"[data-testid='dataset-parameter-query-{name}-binding-kind']").ChangeAsync(kind);
            var select = rendered.Find($"[data-testid='dataset-parameter-query-{name}-binding-target']");
            var option = select.QuerySelector("option:not([value=''])")!;
            Assert.Contains("Query", option.TextContent);
            Assert.Contains("/instance/default/query-value", option.TextContent);
            await select.ChangeAsync(option.GetAttribute("value"));
            Assert.Contains("/instance/default/query-value", rendered.Find($"[data-testid='dataset-parameter-query-{name}-binding-target']").GetAttribute("title")!);
        }
        Assert.HasCount(2, saved);
        Assert.IsTrue(saved.All(binding => binding.Name == "query"));
        Assert.IsNotNull(saved.Single(binding => binding.PropertyPath!.SequenceEqual(new[] { "where" })).Parameter);
        Assert.IsNotNull(saved.Single(binding => binding.PropertyPath!.SequenceEqual(new[] { "token" })).Secret);
        Assert.AreEqual("id, title", literal.GetProperty("query").GetProperty("select").GetString());
        Assert.IsFalse(literal.GetProperty("query").TryGetProperty("where", out _));
        Assert.IsFalse(literal.GetProperty("query").TryGetProperty("token", out _));
        Assert.DoesNotContain("synthetic-parameter-value", rendered.Markup);
        Assert.DoesNotContain("stay hidden", rendered.Markup);
        Assert.DoesNotContain("restent masquées", rendered.Markup);
        await rendered.Find("[data-testid='dataset-parameter-query-where-binding-kind']").ChangeAsync("Literal");
        await rendered.Find("[data-testid='dataset-parameter-query-where-binding-literal'] input").InputAsync("status = active");
        Assert.HasCount(1, saved);
        Assert.AreEqual("status = active", literal.GetProperty("query").GetProperty("where").GetString());
        Assert.AreEqual("id, title", literal.GetProperty("query").GetProperty("select").GetString());
    }
}
