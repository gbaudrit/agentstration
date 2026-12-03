using System.Text.Json;
using Agentstration.ResourceGraph.Contracts;

namespace Agentstration.DataSources;

public sealed class DataSourceResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => "DataSource";
    public ResourceGraphDescription Describe(JsonElement definition)
    {
        var requirements = new List<ResourceGraphRequirement>();
        var dataset = ResourceGraphNativeReference.Field(definition, "dataset");
        if (dataset.ValueKind == JsonValueKind.Object)
        {
            var storage = ResourceGraphNativeReference.Field(dataset, "storage");
            if (storage.ValueKind != JsonValueKind.Undefined)
                requirements.Add(ResourceGraphNativeReference.Requirement("storage", "Storage receiving acquired content.", "Storage", "definition.dataset.storage", storage));
            var operation = ResourceGraphNativeReference.Field(dataset, "acquisition", "operation");
            if (ResourceGraphNativeReference.Field(dataset, "acquisition") is { ValueKind: JsonValueKind.Object })
                requirements.Add(ResourceGraphNativeReference.Requirement("operation", "Operation selected for acquisition, including a named discovery output.", "ConnectedServiceOperation", "definition.dataset.acquisition.operation", operation,
                    producerKind: "ConnectedServiceOperationDiscovery"));
        }
        var profile = ResourceGraphNativeReference.Field(definition, "profile");
        if (ResourceGraphNativeReference.Read(profile) is not null)
            requirements.Add(ResourceGraphNativeReference.Requirement("profile", "Profile defining this data source.", "DataSourceProfile", "definition.profile", profile));
        return new(requirements.AsReadOnly());
    }
    public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) => requirement switch
    {
        "storage" => ResourceGraphNativeReference.WriteSelector(definition, target, "dataset", "storage"),
        "operation" when target.Output is not null => ResourceGraphNativeReference.WriteSelector(definition, target, "dataset", "acquisition", "operation"),
        "profile" => ResourceGraphNativeReference.Write(definition, target, "profile"),
        _ => throw new ArgumentException("unknown_data_source_requirement", nameof(requirement))
    };
}
