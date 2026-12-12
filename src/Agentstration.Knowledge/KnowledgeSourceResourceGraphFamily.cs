using System.Text.Json;
using Agentstration.ResourceGraph.Contracts;

namespace Agentstration.Knowledge;

public sealed class KnowledgeSourceResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => "KnowledgeSource";
    public ResourceGraphDescription Describe(JsonElement definition)
    {
        var requirements = new List<ResourceGraphRequirement>
        {
            ResourceGraphNativeReference.Many("dataSources", "Data Sources contributing to the Knowledge Source.", "DataSource", "definition.dataSources", ResourceGraphNativeReference.Field(definition, "dataSources"), "dataSource")
        };
        if (ResourceGraphNativeReference.Field(definition, "output") is { ValueKind: JsonValueKind.Object })
            requirements.Add(ResourceGraphNativeReference.Requirement("storage", "Storage receiving the Knowledge output.", "Storage", "definition.output.storage", ResourceGraphNativeReference.Field(definition, "output", "storage")));
        if (ResourceGraphNativeReference.Field(definition, "structuredOutput") is { ValueKind: JsonValueKind.Object })
            requirements.Add(ResourceGraphNativeReference.Requirement("dataSpace", "DataSpace receiving structured projection output.", "DataSpace",
                "definition.structuredOutput.destination.address", ResourceGraphNativeReference.Field(definition, "structuredOutput", "destination", "address")));
        foreach (var field in new[] { "projectionFlow", "retrievalFlow" })
        {
            var reference = ResourceGraphNativeReference.Field(definition, field);
            if (reference.ValueKind != JsonValueKind.Undefined)
                requirements.Add(ResourceGraphNativeReference.Requirement(field, "Published Flow used by the Knowledge Source.", "Flow", "definition." + field, reference));
        }
        return new(requirements.AsReadOnly());
    }
    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) => requirement switch
    {
        "storage" => ResourceGraphNativeReference.WriteSelector(definition, target, "output", "storage"),
        "projectionFlow" or "retrievalFlow" => ResourceGraphNativeReference.Write(definition, target, requirement),
        "dataSources" => ResourceGraphNativeReference.WriteMany(definition, target, "dataSources", "dataSource", named: true),
        _ => throw new ArgumentException("knowledge_binding_requires_native_collection_edit", nameof(requirement))
    };
}
