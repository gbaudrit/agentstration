using System.Globalization;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Sources.Contracts;
using Agentstration.Tools;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Components.Pages;

public partial class BootstrapProfiles
{
    [SupplyParameterFromQuery(Name = "maintenance")] public string? MaintenanceAction { get; set; }
    [SupplyParameterFromQuery(Name = "maintenanceScope")] public string? MaintenanceScope { get; set; }
    [SupplyParameterFromQuery(Name = "maintenanceUid")] public string? MaintenanceUid { get; set; }
    [SupplyParameterFromQuery(Name = "maintenanceVersion")] public string? MaintenanceVersion { get; set; }
    [SupplyParameterFromQuery(Name = "maintenanceName")] public string? MaintenanceName { get; set; }
    [SupplyParameterFromQuery(Name = "maintenanceNamespace")] public string? MaintenanceNamespace { get; set; }
    [SupplyParameterFromQuery(Name = "maintenanceArchive")] public string? MaintenanceArchive { get; set; }
    [SupplyParameterFromQuery(Name = "maintenancePublisher")] public string? MaintenancePublisher { get; set; }
    [SupplyParameterFromQuery(Name = "maintenanceInstallation")] public string? MaintenanceInstallation { get; set; }

    private MaintenanceRoute? loadedMaintenanceRoute;
    private BootstrapProfileSelection? maintenanceSelection;
    private BootstrapApplicationTarget? maintenanceTarget;
    private ResourceLifecycleTarget? maintenanceResource;
    private PackUpgradeChoice? maintenancePack;
    private readonly Dictionary<string, string> upgradeProfiles = new(StringComparer.Ordinal);
    private string selectedSuccessor = string.Empty;
    private string successorVersion = string.Empty;
    private string? maintenanceError;
    private bool loadingMaintenance;
    private ElementReference maintenanceRegion;

    private bool MaintenanceMode => MaintenanceAction is not null;
    private MaintenanceRoute? CurrentMaintenanceRoute => MaintenanceAction is { } operation
        ? new(operation, MaintenanceScope, MaintenanceUid, MaintenanceVersion, MaintenanceName, MaintenanceNamespace, MaintenanceArchive,
            MaintenancePublisher, MaintenanceInstallation) : null;

    private string M(string key, params object[] arguments) => Services.GetRequiredService<IStringLocalizer<BootstrapMaintenanceStrings>>()[key, arguments].Value;

    private IReadOnlyList<BootstrapProfileSummary> ReplacementProfiles => maintenanceResource is { Version: null, Address.Kind: SchemaResourceKinds.Schema } resource
        ? view?.Catalog.Profiles.Where(profile => profile is { Valid: true, ResourceCount: 1, Bindings: [], Topology: [], UnitRoots: null or [], Infrastructure: null }
            && profile.Scope == MaintenanceProfileScope(resource.Address.ScopeRef)).ToArray() ?? [] : [];

