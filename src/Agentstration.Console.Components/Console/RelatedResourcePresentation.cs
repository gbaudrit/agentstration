using Agentstration.Resources;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Web.Components;

namespace Agentstration.Web.Console;

public static class RelatedResourcePresentation
{
    public static bool IsTechnical(ResourceRelatedAccessItem item) => item.Resource.Kind is
        "ExtensionBundleInstallation" or "ToolSetVersion" or "ToolDefinitionVersion" or "FlowVersion"
        or "AgentRevision" or "DataSourceProfileRevision";

    public static IReadOnlyList<FeatureSection> Groups(ResourceRelatedAccessSnapshot snapshot, string search = "")
    {
        var resources = snapshot.Resources.Where(item => !IsTechnical(item)).ToArray();
        bool Match(ResourceRelatedAccessItem item) => $"{item.DisplayName} {item.Name} {item.Resource.Namespace.Value} {item.Resource.Kind}"
            .Contains(search, StringComparison.CurrentCultureIgnoreCase);
        var groups = new List<FeatureSection>();
        var grouped = new HashSet<Guid>();
        foreach (var set in resources.Concat(snapshot.Groups).Where(item => item.Resource.Kind == "ToolSet").DistinctBy(item => item.Resource.Uid))
        {
            var members = resources.Where(item => set.MemberUids.Contains(item.Resource.Uid)).ToArray();
            grouped.UnionWith(members.Select(item => item.Resource.Uid));
            var visible = Match(set) ? members : members.Where(Match).ToArray();
            if (Match(set) || visible.Length > 0) groups.Add(new(set.Resource.Uid.ToString(), set, "ToolSet", visible));
        }
        foreach (var family in resources.Where(item => item.Resource.Kind != "ToolSet" && !grouped.Contains(item.Resource.Uid)).GroupBy(item => item.Resource.Kind))
        {
            var visible = family.Where(Match).ToArray();
            if (visible.Length > 0) groups.Add(new(family.Key, null, family.Key, visible));
        }
        return groups;
    }

    public static string IconName(string kind) => kind switch
    {
        "Tool" => "wrench",
        "ToolProvider" => "server",
        "ToolDefinition" or "ToolDefinitionVersion" => "file-code",
        "Flow" or "FlowVersion" => "workflow",
        "Agent" => "agent",
        "DataSourceProfile" or "DataSourceProfileRevision" or "DataSource" => "database",
        "ExtensionBundleInstallation" => "package",
        "SourceProvider" => "plug",
        "Storage" or "StorageType" => "archive",
        "ConnectedService" or "ConnectedServiceType" => "plug-connected",
        _ => "layers"
    };

    public static string? Href(IServiceProvider services, string kind, string name, ResourceNamespace ns,
        ResourceScopeRef owner, string section = "overview")
    {
        var path = kind switch
        {
            "Tool" => "/tools",
            "Agent" => "/agents",
            "ToolSet" or "ToolSetVersion" => "/tools/sets",
            "ToolProvider" => "/tools/providers",
            "ToolDefinition" or "ToolDefinitionVersion" => "/tools/definitions",
            "DataSourceProfile" => "/data-source-profiles",
            "ConnectedService" => "/connected-services",
            "ConnectedServiceType" => "/connected-service-types",
            _ => null
        };
        if (kind == "Flow")
        {
            var escaped = Uri.EscapeDataString(name.Split('@')[0]);
            var flowPath = ns.IsDefault ? $"/flows/{escaped}" : $"/namespaces/{Uri.EscapeDataString(ns.Value)}/flows/{escaped}";
            return ConsoleResourceUrls.WithOwnerScope(ResourceOwnershipContext.PreserveNavigation(flowPath, services), owner) + "#" + section;
        }
        return path is null ? null : ResourceOwnershipContext.Resource(services, path, name.Split('@')[0], ns, owner) + "#" + section;
    }
}

public sealed record FeatureSection(string Key, ResourceRelatedAccessItem? Root, string Kind, IReadOnlyList<ResourceRelatedAccessItem> Items);
