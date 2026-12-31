using System.Net;
using Agentstration.Agents;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;

namespace Agentstration.Web.Components.Pages;

public partial class NamespacedAgentDetails
{
    private PackTrace? packTrace;
    private ConsoleContextState? ConsoleContext => Services.GetService(typeof(ConsoleContextState)) as ConsoleContextState;

    private ResourceScopeRef? LogicalPresentationScope => ConsoleContext?.Current is { WorkspaceId: var physical, SelectedKind: not ConsoleContextKind.Workspace } current
        && physical != Guid.Empty && agent?.ScopeRef == ResourceScopeRef.Workspace(physical)
        && ResourceScopeRef.TryParse(current.SelectedScopeRef, out var logical) && logical.Kind != ResourceScopeKind.Workspace
            ? logical : null;

    private ResourceScopeRef? DefinitionScopeContext => LogicalPresentationScope is not null ? agent?.ScopeRef
        : ResourceScopeRef.TryParse(ConsoleContext?.Current?.SelectedScopeRef, out var selected) ? selected : null;

    private bool CanOpenOwnerContext => ConsoleContext is null || ConsoleContext is { Error: null, Current: { } current }
        && agent?.ScopeRef is { } owner && current.Contexts.Any(option => option.ScopeRef == owner.Value);

    private string? SafeReturnUrl
    {
        get
        {
            var route = ConsoleResourceUrls.LocalReturnUrl(ReturnUrl);
            return route?.Split('?', '#')[0] == PackProfileNavigation.RetainedPath && ConsoleContext is { } context
                && !PackImport.CanReview(context) ? null : route;
        }
    }

    private bool CanPrepareRuntime => agent is not null && (ConsoleContext is null && !HasDeploymentManager(agent)
        || ConsoleContext is { Error: null, Current: { } current } context && context.HasPermission(AuthorizationPermissions.ResourcesWrite)
        && current.SelectedScopeRef == (LogicalPresentationScope ?? agent.ScopeRef)?.Value);

    private string ContextKey
    {
        get
        {
            var context = ConsoleContext;
            var current = context?.Current;
            return $"{AgentNamespace}|{Name}|{ScopeRefValue}|{ResourceOwnershipContext.TryGetCurrent(Services)}"
                + $"|{current?.UserId:D}|{current?.SelectedScopeRef}|{current?.WorkspaceId:D}|{context?.Error}"
                + $"|{context?.HasPermission(AuthorizationPermissions.ResourcesRead)}|{context?.HasPermission(AuthorizationPermissions.ResourcesWrite)}"
                + $"|{(context is not null && PackImport.CanReview(context))}";
        }
    }

    private bool CanReadInventory(ResourceScopeRef owner) =>
        ConsoleContext is { Error: null } context && PackDeploymentPresentation.Workspace(context) == owner;

    private PackTrace? VisiblePackTrace => agent?.ScopeRef is { } owner && CanReadInventory(owner) ? packTrace : null;

    private string? PackDeploymentUrl => VisiblePackTrace?.Deployment is { } row
        ? ResourceOwnershipContext.PreserveNavigation(PackDeploymentPresentation.DetailsPath(row), Services) : null;

    private string? PackCatalogueUrl => VisiblePackTrace is { CatalogueArchive: { } archive }
        && agent is { } saved
        ? ResourceOwnershipContext.PreserveNavigation(PackProfileNavigation.ForRetained(archive.Identity, archive.Version, archive.ArchiveDigest,
            ConsoleResourceUrls.Agent(saved.Namespace, saved.Name, saved.ScopeRef, saved.ScopeRef, SafeReturnUrl) + "#definition/identity"), Services)
        : null;

    private static bool HasDeploymentManager(AgentResource resource) =>
        resource.Governance.ManagedBy is { Kind: ResourceManagementAuthorityKind.PackInstallation, Reference: { } reference }
        && reference.Contains("/" + PackDeploymentResource.ResourceKind + "/", StringComparison.Ordinal);

    private async Task<PackTrace?> ReadDeploymentTraceAsync(AgentResource resource, long request)
    {
        if (resource.ScopeRef is not { Kind: ResourceScopeKind.Workspace } owner || resource.Uid == Guid.Empty
            || resource.Governance.Origin is not { Kind: ResourceOriginKind.Pack, Reference: { } coordinate }
            || resource.Governance.ManagedBy?.Reference is not { } manager || !CanReadInventory(owner))
            return null;

        var names = coordinate.Split('/');
        if (names is not [{ Length: > 0 } publisher, { Length: > 0 } name]
            || resource.Namespace.Value != $"{publisher}.{name}")
            return null;
        var prefix = $"{owner.Value}/{PackDeploymentResource.ResourceKind}/";
        if (!manager.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var ids = manager[prefix.Length..].Split('/');
        if (ids.Length != 2 || !Guid.TryParseExact(ids[0], "N", out var installationUid) || installationUid == Guid.Empty
            || !Guid.TryParseExact(ids[1], "N", out var profileUid) || profileUid == Guid.Empty)
            return null;

        var identity = new PackIdentity(publisher, name);
        PackDeploymentInventoryRow row;
        PackDeploymentRelease? release;
        try
        {
            var found = await PacksClient.GetDeploymentInventoryAsync(owner, identity, profileUid, cancellation.Token);
            if (request != loadVersion || !CanReadInventory(owner)) return null;
            row = found.Deployment;
            if (row.Target != owner || row.InstallationUid != installationUid || row.Identity != identity
                || row.Deployment.Uid != profileUid || resource.Governance.AppliedBy is { } application
                    && (application.TargetScope != owner || application.Profile != row.Deployment.Profile))
                return null;
            if (found.ManagedInventory.Any(IsExactAgent)) release = row.ActiveRelease;
            else if (found.PartialEffects.Any(effect => effect.Kind == PackDeploymentEffectKind.Managed && IsExactAgent(effect.Resource)))
                release = row.LatestAttempt?.Release;
            else return null;
        }
        catch (Exception exception) when (exception is AgentstrationApiException or HttpRequestException or OperationCanceledException or NotSupportedException)
        {
            return null;
        }

        PackArchivePin? archive = null;
        if (release is not null && release.Version == resource.Governance.Origin.Version && ConsoleContext is { } context && PackImport.CanReview(context))
        {
            var expected = new PackArchivePin(identity, release.Version, $"sha256:{release.ArchiveSha256}");
            try
            {
                var catalogue = await PacksClient.ListRetainedVersionsAsync(identity, owner, null, cancellation.Token, expected.Version);
                if (request == loadVersion && CanReadInventory(owner) && catalogue.Items.Any(version => version.Archive == expected))
                    archive = expected;
            }
            catch (Exception exception) when (exception is AgentstrationApiException or HttpRequestException or OperationCanceledException or NotSupportedException) { }
        }
        return new(row, archive);

        bool IsExactAgent(PackDeploymentNativeReference entry) =>
            entry.Owner == owner && entry.Namespace == resource.Namespace && entry.Kind == resource.Kind && entry.Name == resource.Name
            && entry.Uid == resource.Uid && entry.Generation == resource.Generation;
    }

    private sealed record PackTrace(PackDeploymentInventoryRow Deployment, PackArchivePin? CatalogueArchive);
}
