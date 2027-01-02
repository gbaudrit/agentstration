using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Components.Bootstrap;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components.Pages;

public partial class BootstrapProfiles
{
    [SupplyParameterFromQuery(Name = "units")] public bool UnitMode { get; set; }
    private UnitCatalogueRoute? unitRoute;
    private CancellationTokenSource? activeUnitBrowse;
    private ElementReference unitPreparationRegion;
    private bool loadingUnitCatalogues;
    private bool missingUnitCatalogues;
    private BootstrapTargetWorkspace? unitTarget;
    private IReadOnlyList<BootstrapCatalogUnitPin> unitCatalogue = [];
    private IReadOnlyList<BootstrapCatalogUnitPin> unitRoots = [];
    private readonly List<BootstrapProfileSummary> unitProfiles = [];
    private BootstrapProfileSelection? unitSelection;
    private BootstrapProfileSelection? unitPreviewSelection;

    private IReadOnlyList<BootstrapTargetWorkspace> UnitTargets => (view?.Workspaces ?? [])
        .Where(workspace => unitRoute?.Source is not { } source || SourceVisibleAt(source.ScopeRef, workspace)).ToArray();

    private IReadOnlyList<BootstrapProfileSummary> UnitProfiles => (view?.Catalog.Profiles ?? [])
        .Where(profile => profile.Valid && profile.Scope == BootstrapProfileScope.Workspace
            && profile.Infrastructure is null && profile.Bindings.Count == 0).ToArray();

    private static bool SourceVisibleAt(ResourceScopeRef owner, BootstrapTargetWorkspace target) =>
        owner == ResourceScopeRef.Instance || owner == ResourceScopeRef.Tenant(target.TenantId) || owner == ResourceScopeRef.Workspace(target.WorkspaceId);

    private UnitCatalogueRoute? RequestedUnitCatalogues() => !UnitMode || MaintenanceMode ? null
        : new(SourceName is not null || SourceScope is not null || SourceCatalog is not null || SourceSnapshotUid is not null, TryUnitSource());

    private SourceCatalogContentSelection? TryUnitSource()
    {
        if (!ResourceScopeRef.TryParse(SourceScope, out var owner) || string.IsNullOrWhiteSpace(SourcePublisher) || string.IsNullOrWhiteSpace(SourceName)
            || SourceVersionUid is not { } version || version == Guid.Empty || SourceSnapshotUid is not { } snapshot || snapshot == Guid.Empty
            || string.IsNullOrWhiteSpace(SourceChannel) || string.IsNullOrWhiteSpace(SourceCatalog)) return null;
        return new(owner, SourcePublisher, SourceName, version, SourceChannel, snapshot, SourceCatalogKinds.ResourceManifest, SourceCatalog);
    }

    private async Task ReadUnitCataloguesAsync(bool retry = false)
    {
        var route = RequestedUnitCatalogues();
        if (unitRoute == route && !retry) return;
        activeUnitBrowse?.Cancel();
        activeUnitBrowse = null;
        if (unitRoute != route)
        {
            unitTarget = null;
            unitRoots = [];
            unitProfiles.Clear();
            ResetUnitPreview();
        }
        unitRoute = route;
        unitCatalogue = [];
        missingUnitCatalogues = loadingUnitCatalogues = false;
        if (route is null) return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        activeUnitBrowse = request;
        loadingUnitCatalogues = true;
        var local = ReadAvailableAsync(async () =>
        {
            var (index, installation) = await Client.BrowseLocalUnitsAsync(request.Token);
            return Pins(index, installation);
        });
        var source = route.Source is { } exact ? ReadAvailableAsync(async () =>
        {
            var result = await Client.BrowseSourceUnitsAsync(exact, request.Token);
            return result is { ManifestIndex: { } index, Provenance: { } origin }
                ? Pins(index, source: new(exact, origin.SourceUid, origin.SnapshotDigest)) : null;
        }) : Task.FromResult<BootstrapCatalogUnitPin[]?>(null);
        try
        {
            await Task.WhenAll(local, source);
            if (activeUnitBrowse != request || route != RequestedUnitCatalogues()) return;
            var localPins = await local;
            var sourcePins = await source;
            unitCatalogue = [.. localPins ?? [], .. sourcePins ?? []];
            missingUnitCatalogues = localPins is null || route.ExpectsSource && sourcePins is null;
            unitRoots = unitRoots.Where(unitCatalogue.Contains).ToArray();
            BuildUnitSelection();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (activeUnitBrowse == request) { activeUnitBrowse = null; loadingUnitCatalogues = false; }
        }
    }

    private static async Task<BootstrapCatalogUnitPin[]?> ReadAvailableAsync(Func<Task<BootstrapCatalogUnitPin[]?>> read)
    {
        try { return await read(); }
        catch (AgentstrationApiException) { return null; }
        catch (HttpRequestException) { return null; }
    }

    private static BootstrapCatalogUnitPin[] Pins(ResourceManifestCatalogIndex index, Guid? installation = null, BootstrapSourceUnitPin? source = null) =>
        index.Entries.Select(entry => new BootstrapCatalogUnitPin(new(index.Pin.Identity, entry.Identity), index.Pin.IndexDigest,
            entry.ContentDigest, entry.CanonicalDigest, installation, source)).ToArray();

    private Task RetryUnitCataloguesAsync() => ReadUnitCataloguesAsync(retry: true);

    private void SetUnitTarget(string value)
    {
        unitTarget = Guid.TryParse(value, out var id) ? UnitTargets.SingleOrDefault(workspace => workspace.WorkspaceId == id) : null;
        unitRoots = [];
        BuildUnitSelection();
    }

    private void SetUnitProfile(BootstrapProfileSummary profile, bool selected)
    {
        if (selected && unitProfiles.Count < 16 && !unitProfiles.Contains(profile)) unitProfiles.Add(profile);
        if (!selected) unitProfiles.Remove(profile);
        BuildUnitSelection();
    }

    private void BuildUnitSelection()
    {
        ResetUnitPreview();
        unitSelection = unitTarget is not { } workspace ? null : new([], new(workspace.TenantId, workspace.WorkspaceId))
        {
            Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace,
                unitProfiles.Select(profile => new BootstrapPinnedProfile(profile.Version, profile.Digest, profile.Name)).ToArray(), unitRoots),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 512)
        };
    }

    private void ResetUnitPreview()
    {
        unitPreviewSelection = previewSelection = null;
        preview = null;
        confirmApply = false;
        inputSelections = [];
    }

    private void RecordUnitRoots(IReadOnlyList<BootstrapCatalogUnitPin> roots) => unitRoots = roots;

    private void ReviewUnitSelection(BootstrapResourceSelectionPreview result)
    {
        if (!UnitMode || unitSelection?.Target != result.Selection.Target || screen != BootstrapScreen.Prepare
            || unitSelection?.Composition is not { } expected || result.Selection.Composition is not { } reviewed
            || !expected.Profiles.SequenceEqual(reviewed.Profiles) || !unitRoots.SequenceEqual(reviewed.UnitRoots)) return;
        preview = result.Preview;
        unitPreviewSelection = previewSelection = result.Selection;
        unitSelection = result.Selection with { Inputs = null };
        previewPage = 1;
        requestId = Guid.NewGuid();
        inputsChanged = false;
        confirmApply = false;
        screen = BootstrapScreen.Preview;
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameters(new Dictionary<string, object?> { ["stage"] = "preview", ["applicationId"] = null }));
    }

    private sealed record UnitCatalogueRoute(bool ExpectsSource, SourceCatalogContentSelection? Source);
}
