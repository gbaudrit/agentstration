using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.Extensions.PostgreSql;

namespace Agentstration.Extensions.PostgreSql.Tests;

public sealed partial class DocumentConformanceTests
{
    private static JsonElement AlertRecordModel => Json("""
        {"type":"object","properties":{"id":{"type":"string"},"titre":{"type":"string"},
        "debut":{"type":"string","format":"date-time"},"fin":{"type":"string","format":"date-time"},
        "status":{"type":"string"},"lieu_nom_complet":{"type":"string"},"lieu_ville":{"type":"string"},
        "importance":{"type":"string"}},"required":["id"],"additionalProperties":false}
        """);

    private static JsonElement AlertEnvelopeModel => JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new { total_count = new { type = "integer" }, results = new { type = "array", items = AlertRecordModel } },
        required = new[] { "total_count", "results" },
        additionalProperties = false
    });

    private const string AlertQuery = """
        {"$filter":"status eq 'open'","$orderby":"debut desc",
        "$select":"id, titre, debut, fin, lieu_nom_complet, lieu_ville, importance"}
        """;

    internal static JsonElement Json(string text) { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
}

public sealed partial class StructuredPostgreSqlTests
{
    private static readonly JsonElement Definition = Json("""
        {
          "$Version":"4.01","$EntityContainer":"Fixture.Container",
          "Fixture":{
            "Entry":{"$Kind":"EntityType","$Key":["Id"],"Id":{"$Type":"Edm.Guid"},
              "title":{"$Type":"Edm.String"},"score":{"$Type":"Edm.Int64","$Nullable":true}},
            "Container":{"$Kind":"EntityContainer","Entries":{"$Collection":true,"$Type":"Fixture.Entry"}}
          }
        }
        """);

    private static AscDocumentContext Context(AscModelBinding binding) =>
        new(new(Guid.NewGuid().ToString("N"), "binding", "revision"),
            new(binding.Target.EntitySetId) { Target = binding.Target },
            "test-user", "test-grant", new(binding.Target.EntitySetId, Publish: true, QueryProfiles: [ODataDocumentProfile.Id]))
        { ModelBinding = binding };

    private static AscModelBinding Binding()
    {
        var model = Native(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, Definition);
        return new(new(Guid.NewGuid().ToString("N"), "entries", "adoption", model.Digest), "Entries", model,
            Native("json-schema", "2020-12", Json("""
                {"type":"object","required":["items"],"properties":{
                  "items":{"type":"array","items":{"type":"object","required":["title"],"properties":{
                    "title":{"type":"string"},"score":{"type":"integer"}
                  }}}
                }}
                """)),
            Native("structural-selection", "1", Json("""
                {"sourcePointer":"/items","targetEntitySet":"Entries","properties":[
                  {"sourceName":"title","targetName":"title","children":[]},
                  {"sourceName":"score","targetName":"score","children":[]}
                ],"key":{"targetName":"Id","kind":1,"sourceName":null}}
                """)), CsdlDocumentModel.Ingestion);
    }

    private static AscModelDefinition Native(string format, string dialect, JsonElement content) =>
        new(format, dialect, "1", AscStructuredEvidence.Digest(content), content);

    private static AscStructuredIngest Ingest(string input) =>
        new("ingest", DateTimeOffset.UtcNow.AddMinutes(2), "publication", Json(input),
            new("application/json", AscValidation.Digest(Encoding.UTF8.GetBytes(input))));

    private static JsonElement Json(string input)
    {
        using var document = JsonDocument.Parse(input);
        return document.RootElement.Clone();
    }

    private static AscModelBinding RelatedBinding()
    {
        var model = Native(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect, Json("""
            {"$Version":"4.01","$EntityContainer":"Fixture.Container","Fixture":{
              "Parent":{"$Kind":"EntityType","$Key":["id"],"id":{"$Type":"Edm.String","$Nullable":false},"label":{"$Type":"Edm.String"},"hidden":{"$Type":"Edm.String"}},
              "Child":{"$Kind":"EntityType","$Key":["id"],"id":{"$Type":"Edm.String","$Nullable":false},"parentId":{"$Type":"Edm.String","$Nullable":false},
                "parent":{"$Kind":"NavigationProperty","$Type":"Fixture.Parent","$Nullable":false,"$ReferentialConstraint":{"parentId":"id"}}},
              "Container":{"$Kind":"EntityContainer","Parents":{"$Collection":true,"$Type":"Fixture.Parent"},
                "Children":{"$Collection":true,"$Type":"Fixture.Child","$NavigationPropertyBinding":{"parent":"Parents"}}}
            }}
            """));
        var source = Native("json-schema", "2020-12", Json("""
            {"type":"object","required":["parents","children"],"properties":{
              "parents":{"type":"array","items":{"type":"object","required":["id","label","hidden"],"properties":{
                "id":{"type":"string"},"label":{"type":"string"},"hidden":{"type":"string"}}}},
              "children":{"type":"array","items":{"type":"object","required":["id","parentId"],"properties":{
                "id":{"type":"string"},"parentId":{"type":"string"}}}}
            }}
            """));
        static AscModelDefinition Mapping(string set, string pointer, params string[] properties) =>
            Native("structural-selection", "1", JsonSerializer.SerializeToElement(new
            {
                sourcePointer = pointer,
                targetEntitySet = set,
                key = new { targetName = "id", sourceName = "id", kind = 0 },
                properties = properties.Select(name => new { sourceName = name, targetName = name, children = Array.Empty<string>() })
            }));
        var target = new AscDataSpaceTarget(Guid.NewGuid().ToString("N"), "children", "adoption", model.Digest);
        var parent = new AscRelatedSetBinding("parents", "Parents", Mapping("Parents", "/parents", "id", "label", "hidden"), "parent");
        return new AscModelBinding(target, "Children", model, source,
            Mapping("Children", "/children", "id", "parentId"), CsdlDocumentModel.Ingestion)
        { RelatedSet = parent };
    }
}
