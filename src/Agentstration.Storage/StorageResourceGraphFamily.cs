using System.Text.Json;
using Agentstration.ResourceGraph.Contracts;

namespace Agentstration.Storage;

public sealed class StorageResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => "Storage";
    public ResourceGraphDescription Describe(JsonElement definition)
    {
        var requirements = new List<ResourceGraphRequirement>();
        var type = ResourceGraphNativeReference.Field(definition, "type");
        if (ResourceGraphNativeReference.Read(type) is not null)
            requirements.Add(ResourceGraphNativeReference.Requirement("type", "Storage type providing the selected storage capability.", "StorageType", "definition.type", type));
        var service = ResourceGraphNativeReference.Field(definition, "connectedService");
        if (service.ValueKind == JsonValueKind.Object)
            requirements.Add(ResourceGraphNativeReference.Requirement("connection", "Connected Service owning the storage connection and protected exports.", "ConnectedService", "definition.connectedService", service));
        return new(requirements.AsReadOnly());
    }
    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) => requirement switch
    {
        "type" => ResourceGraphNativeReference.Write(definition, target, "type"),
        "connection" => ResourceGraphNativeReference.Write(definition, target, "connectedService"),
        _ => throw new ArgumentException("unknown_storage_requirement", nameof(requirement))
    };
}
