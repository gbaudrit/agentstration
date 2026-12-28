using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Components.ResourceRelations;

internal static class SystemExplorerLinkLabels
{
    internal static string Title(SystemExplorerLink link, IStringLocalizer<SystemExplorerStrings> localizer, Func<SystemGraphNode, string>? displayName = null)
    {
        if (link.Paths.Any(path => path.Kind == "technical-path"))
        {
            var direct = link.Paths.Where(path => path.Kind != "technical-path").ToArray();
            var via = localizer["TechnicalResourcesVia"].Value;
            return direct.Length == 0 ? via : Title(link with { Paths = direct }, localizer, displayName) + " · " + via;
        }
        var sets = link.Paths.Where(path => path.Kind == "toolset" && path.Via is not null).Select(path => path.Via!).DistinctBy(node => node.Id).ToArray();
        var titles = new List<string>();
        if (link.Paths.Any(path => path.Kind == "direct")) titles.Add(localizer["SummaryDirectAccess"]);
        if (sets.Length == 1) titles.Add(localizer["SummaryViaToolSet", displayName?.Invoke(sets[0]) ?? sets[0].DisplayName ?? sets[0].Identity.Name, sets[0].Evidence?.Publication ?? ""]);
        else if (sets.Length > 1) titles.Add(localizer["SummaryViaToolSets", sets.Length]);
        if (titles.Count > 0)
        {
            titles.AddRange(link.Paths.SelectMany(path => path.Steps).Where(step => step.Kind == "knowledge-tool-selection")
                .Select(step => step.Label ?? localizer["Relation.knowledge-tool-selection"].Value));
            return string.Join(" · ", titles.Distinct(StringComparer.Ordinal));
        }
        if (link.Paths.Any(path => path.Kind == "definition-path")) return localizer["SummaryDefinitionPath"];
        var steps = link.Paths.SelectMany(path => path.Steps).ToArray();
        var fallbackKinds = steps.Select(step => step.Path?.FallbackKind).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return string.Join(" · ", steps.Where(edge => edge.Path is not null || !fallbackKinds.Contains(edge.Kind))
            .Select(edge => edge.Label ?? Kind(edge.Kind, localizer)).Distinct(StringComparer.Ordinal));
    }

    internal static string Kind(string kind, IStringLocalizer<SystemExplorerStrings> localizer)
    {
        var label = localizer[kind switch
        {
            "declared-external-service" => "ExternalDeclaredRelation",
            "system-membership" => "Membership",
            "exact-dependency" => "Dependency",
            "dynamic-dependency" => "DynamicDependency",
            "generation-of" => "GenerationOf",
            "publication" => "Publication",
            "toolset-access" => "SummaryToolSetAccess",
            "deployment-configuration" => "DeploymentConfigurationRelation",
            "deployed-revision" => "DeployedRevisionRelation",
            _ => "Relation." + kind
        }];
        return label.ResourceNotFound ? localizer["Relation"].Value : label.Value;
    }
}
