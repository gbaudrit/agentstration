using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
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
        var requirement = ResourceGraphNativeReference.TypeRequirement("Connected Service type defining the service contract.", "ConnectedServiceType", type);
        requirements.Add(requirement);
        var bindings = ResourceGraphNativeReference.Field(definition, "bindings");
        requirements.Add(ResourceGraphNativeReference.Many("parameters", "Parameter values bound to this service.", "Parameter", "definition.bindings", bindings, "parameter"));
        requirements.Add(ResourceGraphNativeReference.Many("secrets", "Protected values bound to this service.", "Secret", "definition.bindings", bindings, "secret"));
        return new(requirements.AsReadOnly());
    }
    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) => requirement == "type"
        ? ResourceGraphNativeReference.WriteSelector(definition, target, "type") : throw new ArgumentException("service_binding_requires_native_edit", nameof(requirement));
}

public sealed class ConnectedServiceTypeResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => ConnectedServiceResourceKinds.ConnectedServiceType;

    public ResourceGraphDescription Describe(JsonElement definition)
    {
        var type = definition.Deserialize<ConnectedServiceTypeProperties>(JsonSerializerOptions.Web)!;
        if (!type.Enabled) return new([]);
        return new([])
        {
            Publications = type.Versions.Select(version => version.Version).ToArray(),
            TypePublications = type.Versions.ToDictionary(version => version.Version, PortablePin, StringComparer.Ordinal)
        };
    }

    public static ResourceGraphTypePin PortablePin(ConnectedServiceTypeVersionDescriptor version) =>
        new(version.SchemaDigest, ConnectedServiceTypeManagementService.ContractDigest(version));

    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) =>
        throw new ArgumentException("unknown_connected_service_type_requirement", nameof(requirement));
}
