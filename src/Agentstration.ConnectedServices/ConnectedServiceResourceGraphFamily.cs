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
        var requirement = ResourceGraphNativeReference.Requirement("type", "Connected Service type defining the service contract.", "ConnectedServiceType", "definition.type", type);
        if (ResourceGraphNativeReference.Field(type, "extensionContribution") is { ValueKind: JsonValueKind.Object })
            requirement = requirement with { ExternalSelector = type.Clone() };
        requirements.Add(requirement);
        var bindings = ResourceGraphNativeReference.Field(definition, "bindings");
        requirements.Add(ResourceGraphNativeReference.Many("parameters", "Parameter values bound to this service.", "Parameter", "definition.bindings", bindings, "parameter"));
        requirements.Add(ResourceGraphNativeReference.Many("secrets", "Protected values bound to this service.", "Secret", "definition.bindings", bindings, "secret"));
        return new(requirements.AsReadOnly());
    }
    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) => requirement == "type"
        ? ResourceGraphNativeReference.WriteSelector(definition, target, "type") : throw new ArgumentException("service_binding_requires_native_edit", nameof(requirement));
}
