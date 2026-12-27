using System.Text;
using System.Text.Json;
using Microsoft.OData.Edm;
using Microsoft.OData.Edm.Csdl;

namespace Agentstration.JsonSchemaToEdm.Tests;

[TestClass]
public sealed class ConverterTests
{
    private static readonly string[] RecommendedFields = ["tags", "authors"];
    private static readonly string[] CollectionPaths = ["/items", "/alternatives"];
    private static readonly string[] SelectedFields = ["title", "tags", "people"];
    private static readonly ConversionOptions Options = new(JsonSchemaConverter.Draft202012);

    [TestMethod]
    public void RecommendsRecordsAndPreservesSelectedCollectionsInsideEachRecord()
    {
        var schema = Parse("""
            {"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{
              "tags":{"type":"array","items":{"type":"string"}},
              "authors":{"type":"array","items":{"type":"object","properties":{"name":{"type":"string"}}}}
            }}}}}
            """);
        var result = JsonSchemaConverter.Recommend(schema, Options);
        var selected = result.Recommended;
        Assert.IsNotNull(selected);
        Assert.AreEqual("/items", selected.SourcePointer);
        CollectionAssert.AreEqual(RecommendedFields, selected.Properties.Select(item => item.SourceName).ToArray());
        Assert.AreEqual("name", selected.Properties[1].Children?.Single().SourceName);
        Assert.IsTrue(JsonSchemaConverter.Convert(schema, selected, Options).Succeeded);
        var withoutAuthors = selected with { Properties = selected.Properties.Where(item => item.SourceName != "authors").ToArray() };
        var resultWithoutAuthors = JsonSchemaConverter.Convert(schema, withoutAuthors, Options);
        Assert.IsTrue(resultWithoutAuthors.Succeeded);
        Assert.AreEqual("tags", resultWithoutAuthors.Mapping?.Properties.Single().SourceName);
        Assert.IsTrue(JsonSchemaConverter.Convert(schema, result.Candidates.Single(item => item.Selection.SourcePointer == "").Selection, Options).Succeeded);
    }

    [TestMethod]
    public void LeavesTheChoiceOpenWhenMoreThanOneCollectionCanBecomeAnEntitySet()
    {
        var schema = Parse("""
            {"type":"object","properties":{
              "items":{"type":"array","items":{"$ref":"#/$defs/item"}},
              "alternatives":{"type":"array","items":{"$ref":"#/$defs/item"}}
            },"$defs":{"item":{"type":"object","properties":{"title":{"type":"string"}}}}}
            """);
        var result = JsonSchemaConverter.Recommend(schema, Options);
        Assert.IsNull(result.Recommended);
        CollectionAssert.AreEquivalent(CollectionPaths, result.Candidates.Where(item => item.IsCollection)
            .Select(item => item.Selection.SourcePointer).ToArray());
        var enclosing = result.Candidates.Single(item => item.Selection.SourcePointer == "");
        Assert.AreEqual(2, enclosing.Selection.Properties.Count);
    }

