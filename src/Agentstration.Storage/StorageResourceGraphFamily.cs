using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.Storage;

public sealed class StorageResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => "Storage";
    public ResourceGraphDescription Describe(JsonElement definition)
    {
        var requirements = new List<ResourceGraphRequirement>();
        var type = ResourceGraphNativeReference.Field(definition, "type");
        requirements.Add(ResourceGraphNativeReference.TypeRequirement("Storage type providing the selected storage capability.", "StorageType", type));
        var service = ResourceGraphNativeReference.Field(definition, "connectedService");
        if (service.ValueKind == JsonValueKind.Object)
        {
            var reference = ResourceGraphNativeReference.HasPortableSelector(service)
                ? ResourceGraphNativeReference.ReadPortableResource(service, ConnectedServiceResourceKinds.ConnectedService)
                : ReadServiceRevision(service);
            requirements.Add(new("connection", "Connected Service owning the storage connection and protected exports.",
                ConnectedServiceResourceKinds.ConnectedService, "definition.connectedService")
            { References = reference is null ? [] : [reference] });
        }
        return new(requirements.AsReadOnly());
    }
    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) => requirement switch
    {
        "type" => ResourceGraphNativeReference.WriteSelector(definition, target, "type"),
        "connection" => ResourceGraphNativeReference.WriteSelector(definition, target, "connectedService"),
        _ => throw new ArgumentException("unknown_storage_requirement", nameof(requirement))
    };

    private static ResourceGraphReference? ReadServiceRevision(JsonElement value)
    {
        if (!value.TryGetProperty("service", out _))
            return ResourceGraphNativeReference.Read(value);
        var revision = value.Deserialize<ConnectedServiceRevisionReference>(JsonSerializerOptions.Web);
        return revision is { Service: { Address.Kind: ConnectedServiceResourceKinds.ConnectedService } service }
            && revision.ServiceUid != Guid.Empty && revision.Generation > 0 && service.ScopeRef != default
            ? new(new ResourceReference(service.Address.Name, service.ScopeRef, service.Address.Namespace),
                Uid: revision.ServiceUid, Generation: revision.Generation) : null;
    }
}

public sealed class StorageTypeResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => StorageResourceKinds.StorageType;

    public ResourceGraphDescription Describe(JsonElement definition)
    {
        var type = definition.Deserialize<StorageTypeProperties>(JsonSerializerOptions.Web)!;
        if (!type.Enabled) return new([]);
        return new([])
        {
            Publications = type.Versions.Select(version => version.Version).ToArray(),
            TypePublications = type.Versions.ToDictionary(version => version.Version, PortablePin, StringComparer.Ordinal)
        };
    }

    public static ResourceGraphTypePin PortablePin(StorageTypeVersionDescriptor version) =>
        new(version.SchemaDigest, StorageDigests.Version(version with { Contribution = null }));

    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) =>
        throw new ArgumentException("unknown_storage_type_requirement", nameof(requirement));
}
