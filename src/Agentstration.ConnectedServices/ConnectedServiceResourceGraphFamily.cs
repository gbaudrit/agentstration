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
        var type = ConnectedServiceTypeManifestDefinition.Read<ConnectedServiceTypeProperties>(definition);
        if (!type.Enabled) return new([]);
        var requirements = new List<ResourceGraphRequirement>();
        for (var index = 0; index < type.Versions.Count; index++)
        {
            if (type.Versions[index].OperationDiscovery is not { } discovery) continue;
            var path = $"definition.versions[{index}].operationDiscovery";
            if (discovery.Flow.FlowUid == Guid.Empty)
                requirements.Add(ConnectedServiceOperationTypeResourceGraphFamily.FlowRequirement(path + ".flow", discovery.Flow));
            for (var produced = 0; produced < discovery.ProducedTypes.Count; produced++)
            {
                var reference = discovery.ProducedTypes[produced];
                if (reference.TypeUid != Guid.Empty) continue;
                var field = $"{path}.producedTypes[{produced}]";
                requirements.Add(new(field, "Operation type emitted by discovery.", ConnectedServiceResourceKinds.ConnectedServiceOperationType, field)
                {
                    References = [new(reference.Type, reference.Version) { InConsumerScope = true, TypePin = new(reference.SchemaDigest, null) }]
                });
            }
        }
        return new(requirements)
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

public sealed class ConnectedServiceOperationTypeResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => ConnectedServiceResourceKinds.ConnectedServiceOperationType;

    public ResourceGraphDescription Describe(JsonElement definition)
    {
        var type = ConnectedServiceTypeManifestDefinition.Read<ConnectedServiceOperationTypeProperties>(definition);
        if (!type.Enabled) return new([]);
        var requirements = new List<ResourceGraphRequirement>();
        for (var index = 0; index < type.Versions.Count; index++)
            if (type.Versions[index].Acquisition?.Flow is { FlowUid: var uid } flow && uid == Guid.Empty)
                requirements.Add(FlowRequirement($"definition.versions[{index}].acquisition.flow", flow));
        return new(requirements)
        {
            Publications = type.Versions.Select(version => version.Version).ToArray(),
            TypePublications = type.Versions.ToDictionary(version => version.Version,
                version => new ResourceGraphTypePin(version.SchemaDigest, null), StringComparer.Ordinal)
        };
    }

    internal static ResourceGraphRequirement FlowRequirement(string field, ConnectedServiceDiscoveryFlowReference flow) =>
        new(field, "Published Flow implementing the operation contract.", "Flow", field)
        { References = [new(flow.Flow, flow.Version) { InConsumerScope = true }] };

    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) =>
        throw new ArgumentException("unknown_connected_service_operation_type_requirement", nameof(requirement));
}
