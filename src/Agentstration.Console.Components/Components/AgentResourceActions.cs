using Agentstration.Agents;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Components;

internal static class AgentResourceActions
{
    public static IReadOnlyList<ResourceQuickAction> Create(AgentResource resource, ConsoleContextState context,
        IServiceProvider services, string overviewHref, string definitionHref, string runHref)
    {
        var labels = services.GetRequiredService<IStringLocalizer<AgentsStrings>>();
        var actions = new List<ResourceQuickAction> { new("open", "arrow-up-right", labels["Open"], overviewHref, "agent-preview-open") };
        if (ConsoleResourceQuickActions.CanEdit(resource, context))
            actions.Add(new("edit", "pencil", labels["EditDefinition"], definitionHref, "agent-preview-edit"));
        if (CanRun(resource, context))
            actions.Add(new("run", "player-play", services.GetRequiredService<IStringLocalizer<AgentEditorStrings>>()["Run"], runHref, "agent-summary-run", Primary: true));
        return actions;
    }

    public static bool CanRun(AgentResource resource, ConsoleContextState? context) =>
        resource.Namespace.IsDefault && context?.HasPermission(AuthorizationPermissions.RunsExecute) == true;

    public static string RunHref(ScopedResourceAddress address, ResourceScopeRef? actor) =>
        ConsoleResourceUrls.Resource("/agents", address.Name, address.Namespace, address.ScopeRef, actor)
            .Replace("?", "/run?", StringComparison.Ordinal);
}