    private async Task ReadMaintenanceRouteAsync()
    {
        if (ApplicationId is not null) return;
        var route = CurrentMaintenanceRoute;
        if (loadedMaintenanceRoute == route) return;
        loadedMaintenanceRoute = route;
        maintenanceSelection = null;
        maintenanceTarget = null;
        maintenanceResource = null;
        maintenancePack = null;
        maintenanceVariant = null;
        maintenanceDeletion = null;
        selectedPackVariant = string.Empty;
        selectedPackDefinitions.Clear();
        upgradeProfiles.Clear();
        selectedSuccessor = successorVersion = string.Empty;
        maintenanceError = null;
        loadingMaintenance = false;
        preview = null;
        previewSelection = null;
        confirmApply = false;
        if (route is null || view is null || denied) return;
        if (PackProfileLink is not null || AepSelectionId is not null || UnitMode || TrySourceSelection() is not null
            || !ResourceScopeRef.TryParse(route.Scope, out var owner) || owner.Value != route.Scope || !TryMaintenanceTarget(owner, out var target))
        {
            maintenanceError = "Unavailable";
            return;
        }

        loadingMaintenance = true;
        try
        {
            var resource = route.Operation switch
            {
                "resource" => await ReadLifecycleTargetAsync(route, owner, lifetime.Token),
                "delete" => await ReadDeletionTargetAsync(route, owner, lifetime.Token),
                _ => null
            };
            var pack = route.Operation == "pack" ? await ReadPackUpgradeAsync(route, owner, lifetime.Token) : null;
            var deployment = route.Operation is "pack-variant" or "pack-delete"
                ? await ReadPackDeploymentAsync(route, owner, lifetime.Token) : null;
            var variant = route.Operation == "pack-variant" && deployment is not null
                ? await ReadPackVariantAsync(deployment.Deployment, target, lifetime.Token) : null;
            var deletion = route.Operation == "pack-delete" && deployment is not null ? BuildPackDeletion(deployment) : null;
            if (route != CurrentMaintenanceRoute || lifetime.IsCancellationRequested) return;
            if (resource is null && pack is null && variant is null && deletion is null) { maintenanceError = "Unavailable"; return; }

            if (pack?.Profiles.Values.Any(choices => choices.Length == 0
                || choices.Select(profile => profile.Path).Distinct(StringComparer.Ordinal).Count() != choices.Length) == true)
            {
                maintenanceError = "MissingProfiles";
                return;
            }

            maintenanceResource = resource;
            maintenanceTarget = target;
            maintenancePack = pack;
            maintenanceVariant = variant;
            maintenanceDeletion = deletion;
            if (pack is not null)
                foreach (var group in pack.Profiles)
                    if (group.Value is [var only]) upgradeProfiles[group.Key] = only.Path;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is HttpRequestException or AgentstrationApiException or OperationCanceledException)
        {
            if (route == CurrentMaintenanceRoute && !lifetime.IsCancellationRequested) maintenanceError = "Unavailable";
        }
        finally { if (route == CurrentMaintenanceRoute) loadingMaintenance = false; }
    }

    private bool TryMaintenanceTarget(ResourceScopeRef owner, out BootstrapApplicationTarget? target)
    {
        target = owner.Kind switch
        {
            ResourceScopeKind.Workspace when view?.Workspaces.SingleOrDefault(workspace => workspace.WorkspaceId == owner.TargetId) is { } workspace
                => new(workspace.TenantId, workspace.WorkspaceId),
            ResourceScopeKind.Tenant when view?.Tenants.Any(tenant => tenant.Id == owner.TargetId) == true => new(owner.TargetId),
            _ => null
        };
        return owner == ResourceScopeRef.Instance || target is not null;
    }

    private async Task<ResourceLifecycleTarget?> ReadLifecycleTargetAsync(MaintenanceRoute route, ResourceScopeRef owner, CancellationToken token)
    {
        if (!Guid.TryParseExact(route.Uid, "D", out var uid) || uid == Guid.Empty || route.Version is { Length: > 128 }
            || Services.GetService<IResourceLifecycleClient>() is not { } lifecycle) return null;
        var snapshot = await lifecycle.GetAsync(uid, route.Version, token);
        return snapshot is { CanManage: true, State.IsListed: true, State.Target: var target }
            && target.Uid == uid && target.Version == route.Version && target.Address.ScopeRef == owner
            && BootstrapMaintenanceNavigation.SupportsLifecycleTarget(target) ? target : null;
    }

    private async Task<ResourceLifecycleTarget?> ReadDeletionTargetAsync(MaintenanceRoute route, ResourceScopeRef owner, CancellationToken token)
    {
        if (owner.Kind != ResourceScopeKind.Workspace || !Guid.TryParseExact(route.Uid, "D", out var uid) || uid == Guid.Empty
            || route.Name is not { Length: > 0 and <= 128 } || !TryMaintenanceNamespace(route.Namespace, out var ns)
            || Services.GetService<IToolCategoriesClient>() is not { } categories) return null;
        var exact = (await categories.GetCategoryAsync(owner, ns, route.Name, token)).Value;
        return exact.Uid == uid && exact.ScopeRef == owner && exact.Namespace == ns && exact.Name == route.Name
            && exact.Kind == ToolResourceKinds.ToolCategory && exact.Governance is { IsManaged: false, Origin.Kind: ResourceOriginKind.User }
            ? new(uid, new(owner, ns, ToolResourceKinds.ToolCategory, exact.Name)) : null;
    }

