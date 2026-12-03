using System.Text.Json;
using Agentstration.ResourceGraph.Contracts;

namespace Agentstration.ConnectedServices;

public sealed class ConnectedServiceResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => "ConnectedService";
    public ResourceGraphDescription Describe(JsonElement definition)
    {
        var requirements = new List<ResourceGraphRequirement>();
        var type = ResourceGraphNativeReference.Field(definition, "type");
        // Contribution selectors are resolved by the existing extension boundary, never joined to registrations by name.
        if (ResourceGraphNativeReference.Read(type) is not null)
            requirements.Add(ResourceGraphNativeReference.Requirement("type", "Connected Service type defining the service contract.", "ConnectedServiceType", "definition.type", type));
        requirements.Add(ResourceGraphNativeReference.Many("secrets", "Protected values bound to this service.", "Secret", "definition.bindings", ResourceGraphNativeReference.Field(definition, "bindings"), "secret"));
        return new(requirements.AsReadOnly());
    }
    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) => requirement == "type"
        ? ResourceGraphNativeReference.Write(definition, target, "type") : throw new ArgumentException("service_binding_requires_native_edit", nameof(requirement));
}
