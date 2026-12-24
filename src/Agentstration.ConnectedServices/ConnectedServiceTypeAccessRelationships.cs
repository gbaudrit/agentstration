using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceManagement;

namespace Agentstration.ConnectedServices;

public sealed class ConnectedServiceTypeAccessRelationships : IResourceAccessRelationshipProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public ResourceAccessRelationships Describe(ResourceAccessDocument resource,
        IReadOnlyDictionary<Guid, ResourceAccessDocument> documents)
    {
        if (resource.Identity.Kind != ConnectedServiceResourceKinds.ConnectedServiceType) return new();
        var type = resource.Payload.Deserialize<ConnectedServiceTypeResource>(JsonOptions);
        return type is null ? new() { Valid = false } : new()
        {
            Enabled = type.Definition.Enabled,
            Available = type.Definition.Versions.Any(version => version.Version == type.Definition.PreferredVersion)
        };
    }
}
