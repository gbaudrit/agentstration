using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Tools;

public sealed class ToolSetAccessRelationships : IResourceAccessRelationshipProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public ResourceAccessRelationships Describe(ResourceAccessDocument resource,
        IReadOnlyDictionary<Guid, ResourceAccessDocument> documents)
    {
        if (resource.Identity.Kind == ToolResourceKinds.ToolSetVersion)
        {
            var version = resource.Payload.Deserialize<ToolSetVersionResource>(JsonOptions);
            if (version is null || !documents.TryGetValue(version.ToolSetUid, out var parent)
                || parent.Identity.Uid != version.ToolSetUid
                || parent.Identity.Kind != ToolResourceKinds.ToolSet || parent.Identity.ScopeRef != resource.Identity.ScopeRef
                || parent.Identity.Namespace != resource.Identity.Namespace || parent.Identity.Name != version.ToolSetName)
                return new() { Valid = false };
            return new() { PolicySourceUid = parent.Identity.Uid };
        }
        if (resource.Identity.Kind == ToolResourceKinds.ToolSet)
        {
            var set = resource.Payload.Deserialize<ToolSetResource>(JsonOptions)!;
            var members = Members(resource, documents, false);
            return new() { Collection = true, Groups = [resource.Identity.Uid], Members = members, Available = set.Definition.Enabled };
        }
        if (resource.Identity.Kind == ToolResourceKinds.ToolProvider)
        {
            var members = documents.Values.Where(value => value.Identity.Kind == ToolResourceKinds.Tool
                && value.Identity.ScopeRef == resource.Identity.ScopeRef
                && (!resource.Governance.IsManaged || SameManager(value.Governance, resource.Governance)
                    && value.Governance.Origin.ResourceUid == resource.Governance.Origin.ResourceUid))
                .Where(value => value.Payload.Deserialize<ToolResource>(JsonOptions) is { Definition.Provider: { } provider }
                    && provider.Name == resource.Identity.Name
                    && (provider.ScopeRef ?? value.Identity.ScopeRef) == resource.Identity.ScopeRef
                    && (provider.Namespace ?? value.Identity.Namespace) == resource.Identity.Namespace)
                .Select(value => value.Identity.Uid).ToArray();
            var provider = resource.Payload.Deserialize<ToolProviderResource>(JsonOptions)!;
            return new() { Collection = true, Members = members, Groups = documents.Values.Where(value => value.Identity.Kind == ToolResourceKinds.ToolSet
                && value.Identity.ScopeRef == resource.Identity.ScopeRef && Describe(value, documents).Members.Intersect(members).Any()).Select(value => value.Identity.Uid).ToArray(), Enabled = provider.Definition.Enabled,
                Available = provider.Definition.Discovery.Status == "connected" };
        }
        if (resource.Identity.Kind != ToolResourceKinds.Tool) return new();
        var sources = new HashSet<Guid>();
        foreach (var candidate in documents.Values.Where(value => value.Identity.Kind == ToolResourceKinds.ToolSet
            && value.Identity.ScopeRef == resource.Identity.ScopeRef))
        {
            if (Members(candidate, documents, true).Contains(resource.Identity.Uid)) sources.Add(candidate.Identity.Uid);
        }
        var tool = resource.Payload.Deserialize<ToolResource>(JsonOptions)!;
        var providerReference = tool.Definition.Provider;
        var providerDocument = providerReference is null ? null : documents.Values.SingleOrDefault(value =>
            value.Identity.Kind == ToolResourceKinds.ToolProvider && value.Identity.ScopeRef == (providerReference.ScopeRef ?? tool.ScopeRef)
            && value.Identity.Namespace == (providerReference.Namespace ?? tool.Namespace) && value.Identity.Name == providerReference.Name);
        var providerState = providerDocument?.Payload.Deserialize<ToolProviderResource>(JsonOptions);
        return new() { InheritFrom = sources.ToArray(), Enabled = resource.OperationalEnabled ?? tool.Definition.Enabled,
            OperationalPrerequisites = providerDocument is null ? [] : [providerDocument.Identity.Uid],
            Available = tool.Definition.Discovery?.Available == true && providerState is not null
            && providerState.Definition.Discovery.Status == "connected" };
    }
    private static IReadOnlyList<Guid> Members(ResourceAccessDocument document,
        IReadOnlyDictionary<Guid, ResourceAccessDocument> documents, bool inheritance)
    {
        var set = document.Payload.Deserialize<ToolSetResource>(JsonOptions)!;
        bool SameOwner(ResourceAccessDocument tool, bool published = false) => tool.Identity.Kind == ToolResourceKinds.Tool
            && tool.Identity.ScopeRef == document.Identity.ScopeRef
            && (!document.Governance.IsManaged || SameManager(document.Governance, tool.Governance)
                && document.Governance.Origin.ResourceUid == tool.Governance.Origin.ResourceUid
                || published && IsCore(document.Governance) && IsCore(tool.Governance)
                || published && document.Governance.ManagedBy?.Kind == ResourceManagementAuthorityKind.ExtensionInstallation
                    && tool.Governance.ManagedBy?.Kind == ResourceManagementAuthorityKind.ExtensionInstallation
                    && document.Governance.Origin.Kind == ResourceOriginKind.Extension && tool.Governance.Origin.Kind == ResourceOriginKind.Extension
                    && document.Governance.Origin.ResourceUid is { } registration && registration == tool.Governance.Origin.ResourceUid);
        // A matching immutable publication supplies exact pins. Otherwise a managed draft needs its own UID/generation proofs.
        var publications = documents.Values.Where(value => value.Identity.Kind == ToolResourceKinds.ToolSetVersion
            && value.Identity.ScopeRef == document.Identity.ScopeRef && value.Identity.Namespace == document.Identity.Namespace
            && (!document.Governance.IsManaged || SameManager(document.Governance, value.Governance)
                && document.Governance.Origin.ResourceUid == value.Governance.Origin.ResourceUid))
            .Select(value => value.Payload.Deserialize<ToolSetVersionResource>(JsonOptions)).OfType<ToolSetVersionResource>()
            .Where(value => value.ToolSetUid == document.Identity.Uid && value.ToolSetName == document.Identity.Name
                && value.ToolSetGeneration == document.Identity.Generation && value.Version == set.Definition.Version).ToArray();
        if (publications.Length > 1) return [];
        var publication = publications.SingleOrDefault();
        if (publication is not null)
            return publication.Members.Where(member => documents.TryGetValue(member.ToolUid, out var tool) && SameOwner(tool, true)
                && member.ToolScopeRef == tool.Identity.ScopeRef && member.ToolNamespace == tool.Identity.Namespace
                && member.ToolName == tool.Identity.Name && member.ToolGeneration == tool.Identity.Generation)
                .Select(member => member.ToolUid).Distinct().ToArray();
        if (inheritance && !document.Governance.IsManaged) return [];
        var members = new HashSet<Guid>();
        foreach (var member in set.Definition.Members)
        {
            var match = documents.Values.SingleOrDefault(value => SameOwner(value)
                && value.Identity.ScopeRef == (member.Tool.ScopeRef ?? set.ScopeRef)
                && value.Identity.Namespace == (member.Tool.Namespace ?? set.Namespace) && value.Identity.Name == member.Tool.Name);
            if (match is null || member.ToolUid is { } uid && uid != match.Identity.Uid
                || member.ToolGeneration is { } generation && generation != match.Identity.Generation
                || document.Governance.IsManaged && (member.ToolUid is null || member.ToolGeneration is null)) continue;
            members.Add(match.Identity.Uid);
        }
        return members.ToArray();
    }
    // Core components can compose each other only through the exact current immutable publication.
    private static bool IsCore(ResourceGovernance governance) =>
        governance.ManagedBy?.Kind == ResourceManagementAuthorityKind.Core
        && governance.Origin.Kind == ResourceOriginKind.BuiltIn;

    private static bool SameManager(ResourceGovernance left, ResourceGovernance right) =>
        left.ManagedBy is { } manager && right.ManagedBy is { } other
        && manager.Kind == other.Kind && manager.Reference == other.Reference;

}