    private static bool TryMaintenanceNamespace(string? value, out ResourceNamespace ns)
    {
        try { ns = ResourceNamespace.Parse(value); }
        catch (ArgumentException) { ns = default; return false; }
        return ns.Value == value;
    }

    private async Task<PackUpgradeChoice?> ReadPackUpgradeAsync(MaintenanceRoute route, ResourceScopeRef owner, CancellationToken token)
    {
        if (owner.Kind != ResourceScopeKind.Workspace || BootstrapMaintenanceNavigation.ReadArchive(route.Archive) is not { } archive
            || !SourceSemanticVersion.TryParse(archive.Version, out var requested)
            || Services.GetService<IPacksClient>() is not { } packs) return null;
        var retained = await packs.GetRetainedVersionAsync(archive, owner, token);
        if (retained is not { ImportCatalogueUid: { } catalogue, ActiveRelease: { } release } || catalogue == Guid.Empty
            || retained.Archive != archive || !SourceSemanticVersion.TryParse(release.Version, out var current) || requested.CompareTo(current) <= 0)
            return null;

        var active = await ReadActivePackDeploymentsAsync(packs, owner, archive.Identity, token);
        if (active is not { Count: > 0 } || active[0].InstallationUid == Guid.Empty || active.Any(row => row.ActiveRelease != release
            || row.InstallationUid != active[0].InstallationUid || row.ActiveVariant != active[0].ActiveVariant || row.Deployment.Uid == Guid.Empty
            || row.LatestAttempt?.Status == PackDeploymentAttemptStatus.Running)
            || active.Select(row => row.Deployment.Profile).Distinct(StringComparer.Ordinal).Count() != active.Count) return null;
        if ((route.Installation is not null || route.Uid is not null)
            && (!Guid.TryParseExact(route.Installation, "D", out var expectedInstallation) || expectedInstallation != active[0].InstallationUid
                || !Guid.TryParseExact(route.Uid, "D", out var expectedProfile) || active.All(row => row.Deployment.Uid != expectedProfile))) return null;
        var profiles = active.OrderBy(row => row.Deployment.Profile, StringComparer.Ordinal).ToDictionary(row => row.Deployment.Profile,
            row => retained.Profiles.Where(profile => profile.Identity.Name == row.Deployment.Profile).ToArray(), StringComparer.Ordinal);
        return new(owner, retained, new(active[0].InstallationUid, new(archive.Identity, release.Version, "sha256:" + release.ArchiveSha256)),
            active[0].ActiveVariant, profiles);
    }

    private bool CanReviewUpgrade => maintenancePack is { } choice && choice.Profiles.Count == upgradeProfiles.Count
        && choice.Profiles.All(group => group.Value.Any(profile => upgradeProfiles.GetValueOrDefault(group.Key) == profile.Path));

    private void SelectUpgradeProfile(string profile, string path)
    {
        if (path.Length == 0) upgradeProfiles.Remove(profile);
        else upgradeProfiles[profile] = path;
    }

