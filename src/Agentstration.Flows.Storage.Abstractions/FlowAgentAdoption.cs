using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.Flows.Storage.Abstractions;

public enum FlowAgentAdoptionOrigin
{
    ModelProfile,
    ToolSet
}

public sealed record FlowAgentAdoptionEvidence(ResourceScopeRef Owner, FlowId Flow, Guid FlowUid, string DefinitionETag,
    string SourceVersion, string SourceETag, string SourceHash, string TargetVersion, FlowTargetReference ExpectedAgent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] FlowAgentAdoptionOrigin Origin = FlowAgentAdoptionOrigin.ModelProfile)
{
    public FlowVersion BuildPublication(StoredFlow current, StoredFlowVersion source, FlowTargetReference successor,
        DateTimeOffset publishedAt)
    {
        if (current.Value.ScopeRef != Owner || current.Value.Id != Flow || current.Value.Uid != FlowUid || current.ETag != DefinitionETag
            || current.Value.Governance.IsManaged || IsSystemManaged(current.Value.Metadata)
            || source.Value.ScopeRef != Owner || source.Value.FlowId != Flow || source.Value.ResourceUid != FlowUid
            || source.Value.Version != SourceVersion || source.ETag != SourceETag || source.Value.DefinitionHash != SourceHash
            || source.Value.Governance.IsManaged || IsSystemManaged(source.Value.Metadata) || source.Value.Graph is not null
            || source.Value.SchemaBindings is { Count: > 0 } || source.Value.Definition is not DirectFlowDefinition direct
            || Identity(direct.Target) != ExpectedAgent || Identity(successor) != successor
            || successor.Kind != FlowTargetKind.Agent || successor.ScopeRef != Owner || successor.Namespace != ExpectedAgent.Namespace
            || successor.Id != ExpectedAgent.Id || successor.ResourceUid != ExpectedAgent.ResourceUid)
            throw new FlowConcurrencyException("The selected Flow evidence has changed.");

        var definition = direct with
        {
            Target = direct.Target with { Version = successor.Version, RevisionUid = successor.RevisionUid, DefinitionHash = successor.DefinitionHash }
        };
        var publication = source.Value with
        {
            Version = TargetVersion,
            Definition = definition,
            DefinitionHash = FlowDefinitionHash.Compute(definition),
            PublishedAt = publishedAt,
            ReleaseNotes = null
        };
        FlowValidator.ValidateVersion(publication);
        return publication;
    }

    private static bool IsSystemManaged(IReadOnlyDictionary<string, string> metadata) =>
        metadata.TryGetValue("systemManaged", out var value) && bool.TryParse(value, out var managed) && managed;

    private static FlowTargetReference Identity(FlowTargetReference target) =>
        new(target.Kind, target.Id, target.Version, target.Namespace, target.ScopeRef, target.ResourceUid, target.RevisionUid, target.DefinitionHash);
}

public sealed record FlowAgentAdoptionPublication(string Version, string ETag, DateTimeOffset PublishedAt, string DefinitionHash);

public sealed record FlowAgentAdoptionReceipt(FlowAgentAdoptionEvidence Evidence, FlowTargetReference AdoptedAgent,
    FlowAgentAdoptionPublication Publication);

public sealed record FlowAgentAdoptionCommit(FlowAgentAdoptionReceipt Receipt, bool FirstCommit);
