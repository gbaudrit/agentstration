using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Microsoft.AspNetCore.WebUtilities;

namespace Agentstration.Web.Console;

public static class SystemGraphResourceUrls
{
    public static string? Details(SystemGraphNode node, ResourceScopeRef context, SystemGraphPage? observation,
        SystemGraphIdentity? catalogAgent = null)
    {
        if (node.ExternalService is not null) return null;

        var identity = node.Identity.Kind switch
        {
            "AgentRevision" => PublicationOwner(node, observation, "publication", "Agent") ?? catalogAgent,
            "KnowledgeVersion" => PublicationOwner(node, observation, "knowledge-publication", "Knowledge"),
            _ => node.Identity
        };
        if (identity is null) return null;

        var prefix = identity.Kind switch
        {
            "Agent" => "/agents/",
            "ModelProfile" => "/modelprofiles/",
            "Tool" => "/tools/",
            "ToolSet" => "/tools/sets/",
            "ToolProvider" => "/tools/providers/",
            "ToolDefinition" => "/tools/definitions/",
            "Schema" => "/schemas/",
            "Storage" => "/storages/",
            "StorageType" => "/storage-types/",
            "DataSource" => "/data-sources/",
            "DataSourceProfile" => "/data-source-profiles/",
            "KnowledgeSource" => "/knowledge-sources/",
            "Knowledge" => "/knowledge/definitions/",
            "Store" => "/stores/",
            "ConnectedService" => "/connected-services/",
            "ConnectedServiceOperation" => "/connected-service-operations/",
            "ModelProvider" => "/modelproviders/",
            "RuntimeProfile" => "/runtimeprofiles/",
            "FunctionKind" => "/function-kinds/",
            "TransformationFunction" => "/transformation-functions/",
            "Trigger" => "/triggers/",
            "Flow" => identity.Namespace.IsDefault ? "/flows/" : $"/namespaces/{Uri.EscapeDataString(identity.Namespace.Value)}/flows/",
            _ => null
        };
        if (prefix is null) return null;

        var path = prefix + Uri.EscapeDataString(identity.Name);
        var url = QueryHelpers.AddQueryString(path, new Dictionary<string, string?>
        {
            ["context"] = context.Value,
            ["scopeRef"] = identity.OwnerScope.Value,
            ["namespace"] = identity.Namespace.Value,
            ["version"] = node.Evidence?.Publication,
            ["uid"] = identity.ResourceUid.ToString()
        });
        return node.Identity.Kind == "KnowledgeVersion" ? url + "#versions" : url;
    }

    private static SystemGraphIdentity? PublicationOwner(SystemGraphNode node, SystemGraphPage? graph, string relationKind, string ownerKind)
    {
        if (graph is null) return null;
        var owner = graph.Relations.FirstOrDefault(edge => edge.Kind == relationKind && edge.Target == node.Id)?.Source;
        return graph.Nodes.FirstOrDefault(candidate => candidate.Id == owner && candidate.Identity.Kind == ownerKind)?.Identity;
    }
}