    private Task ReviewMaintenanceResourceAsync(bool replace = false)
    {
        if (maintenanceResource is not { } resource) return Task.CompletedTask;
        var selection = new BootstrapProfileSelection([], maintenanceTarget);
        if (replace)
        {
            if (ReplacementProfiles.SingleOrDefault(profile => profile.Name == selectedSuccessor) is not { } successor) return Task.CompletedTask;
            var version = string.IsNullOrWhiteSpace(successorVersion) ? null : successorVersion.Trim();
            selection = selection with
            {
                Composition = new(BootstrapCompositionContract.Format, successor.Scope, [new(successor.Version, successor.Digest, successor.Name)], []),
                DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, version is null ? 2 : 3)
                { Replace = new(resource) { SuccessorPublicationVersion = version } }
            };
        }
        else
        {
            var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1);
            selection = selection with
            {
                DeclarativePlanOptions = MaintenanceAction == "delete"
                ? options with { Delete = new(resource) } : options with { Unlist = new(resource) }
            };
        }
        return ReviewMaintenanceAsync(selection);
    }

    private Task ReviewPackUpgradeAsync()
    {
        if (!CanReviewUpgrade || maintenancePack is not { } choice) return Task.CompletedTask;
        var pins = choice.Profiles.Select(group => PackProfileNavigation.ProfilePin(choice.Version,
            group.Value.Single(profile => profile.Path == upgradeProfiles[group.Key]), null)).ToArray();
        return ReviewMaintenanceAsync(new([], maintenanceTarget)
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, pins, []),
            Variant = choice.Variant,
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 512) { PackUpgrade = choice.Request }
        });
    }

    private async Task ReviewMaintenanceAsync(BootstrapProfileSelection selection)
    {
        if (busy || loadingMaintenance || !MaintenanceMode || loadedMaintenanceRoute != CurrentMaintenanceRoute) return;
        maintenanceSelection = selection;
        inputSelections = [];
        await PreviewAsync();
    }

    private BootstrapPackVariantSwitchRequest? PackVariantToReview =>
        previewSelection is
        {
            Composition.Scope: BootstrapProfileScope.Workspace,
            DeclarativePlanOptions: { Mode: BootstrapDeclarativeSelectionMode.Explicit, PlannedWorkspace: null, AepPolicy: null }
        }
        && !IsMaintenanceSelection(previewSelection)
        && AuthoritativePlan is
        {
            Target.ExistingScope: not null, PackDeployments: [
            {
                DeploymentUid: { } uid,
                VariantComparison: { ActiveApplicationUid: var active, ActiveVariant: var previous, ModelChanges.Count: > 0 }
            } deployment]
        } plan
        && uid != Guid.Empty && active != Guid.Empty
        && (MaintenanceAction != "pack-variant" || maintenanceVariant is { } expected
            && plan.Target.ExistingScope == expected.Owner && uid == expected.InstallationUid && deployment.Archive == expected.Archive
            && active == expected.ActiveApplicationId && previous == expected.Current && deployment.Variant == previewSelection.Variant)
        && plan.Issues.Any(issue => issue.Code == "pack_deployment_variant_reconfiguration_required")
            ? new(uid, active, deployment.Archive) : null;

    private Task ReviewPackVariantAsync()
    {
        if (busy || inputsChanged || PackVariantToReview is not { } request
            || previewSelection is not { DeclarativePlanOptions: { } options } selection) return Task.CompletedTask;
        var reviewed = selection with { DeclarativePlanOptions = options with { PackVariantSwitch = request } };
        if (MaintenanceAction == "pack-variant") maintenanceSelection = reviewed;
        return PreviewSelectionAsync(reviewed);
    }

    private static BootstrapProfileScope MaintenanceProfileScope(ResourceScopeRef owner) => owner.Kind switch
    {
        ResourceScopeKind.Workspace => BootstrapProfileScope.Workspace,
        ResourceScopeKind.Tenant => BootstrapProfileScope.Tenant,
        _ => BootstrapProfileScope.Instance
    };

    private static bool IsMaintenanceSelection(BootstrapProfileSelection? selection) => selection?.DeclarativePlanOptions is
    { Replace: not null } or { Unlist: not null } or { Delete: not null } or { PackUpgrade: not null } or { PackVariantSwitch: not null };

    private static bool MatchesMaintenanceSelection(BootstrapDeclarativePlan plan, BootstrapProfileSelection selection) => selection.DeclarativePlanOptions switch
    {
        { Unlist: { } unlist } => plan.Actions is [{ Kind: BootstrapDeclarativeActionKind.Unlist, Unlist.Target: var target }] && target == unlist.Target,
        { Delete: { } delete } => MatchesDeletionSelection(plan, delete),
        { Replace: { } replace } => MatchesReplacementSelection(plan, selection, replace),
        { PackVariantSwitch: { } change } => selection.Composition is { Profiles.Count: > 0 } selected
            && plan.PackDeployments is [{ DeploymentUid: var uid, VariantTransition.PreviousApplicationId: var previous } variant]
            && uid == change.DeploymentUid && previous == change.ActiveApplicationUid && variant.Archive == change.Archive
            && variant.Variant == selection.Variant && selected.Profiles.All(profile => profile.Pack?.Selection.Archive == variant.Archive)
            && plan.Profiles.Count == selected.Profiles.Count
            && selected.Profiles.All(profile => plan.Profiles.Any(evidence => evidence.Pack == profile.Pack
                && evidence.ContentDigest == profile.Digest && evidence.Version == profile.Version)),
        { PackUpgrade: { } pack } => selection.Composition is { Profiles.Count: > 0 } composition
            && plan.PackDeployments is [{ DeploymentUid: var uid, Upgrade.PreviousArchive: var previous } upgrade]
            && uid == pack.DeploymentUid && previous == pack.PreviousArchive && upgrade.Variant == selection.Variant
            && composition.Profiles.All(profile => profile.Pack?.Selection.Archive == upgrade.Archive)
            && plan.Profiles.Count == composition.Profiles.Count
            && composition.Profiles.All(profile => plan.Profiles.Any(evidence => evidence.Pack == profile.Pack
                && evidence.ContentDigest == profile.Digest && evidence.Version == profile.Version)),
        _ => true
    };

    private static bool MatchesReplacementSelection(BootstrapDeclarativePlan plan, BootstrapProfileSelection selection,
        BootstrapReplacementRequest replace)
    {
        var retirement = plan.Actions.SingleOrDefault(action => action is
        { Kind: BootstrapDeclarativeActionKind.Unlist, Unlist: { SuccessorActionId: not null } retired }
            && retired.Target == replace.Predecessor && retired.AepPredecessor == replace.AepPredecessor)?.Unlist;
        if (retirement is null) return false;
        if (replace.AepPredecessor is not null)
            return selection.Composition is { Profiles: [], UnitRoots: [var unit] } && plan.Profiles.Count == 0
                && retirement.SuccessorPublicationActionId is null && replace.SuccessorPublicationVersion is null
                && plan.Actions.Any(action => action.Id == retirement.SuccessorActionId && action is
                { Kind: BootstrapDeclarativeActionKind.Create, Manifest: { ManagementIntent: ResourceManifestManagementIntent.ExtensionManaged } manifest }
                    && manifest.Catalog == unit);

        return selection.Composition?.Profiles is [var pin] && plan.Profiles is [var profile]
            && profile.Profile == pin.LocalProfile && profile.Version == pin.Version && profile.ContentDigest == pin.Digest
            && (retirement.SuccessorPublicationActionId is { } publication
                ? plan.Actions.Any(action => action.Id == publication && action.SchemaPublication?.Version == replace.SuccessorPublicationVersion)
                : replace.SuccessorPublicationVersion is null);
    }

    private static string UpgradeProfileLabel(PackAvailableProfile profile) => string.Create(CultureInfo.InvariantCulture,
        $"{profile.Identity.Namespace.Value}/{profile.Identity.Name}@{profile.Identity.Version}/{profile.Identity.Locale} · {profile.Path}");

    private sealed record MaintenanceRoute(string Operation, string? Scope, string? Uid, string? Version, string? Name, string? Namespace,
        string? Archive, string? Publisher, string? Installation);
    private sealed record PackUpgradeChoice(ResourceScopeRef Owner, PackAvailableVersion Version, BootstrapPackUpgradeRequest Request, string? Variant,
        IReadOnlyDictionary<string, PackAvailableProfile[]> Profiles);
}
