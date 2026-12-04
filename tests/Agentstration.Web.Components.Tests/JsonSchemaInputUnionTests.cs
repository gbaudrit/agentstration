using System.Globalization;
using System.Text.Json;
using Agentstration.Web.Components;
using Agentstration.Web.Components.JsonSchema;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Components.Tests;

[TestClass]
public sealed class JsonSchemaInputUnionTests
{
    [TestMethod]
    public void QueryFiltersRenderNamedAlternativesAndEnumSelectionsWithoutAnyRootOptIn()
    {
        using var context = Context();
        JsonSchemaInputValidationState? state = null;
        var editor = context.Render<JsonSchemaInputEditor>(parameters => parameters
            .Add(value => value.Schema, QuerySchema())
            .Add(value => value.Value, Json("""{"request":{"filters":[],"orderby":[]}}"""))
            .Add(value => value.ValidationChanged, value => state = value));

        Assert.IsFalse(state!.UsesRawFallback);
        editor.Find("[data-schema-path='$.request.filters'] > fieldset > button").Click();
        var variant = editor.Find("[data-schema-path='$.request.filters[0]'].schema-field-union > .form-field select");
        foreach (var name in new[] { "title", "description", "link", "publishedAt", "Id" })
            Assert.Contains(name, variant.TextContent);
        Assert.IsEmpty(editor.FindAll("[data-schema-path='$.request.filters[0].field']"));
        Assert.IsEmpty(editor.FindAll("[data-schema-path='$.request.filters[0].operator'] .schema-presence-action"));
        Assert.AreEqual("title", Filter(state).GetProperty("field").GetString());
        Assert.AreEqual("eq", Filter(state).GetProperty("operator").GetString());
        editor.Find("[data-schema-path='$.request.filters[0].operator'] select").Change("\"contains\"");
        editor.Find("[data-schema-path='$.request.filters[0].value'] input").Input("example");
        Assert.IsTrue(state.IsValid);
        Assert.AreEqual("contains", Filter(state).GetProperty("operator").GetString());

        variant.Change("3");
        Assert.AreEqual("publishedAt", Filter(state).GetProperty("field").GetString());
        var operators = editor.Find("[data-schema-path='$.request.filters[0].operator'] select");
        Assert.Contains("gt", operators.TextContent);
        Assert.DoesNotContain("contains", operators.TextContent);
        editor.Find("[data-schema-path='$.request.filters[0].value'] input").Input("2026-12-03T14:30:00+01:00");
        Assert.IsTrue(state.IsValid);
        editor.Find("[data-schema-path='$.request.filters[0].value'].schema-field-union > .form-field select").Change("1");
        Assert.IsTrue(state.IsValid);
        Assert.AreEqual(JsonValueKind.Null, Filter(state).GetProperty("value").ValueKind);

        var deferredOptions = editor.FindComponents<ClearableSelect<string>>().Last().Instance.ChildContent;
        Assert.IsNotNull(deferredOptions);
        editor.Find("[data-schema-path='$.request.filters[0]'].schema-field-union > .form-field select").Change("4");
        // Blazor can flush a queued InputSelect render after its parent's schema kind changed.
        var deferredRender = context.Render(deferredOptions);
        Assert.HasCount(3, deferredRender.FindAll("option"));
        Assert.AreEqual("Id", Filter(state).GetProperty("field").GetString());
        Assert.IsFalse(state.IsValid);
        Assert.IsTrue(state.Issues.Any(issue => issue.Path == "$.request.filters[0].value" && issue.Code == "FormatUuid"));
        Assert.HasCount(1, editor.FindAll("[data-schema-path='$.request.filters[0].value'] .field-validation-error"));
        editor.Find("[data-schema-path='$.request.filters[0].value'] input").Input("123e4567-e89b-12d3-a456-426614174000");
        Assert.IsTrue(state.IsValid);
        editor.Find("[data-schema-path='$.request.orderby'] > fieldset > button").Click();
        editor.Find("[data-schema-path='$.request.orderby[0].field'] select").Change("\"title\"");
        editor.Find("[data-schema-path='$.request.orderby[0].direction'] select").Change("\"desc\"");
        Assert.IsTrue(state.IsValid);

        var before = state.Value!.Value.Clone();
        editor.Find("[data-testid='schema-raw-mode']").Click();
        editor.Find("[data-testid='schema-form-mode']").Click();
        Assert.IsTrue(JsonElement.DeepEquals(before, state.Value!.Value));
        Assert.AreEqual("4", editor.Find("[data-schema-path='$.request.filters[0]'].schema-field-union > .form-field select").GetAttribute("value"));
    }

