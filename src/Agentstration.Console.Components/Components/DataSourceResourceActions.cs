using Agentstration.DataSources.Contracts;
using Agentstration.Web.Components.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Components;

internal static class DataSourceResourceActions
{
    public static IReadOnlyList<ResourceQuickAction> Create(DataSourceResource resource, ConsoleContextState context,
        IServiceProvider services, string overviewHref, string definitionHref)
    {
        var labels = services.GetRequiredService<IStringLocalizer<SharedFormStrings>>();
        var actions = new List<ResourceQuickAction> { new("open", "arrow-up-right", labels["OpenItem"], overviewHref, "data-source-preview-open") };
        if (CanEdit(resource, context, services))
            actions.Add(new("edit", "pencil", labels["EditDefinition"], definitionHref, "data-source-preview-edit"));
        return actions;
    }

    public static bool CanEdit(DataSourceResource resource, ConsoleContextState context, IServiceProvider services) =>
        ConsoleResourceQuickActions.CanEdit(resource, context) && ResourceOwnershipContext.CanManage(resource.ScopeRef, services);
}
