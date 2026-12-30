using System.Net;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.Models;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;

namespace Agentstration.Web.Components.Pages;

internal static class PackDeploymentPresentation
{
    public const string CollectionPath = "/packs/deployments";

    public static ResourceScopeRef? Workspace(ConsoleContextState context)
    {
        if (context.Current is not { SelectedKind: ConsoleContextKind.Workspace, WorkspaceId: var id, SelectedScopeRef: var selected }
            || id == Guid.Empty || !context.HasPermission(AuthorizationPermissions.ResourcesRead)) return null;
        var workspace = ResourceScopeRef.Workspace(id);
        return workspace.Value == selected ? workspace : null;
    }

    public static string DetailsPath(PackDeploymentInventoryRow row) =>
        $"{CollectionPath}/{Uri.EscapeDataString(row.Identity.Publisher)}/{Uri.EscapeDataString(row.Identity.Name)}/{row.Deployment.Uid:D}?scopeRef={Uri.EscapeDataString(row.Target.Value)}";

    public static string Coordinate(PackIdentity identity) => $"{identity.Publisher}/{identity.Name}";

    public static string StatusKey(PackDeploymentAttemptStatus status) => $"Deployments.Status.{status}";

    public static UiStatus StatusTone(PackDeploymentAttemptStatus status) => status switch
    {
        PackDeploymentAttemptStatus.Succeeded => UiStatus.Success,
        PackDeploymentAttemptStatus.Failed => UiStatus.Danger,
        _ => UiStatus.Info
    };

    public static ResourceLoadState LoadFailure(Exception exception)
    {
        var api = exception as AgentstrationApiException;
        var status = api?.StatusCode ?? (exception as HttpRequestException)?.StatusCode;
        return new(status switch
        {
            HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => ResourceLoadStatus.Forbidden,
            HttpStatusCode.NotFound => ResourceLoadStatus.NotFound,
            _ => ResourceLoadStatus.Failed
        })
        { ErrorId = api?.ErrorId };
    }
}