    [TestMethod]
    public void OptionalNullablePropertiesDistinguishNullEmptyAndAbsent()
    {
        using var context = Context();
        JsonSchemaInputValidationState? state = null;
        var editor = context.Render<JsonSchemaInputEditor>(parameters => parameters
            .Add(value => value.Schema, Json("""{"type":"object","properties":{"note":{"type":["string","null"]}}}"""))
            .Add(value => value.Value, Json("{}"))
            .Add(value => value.ValidationChanged, value => state = value));

        editor.Find("select").Change("1");
        Assert.AreEqual(JsonValueKind.Null, state!.Value!.Value.GetProperty("note").ValueKind);
        editor.Find("select").Change("0");
        Assert.AreEqual(string.Empty, state.Value!.Value.GetProperty("note").GetString());
        editor.Find("input").Input("text");
        editor.Find("input").Input(string.Empty);
        Assert.AreEqual(string.Empty, state.Value!.Value.GetProperty("note").GetString());
        editor.Find("select").Change("-1");
        Assert.IsFalse(state.Value!.Value.TryGetProperty("note", out _));
    }

    [TestMethod]
    [DataRow("boolean", "[true,false]", "false", JsonValueKind.False)]
    [DataRow("integer", "[1,2]", "2", JsonValueKind.Number)]
    [DataRow("[\"string\",\"null\"]", "[\"\",null,\"title\"]", "null", JsonValueKind.Null)]
    [DataRow("[\"string\",\"null\"]", "[\"\",null,\"title\"]", "\"\"", JsonValueKind.String)]
    public void EnumSelectionsPreserveJsonTypesAndCanBeCleared(string type, string values, string selected, JsonValueKind kind)
    {
        using var context = Context();
        JsonSchemaInputValidationState? state = null;
        var declaredType = type.StartsWith('[') ? type : JsonSerializer.Serialize(type);
        var schema = Json($$$$"""{"type":"object","properties":{"choice":{"type":{{{{declaredType}}}},"enum":{{{{values}}}}}}}""");
        var editor = context.Render<JsonSchemaInputEditor>(parameters => parameters
            .Add(value => value.Schema, schema)
            .Add(value => value.Value, Json("{}"))
            .Add(value => value.ValidationChanged, value => state = value));

        Assert.HasCount(1, editor.FindAll("select"));
        editor.Find("select").Change(selected);
        Assert.IsTrue(state!.IsValid);
        Assert.AreEqual(kind, state.Value!.Value.GetProperty("choice").ValueKind);
        Assert.AreEqual(selected, state.Value.Value.GetProperty("choice").GetRawText());
        editor.Find("select").Change(string.Empty);
        Assert.IsFalse(state.Value!.Value.TryGetProperty("choice", out _));
    }

