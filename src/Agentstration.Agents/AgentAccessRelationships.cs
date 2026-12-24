using Agentstration.ResourceManagement;
using System.Text.Json;

namespace Agentstration.Agents;

public sealed class AgentAccessRelationships : IResourceAccessRelationshipProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public ResourceAccessRelationships Describe(ResourceAccessDocument resource,
        IReadOnlyDictionary<Guid, ResourceAccessDocument> documents) =>
        resource.Identity.Kind == AgentResourceKinds.Agent
            ? new() { Enabled = true, Available = documents.Values.Any(value => value.Identity.Kind == AgentResourceKinds.AgentRevision
                && value.Identity.ScopeRef == resource.Identity.ScopeRef
                && value.Payload.Deserialize<AgentRevision>(JsonOptions)?.AgentUid == resource.Identity.Uid) } : new();
}
