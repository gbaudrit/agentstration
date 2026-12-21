using System.Text.Json;
using Agentstration.ResourceGraph.Contracts;

namespace Agentstration.Schemas;

public sealed class SchemaResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => "Schema";
    // Schema-content $ref is not a product-resource reference.
    public ResourceGraphDescription Describe(JsonElement definition) => new([])
    {
        Publications = ResourceGraphNativeReference.Text(definition, "publishVersion") is { } version ? [version] : []
    };
    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) => throw new ArgumentException("unknown_schema_requirement", nameof(requirement));
}
