using Agentstration.DataSources.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.DataSources;

public sealed partial class DataSourceQueryToolService
{
    public async Task<IReadOnlyList<ResourceIdentitySnapshot>?> ReadPublishedExposureAsync(
        DataSourceQueryResource query, CancellationToken cancellationToken)
    {
        var scope = query.ScopeRef!.Value;
        var ns = query.Namespace;
        if (query.Definition.Selection.StorePublication is not null
            || await ExposureAsync(query, cancellationToken) is not { Enabled: true, Tool: { } reference, Version: { } version })
            return null;
        var publicationName = ToolDefinitionService.VersionName(ManagedName(query.Uid), version);
        var publication = await definitions.GetPublicationAsync(publicationName, ns, scope, cancellationToken);
        if (publication is null || ReadQueryReference(publication.Value) is not { } selected
            || selected.QueryUid != query.Uid || selected.Query.Name != query.Name || selected.Query.Namespace != ns || selected.Query.ScopeRef != scope)
            return null;
        var metadata = publication.Value.Metadata.Annotations;
        var queryVersion = selected.Version ?? metadata.GetValueOrDefault(QueryPublicationVersionAnnotation);
        if (queryVersion is null) return null;
        var resolved = await queries.ResolveAsync(selected with { Version = queryVersion }, cancellationToken);
        if ((selected.Version is null && (!Guid.TryParse(metadata.GetValueOrDefault(QueryPublicationUidAnnotation), out var pinnedUid)
                || resolved.Uid != pinnedUid))
            || resolved.ContractDigest != RelayContract(publication.Value.Definition as RelayToolDefinitionProperties))
            return null;
        var exact = await resources.GetExactAsync<DataSourceQueryVersionResource>(new(scope, ns,
            DataSourceResourceKinds.DataSourceQueryVersion, resolved.Name), cancellationToken);
        if (exact is null || exact.Value.Uid != resolved.Uid || exact.Value.Version != queryVersion) return null;
        var tool = await resources.GetExactAsync<ToolResource>(new(scope, ns, ToolResourceKinds.Tool, reference.Name), cancellationToken);
        if (tool?.Value.Definition is not { Enabled: true, Discovery.Available: true }) return null;
        var sourceUid = query.Definition.Selection.SourceUid;
        var toolSet = await toolSets.GetExactAsync(scope, ns, ToolSetName(sourceUid), cancellationToken);
        if (toolSet?.Value is not { Definition.Enabled: true } draft || !IsSourceToolSet(draft, sourceUid)) return null;
        var publishedSet = await toolSets.GetVersionExactAsync(scope, ns, draft.Name, draft.Definition.Version, cancellationToken);
        if (publishedSet is null || publishedSet.Value.ToolSetUid != draft.Uid || !publishedSet.Value.Members.Any(member => member.ToolUid == tool.Value.Uid
            && member.ToolScopeRef == scope && member.ToolNamespace == ns && member.ToolName == tool.Value.Name
            && member.ToolGeneration == tool.Value.Generation))
            return null;
        return [Capture(exact.Value, exact.ETag, queryVersion), Capture(tool.Value, tool.ETag, version),
            Capture(publishedSet.Value, publishedSet.ETag, publishedSet.Value.Version)];

        static ResourceIdentitySnapshot Capture(Resource resource, string etag, string version) =>
            new(resource.Uid, resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Name, resource.Generation, version, etag);
    }
}
