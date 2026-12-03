using System.Text.Json;
using Agentstration.ResourceGraph.Contracts;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class DiscoveryResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => "ConnectedServiceOperationDiscovery";
    public ResourceGraphDescription Describe(JsonElement definition)
    {
        var operations = ResourceGraphNativeReference.Field(definition, "operations");
        return new([ResourceGraphNativeReference.Requirement("service", "Connected Service whose selected operations will be discovered.", "ConnectedService", "definition.connectedService",
            ResourceGraphNativeReference.Field(definition, "connectedService"))])
        {
            Outputs = operations.ValueKind == JsonValueKind.Array
                ? operations.EnumerateArray().Select(item => new ResourceGraphOutput(ResourceGraphNativeReference.Text(item, "name") ?? throw new JsonException(), "ConnectedServiceOperation")).ToArray() : []
        };
    }
    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) => requirement == "service"
        ? ResourceGraphNativeReference.WriteSelector(definition, target, "connectedService") : throw new ArgumentException("unknown_discovery_requirement", nameof(requirement));
}