    [TestMethod]
    public void ConvertsSelectedCollectionAndNestedFields()
    {
        var schema = Parse("""
            {
              "$schema":"https://json-schema.org/draft/2020-12/schema",
              "type":"object","properties":{
                "channel":{"type":"object","properties":{
                  "items":{"type":"array","items":{"$ref":"#/$defs/Item"}}
                }}
              },
              "$defs":{"Item":{"type":"object","required":["title"],"properties":{
                "title":{"type":"string"},
                "secret":{"type":"string"},
                "tags":{"type":"array","items":{"type":"string"}},
                "people":{"type":"array","items":{"type":"object","properties":{
                  "name":{"type":"string"},"password":{"type":"string"}
                }}}
              }}}
            }
            """);
        var selection = new StructuralSelection("/channel/items",
            [new("title"), new("tags"), new("people", [new("name", TargetName: "displayName")])]);
        var result = JsonSchemaConverter.Convert(schema, selection, Options);
        var again = JsonSchemaConverter.Convert(schema, selection, Options);
        Assert.IsTrue(result.Succeeded, DiagnosticText(result));
        Assert.AreEqual(result.Csdl!.Value.GetRawText(), again.Csdl!.Value.GetRawText());
        Assert.AreEqual(JsonSerializer.Serialize(result.Mapping), JsonSerializer.Serialize(again.Mapping));
        Assert.AreEqual("/channel/items", result.Mapping!.SourcePointer);
        CollectionAssert.AreEqual(SelectedFields, result.Mapping.Properties.Select(p => p.SourceName).ToArray());
        Assert.AreEqual("name", result.Mapping.Properties[2].Children.Single().SourceName);
        Assert.AreEqual("4.01", result.Csdl.Value.GetProperty("$Version").GetString());
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(result.Csdl.Value.GetRawText()));
        Assert.IsTrue(CsdlReader.TryParse(ref reader, out var roundTrip, out var errors), string.Join(", ", errors ?? []));
        var entity = roundTrip.EntityContainer.FindEntitySet("Records").EntityType;
        Assert.AreEqual(EdmPrimitiveTypeKind.Guid, entity.Key().Single().Type.PrimitiveKind());
        Assert.IsFalse(entity.FindProperty("title").Type.IsNullable);
        Assert.IsNull(entity.FindProperty("secret"));
        Assert.AreEqual(EdmPrimitiveTypeKind.String, entity.FindProperty("tags").Type.AsCollection().ElementType().PrimitiveKind());
        var person = entity.FindProperty("people").Type.AsCollection().ElementType().AsComplex().ComplexDefinition();
        Assert.IsNotNull(person.FindProperty("displayName"));
        Assert.IsNull(person.FindProperty("password"));
        Assert.AreEqual(new KeySupply("Id", KeySupplyKind.GeneratedGuid, null), result.Mapping!.Key);
        Assert.AreEqual("displayName", result.Mapping.Properties[2].Children[0].TargetName);
    }

    [TestMethod]
    public void DeclaresARequiredBusinessKeyAndNativeDefaults()
    {
        var schema = Parse("""
            {"type":"object","required":["code"],"properties":{
               "code":{"type":"integer"},"score":{"type":"number","default":12.125},
               "active":{"type":"boolean","default":true},"notes":{"type":["string","null"]},
               "published":{"type":"string","format":"date-time","default":"2026-03-01T10:20:30.123+01:00"},
               "date":{"type":"string","format":"date","default":"2026-03-01"}
            }}
            """);
        var select = new StructuralSelection("", [new("code", TargetName: "key"), new("score"),
            new("active"), new("notes"), new("published"), new("date")]);
        var result = JsonSchemaConverter.Convert(schema, select, Options with { BusinessKeySourceName = "code" });
        Assert.IsTrue(result.Succeeded, DiagnosticText(result));
        Assert.AreEqual(new KeySupply("key", KeySupplyKind.SourceProperty, "code"), result.Mapping!.Key);
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(result.Csdl!.Value.GetRawText()));
        Assert.IsTrue(CsdlReader.TryParse(ref reader, out var model, out var errors), string.Join(", ", errors ?? []));
        var entity = model.EntityContainer.FindEntitySet(result.Mapping.TargetEntitySet).EntityType;
        var key = entity.Key().Single();
        Assert.AreEqual(result.Mapping.Key.TargetName, key.Name);
        Assert.IsFalse(key.Type.IsNullable);
        Assert.AreEqual(EdmPrimitiveTypeKind.Int64, key.Type.PrimitiveKind());
        Assert.IsTrue(entity.FindProperty("notes").Type.IsNullable);
        // CsdlReader exposes the raw JSON literal, including quotes for strings.
        var score = ((IEdmStructuralProperty)entity.FindProperty("score")).DefaultValueString;
        Assert.AreEqual("12.125", score);
        Assert.AreEqual("2026-03-01T10:20:30.123+01:00", JsonSerializer.Deserialize<string>(
            ((IEdmStructuralProperty)entity.FindProperty("published")).DefaultValueString!));
        var record = result.Csdl!.Value.GetProperty("Structured").GetProperty("Record");
        Assert.AreEqual(12.125m, record.GetProperty("score").GetProperty("$DefaultValue").GetDecimal());
        Assert.IsTrue(record.GetProperty("active").GetProperty("$DefaultValue").GetBoolean());
        Assert.HasCount(3, result.Diagnostics.Where(d => d.Code is "numeric_domain" or "temporal_domain"));
        Assert.AreEqual("Edm.Int64", record.GetProperty("key").GetProperty("$Type").GetString());
    }

    [TestMethod]
    public void TypedDefaultsRoundTripInEntityAndComplexPropertiesWithoutCoercingStrings()
    {
        var schema = Parse("""
            {"type":"object","properties":{
               "rank":{"type":"integer","default":9223372036854775807},
               "literal":{"type":"string","default":"\"true\""},
               "absent":{"type":["string","null"],"default":null},
               "nested":{"type":"object","properties":{
                 "enabled":{"type":"boolean","default":false},
                 "amount":{"type":"number","default":0.1234567890123456789012345678},
                 "time":{"type":"string","format":"date-time","default":"2026-03-01t10:20:30.1234567z"}
               }}
            }}
            """);
        var selection = new StructuralSelection("", [new("rank"), new("literal"), new("absent"),
            new("nested", [new("enabled"), new("amount"), new("time")])]);
        var result = JsonSchemaConverter.Convert(schema, selection, Options);
        Assert.IsTrue(result.Succeeded, DiagnosticText(result));
        Assert.IsTrue(result.Diagnostics.Any(d => d.Code == "source_null_default" && d.SchemaPointer == "/properties/absent/default"));

        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(result.Csdl!.Value.GetRawText()));
        Assert.IsTrue(CsdlReader.TryParse(ref reader, out var model, out var errors), string.Join(", ", errors ?? []));
        var entity = model.EntityContainer.FindEntitySet("Records").EntityType;
        var nested = entity.FindProperty("nested").Type.AsComplex().ComplexDefinition();
        Assert.AreEqual(long.MaxValue, Default(entity, "rank").GetInt64());
        Assert.AreEqual("\"true\"", Default(entity, "literal").GetString());
        Assert.IsNull(((IEdmStructuralProperty)entity.FindProperty("absent")).DefaultValueString);
        Assert.IsFalse(Default(nested, "enabled").GetBoolean());
        Assert.AreEqual(0.1234567890123456789012345678m, Default(nested, "amount").GetDecimal());
        Assert.AreEqual("2026-03-01T10:20:30.1234567Z", Default(nested, "time").GetString());

        static JsonElement Default(IEdmStructuredType type, string name) =>
            JsonElement.Parse(((IEdmStructuralProperty)type.FindProperty(name)).DefaultValueString!);
    }

    [TestMethod]
    public void RefusesAmbiguousNamesAndUnsupportedDestinationsBeforePublishingAMapping()
    {
        var schema = Parse("""{"type":"object","properties":{"a":{"type":"string"},"b":{"type":"string"}}}""");
        void Refused(StructuralSelection selection, ConversionOptions options, string code, string path)
        {
            var result = JsonSchemaConverter.Convert(schema, selection, options);
            Assert.IsNull(result.Mapping);
            Assert.IsNull(result.Csdl);
            Assert.IsTrue(result.Diagnostics.Any(d => d.Code == code && d.SchemaPointer == path), DiagnosticText(result));
        }

        Refused(new("", [new("a"), new("b", TargetName: "a")]), Options, "invalid_property_name", "/properties/b");
        Refused(new("", [new("a", TargetName: "1-invalid")]), Options, "invalid_property_name", "/properties/a");
        Refused(new("", [new("a", TargetName: "Id")]), Options, "key_name_collision", "");
        Refused(new("", [new("a")]), Options with { DestinationDialect = "4.0" }, "unsupported_destination_dialect", "");
    }

    [DataRow("""{"type":"object","required":["a"],"properties":{"a":{"type":"array","items":{"type":"integer"}}}}""", "invalid_business_key", "/properties/a")]
    [DataRow("""{"type":"object","required":["a"],"properties":{"a":{"type":"string","format":"date-time","default":"2026-03-01T10:20:30"}}}""", "unsupported_default", "/properties/a/default")]
    [DataRow("""{"type":"object","properties":{"a":{"type":"string"}}}""", "invalid_business_key", "/properties/a")]
    [DataRow("""{"type":"object","required":["a"],"properties":{"a":{"type":["string","null"]}}}""", "invalid_business_key", "/properties/a")]
    [DataRow("""{"type":"object","required":["a"],"properties":{"a":{"type":"number","default":1.00000000000000000000000000001}}}""", "unsupported_default", "/properties/a/default")]
    [DataRow("""{"type":"object","required":["a"],"properties":{"a":{"type":"integer","default":9223372036854775808}}}""", "unsupported_default", "/properties/a/default")]
    [DataRow("""{"type":"object","required":["a"],"properties":{"a":{"type":"string","format":"time"}}}""", "unsupported_format", "/properties/a")]
    [DataRow("""{"type":"object","required":["a"],"properties":{"a":{"type":"string","format":"date-time","default":"2026-03-01T10:20:30.12345678Z"}}}""", "unsupported_default", "/properties/a/default")]
    [DataRow("""{"type":"object","properties":{"a":{"$ref":"#"}}}""", "invalid_property_selection", "")]
    [DataRow("""{"type":"object","properties":{"a":{"$ref":"https://example.test/other"}}}""", "unsupported_reference", "/properties/a")]
    [DataRow("""{"type":"object","properties":{"a":{"type":"string","oneOf":[{"const":"x"},{"const":"y"}]}}}""", "unsupported_schema_construct", "/properties/a/oneOf")]
    [TestMethod]
    public void RejectsUnrepresentableKeysDefaultsAndSchemaConstructs(string input, string code, string schemaPath)
    {
        var result = JsonSchemaConverter.Convert(Parse(input), new("", [new("a")]), Options with { BusinessKeySourceName = "a" });
        Assert.IsFalse(result.Succeeded);
        Assert.IsNull(result.Mapping);
        Assert.IsTrue(result.Diagnostics.Any(d => d.Code == code && d.SchemaPointer == schemaPath), DiagnosticText(result));
    }

    [TestMethod]
    public void ReportsCycleAndChecksExplicitDialect()
    {
        var schema = Parse("""
            {"$schema":"http://json-schema.org/draft-07/schema#","type":"object",
             "properties":{"a":{"$ref":"#/definitions/A"}},
             "definitions":{"A":{"$ref":"#/definitions/B"},"B":{"$ref":"#/definitions/A"}}}
            """);
        var selection = new StructuralSelection("", [new("a")]);
        Assert.AreEqual("dialect_mismatch", JsonSchemaConverter.Convert(schema, selection, Options).Diagnostics.Single().Code);
        var cyclic = JsonSchemaConverter.Convert(schema, selection, Options with { SourceDialect = JsonSchemaConverter.Draft7 });
        Assert.IsTrue(cyclic.Diagnostics.Any(d => d.Code == "cyclic_reference"), DiagnosticText(cyclic));
    }

    [TestMethod]
    public void MapsToExistingEntitySetWithoutCreatingOrChangingItsDefinition()
    {
        var schema = Parse("""{"type":"object","required":["label"],"properties":{"label":{"type":"string"}}}""");
        var target = JsonSchemaConverter.Convert(schema, new("", [new("label", TargetName: "title")]), Options);
        Assert.IsTrue(target.Succeeded);
        var entitySet = target.Model!.EntityContainer.FindEntitySet("Records");
        var mapped = JsonSchemaConverter.MapToExisting(schema, new("", [new("label", TargetName: "title")]), Options, entitySet);
        Assert.IsNotNull(mapped.Mapping);
        Assert.AreEqual("title", mapped.Mapping.Properties.Single().TargetName);
        var changed = JsonSchemaConverter.MapToExisting(Parse("""
            {"type":"object","required":["label"],"properties":{"label":{"type":"array","items":{"type":"string"}}}}
            """), new("", [new("label", TargetName: "title")]), Options, entitySet);
        Assert.IsNull(changed.Mapping);
        Assert.IsTrue(changed.Diagnostics.Any(diagnostic => diagnostic.Code == "incompatible_cardinality"));
        Assert.AreEqual(EdmPrimitiveTypeKind.String, entitySet.EntityType.FindProperty("title").Type.PrimitiveKind());
    }

    private static JsonElement Parse(string input)
    {
        using var document = JsonDocument.Parse(input);
        return document.RootElement.Clone();
    }

    private static string DiagnosticText(ConversionResult result) =>
        string.Join(Environment.NewLine, result.Diagnostics.Select(d => $"{d.Code} {d.SchemaPointer} {d.Message}"));
}
