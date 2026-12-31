using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Microsoft.AspNetCore.WebUtilities;

namespace Agentstration.Web.Components;

internal static class DataSourceQueryNavigation
{
    public static string Tool(ResourceReference tool, IServiceProvider services) =>
        ResourceOwnershipContext.Resource(services, "/tools", tool.Name, tool.Namespace ?? ResourceNamespace.Default, tool.ScopeRef);

    public static bool IsDefault(DataSourceQueryResource query) => query.Name == $"get-{query.Definition.Selection.SourceUid:N}";

    public static string Destination(DataSourceQueryResource query, IServiceProvider services, bool edit)
    {
        if (query.ScopeRef is not { } owner) return "";
        var path = ResourceOwnershipContext.Resource(services, "/data-source-queries", query.Name, query.Namespace, owner);
        return path + (edit ? "#definition/configuration" : "#overview");
    }

    public static string Create(DataSourceResource source, ResourceScopeRef scope, IServiceProvider services,
        string? sample = null, string? duplicate = null) =>
        Create(new ResourceReference(source.Name, source.ScopeRef, source.Namespace), scope, services, sample, duplicate);

    public static string Create(ResourceReference source, ResourceScopeRef scope, IServiceProvider services,
        string? sample = null, string? duplicate = null)
    {
        var path = ResourceOwnershipContext.PreserveNavigation("/data-source-queries/new", services);
        return QueryHelpers.AddQueryString(path, new Dictionary<string, string?>
        {
            ["source"] = source.Name,
            ["sourceScope"] = source.ScopeRef?.Value,
            ["sourceNamespace"] = source.Namespace?.Value,
            ["scopeRef"] = scope.Value,
            ["acquisition"] = sample,
            ["duplicate"] = duplicate
        });
    }
}