    [TestMethod]
    [DataRow("date-time", "2026-12-03T14:30:00+01:00", true)]
    [DataRow("date-time", "2026-12-03T13:30:00Z", true)]
    [DataRow("date-time", "2026-12-03T13:30:00.123456789Z", true)]
    [DataRow("date-time", "2026-12-03T13:30:00", false)]
    [DataRow("date-time", "2026-02-30T13:30:00Z", false)]
    [DataRow("date-time", "03/12/2026", false)]
    [DataRow("uuid", "123e4567-e89b-12d3-a456-426614174000", true)]
    [DataRow("uuid", "123E4567-E89B-12D3-A456-426614174000", true)]
    [DataRow("uuid", "123e4567e89b12d3a456426614174000", false)]
    [DataRow("uuid", "not-a-uuid", false)]
    public void FormatsValidateInBothModesWithoutRewritingValues(string format, string value, bool valid)
    {
        using var context = Context();
        JsonSchemaInputValidationState? state = null;
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { value = new { type = "string", format } },
            required = new[] { "value" }
        });
        var editor = context.Render<JsonSchemaInputEditor>(parameters => parameters
            .Add(component => component.Schema, schema)
            .Add(component => component.Value, Json("{}"))
            .Add(component => component.ValidationChanged, next => state = next));

        editor.Find("input").Input(value);
        Assert.IsFalse(state!.UsesRawFallback);
        Assert.AreEqual(valid, state.IsValid);
        Assert.AreEqual(value, state.Value!.Value.GetProperty("value").GetString());
        editor.Find("[data-testid='schema-raw-mode']").Click();
        editor.Find("textarea").Input(JsonSerializer.Serialize(new { value }));
        Assert.AreEqual(valid, state.IsValid);
        Assert.AreEqual(value, state.Value!.Value.GetProperty("value").GetString());
    }

    [TestMethod]
    [DataRow("en-US", "valid RFC 3339", "valid UUID")]
    [DataRow("fr-FR", "RFC 3339 valides", "UUID valide")]
    public void FormatGuidanceIsLocalized(string locale, string dateMessage, string uuidMessage)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(locale);
            using var context = Context();
            var editor = context.Render<JsonSchemaInputEditor>(parameters => parameters
                .Add(value => value.Schema, Json("""{"type":"object","properties":{"date":{"type":"string","format":"date-time"},"id":{"type":"string","format":"uuid"}}}"""))
                .Add(value => value.Value, Json("""{"date":"bad","id":"bad"}""")));
            Assert.Contains(dateMessage, editor.Find("[data-schema-path='$.date'] .field-validation-error").TextContent);
            Assert.Contains(uuidMessage, editor.Find("[data-schema-path='$.id'] .field-validation-error").TextContent);
            Assert.Contains("RFC 3339", editor.Find("[data-schema-path='$.date'] .metric-help").GetAttribute("aria-label")!);
            Assert.Contains("UUID", editor.Find("[data-schema-path='$.id'] .metric-help").GetAttribute("aria-label")!);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod]
    public void ExplicitAlternativeSelectionSurvivesInvalidInputMatchingAnotherBranch()
    {
        using var context = Context();
        JsonSchemaInputValidationState? state = null;
        var editor = context.Render<JsonSchemaInputEditor>(parameters => parameters
            .Add(value => value.Schema, Json("""{"type":"object","properties":{"count":{"anyOf":[{"type":"integer","title":"Positive","minimum":1},{"type":"integer","title":"Small","maximum":10}]}}}"""))
            .Add(value => value.Value, Json("{}"))
            .Add(value => value.ValidationChanged, value => state = value));

        editor.Find("select").Change("0");
        Assert.AreEqual("0", editor.Find("select").GetAttribute("value"));
        editor.Find("input").Input("2");
        Assert.IsTrue(state!.IsValid);
        editor.Find("select").Change("1");
        editor.Find("input").Input("20");
        Assert.AreEqual("1", editor.Find("select").GetAttribute("value"));
        Assert.AreEqual("10", editor.Find("input").GetAttribute("max"));
        Assert.IsTrue(state.IsValid);
    }

    [TestMethod]
    [DataRow("oneOf", false)]
    [DataRow("anyOf", true)]
    public void ObjectRootAlternativesEnforceTheirComposition(string keyword, bool valid)
    {
        using var context = Context();
        JsonSchemaInputValidationState? state = null;
        var editor = context.Render<JsonSchemaInputEditor>(parameters => parameters
            .Add(value => value.Schema, Json($$$$"""{"{{{{keyword}}}}":[{"type":"object","properties":{"a":{"type":"integer"}}},{"type":"object","properties":{"b":{"type":"string"}}}]}"""))
            .Add(value => value.Value, Json("{}"))
            .Add(value => value.ValidationChanged, value => state = value));
        Assert.IsFalse(state!.UsesRawFallback);
        Assert.AreEqual(valid, state.IsValid);
        Assert.HasCount(1, editor.FindAll("[data-testid='schema-form-mode']"));
    }

    private static JsonElement Filter(JsonSchemaInputValidationState state) => state.Value!.Value.GetProperty("request").GetProperty("filters")[0];

    private static JsonElement QuerySchema()
    {
        var filters = new[] { "title", "description", "link", "publishedAt", "Id" }.Select(field => new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "field", "operator", "value" },
            properties = new Dictionary<string, object>
            {
                ["field"] = new { type = "string", @enum = new[] { field } },
                ["operator"] = new
                {
                    type = "string",
                    @enum = field switch
                    {
                        "Id" => new[] { "eq", "ne" },
                        "publishedAt" => ["eq", "ne", "lt", "le", "gt", "ge"],
                        _ => ["eq", "ne", "contains", "startswith", "endswith"]
                    }
                },
                ["value"] = field switch
                {
                    "Id" => Json("""{"type":"string","format":"uuid"}"""),
                    "publishedAt" => Json("""{"type":["string","null"],"format":"date-time"}"""),
                    _ => Json("""{"type":["string","null"]}""")
                }
            }
        });
        return JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false,
            required = Array.Empty<string>(),
            properties = new
            {
                request = new
                {
                    type = "object",
                    additionalProperties = false,
                    properties = new
                    {
                        pageSize = new { type = "integer", minimum = 1, maximum = 50 },
                        acquisitionId = new { type = "string", maxLength = 128 },
                        cursor = new { type = "string", maxLength = 65536 },
                        filters = new { type = "array", maxItems = 16, items = new { oneOf = filters } },
                        orderby = new
                        {
                            type = "array",
                            maxItems = 4,
                            items = new
                            {
                                type = "object",
                                additionalProperties = false,
                                required = new[] { "field" },
                                properties = new
                                {
                                    field = new { type = "string", @enum = new[] { "title", "description", "link", "publishedAt" } },
                                    direction = new { type = "string", @enum = new[] { "asc", "desc" } }
                                }
                            }
                        }
                    }
                }
            }
        });
    }

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        return context;
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
