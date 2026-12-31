using System.Net;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components.Bootstrap;

public partial class BootstrapAepSelectionPanel
{
    [Parameter, EditorRequired] public string ExtensionId { get; set; } = string.Empty;
    [Parameter, EditorRequired] public ResourceScopeRef Owner { get; set; }
    [Parameter, EditorRequired] public string ContextKey { get; set; } = string.Empty;
    [Parameter] public Guid? InstanceId { get; set; }
    [Parameter] public Guid? RegistrationUid { get; set; }
    [Parameter] public Guid? StageId { get; set; }
    [Parameter] public EventCallback StageCancelled { get; set; }

    private PanelContext? loaded;
    private CancellationTokenSource? active;
    private IReadOnlyList<TargetChoice> targets = [];
    private TargetChoice? target;
    private BootstrapAepSelectionCatalogue? catalogue;
    private IReadOnlyList<ExtensionInventoryItemResponse> peers = [];
    private Guid? peerId;
    private IReadOnlyList<BootstrapCatalogUnitPin> localCandidates = [], peerCandidates = [], sourceCandidates = [], roots = [];
    private IReadOnlyList<ScopedBootstrapApplication> history = [];
    private readonly List<BootstrapAepProfilePreviewRequest> profileRoots = [];
    private readonly Dictionary<BootstrapAepProfilePreviewRequest, CancellationTokenSource> profileReads = [];
    private readonly Dictionary<BootstrapAepProfilePreviewRequest, BootstrapProfileSummary> profiles = [];
    private BootstrapProfileSelection? selection;
    private bool loading;
    private bool readingPeer;
    private bool readingSource;
    private string? error;

    private AepProvisionalInstallationPin? ExactStage => catalogue is { } current && current.Units.Select(unit => unit.ProvisionalAep?.Installation)
        .Concat(current.Profiles.Select(profile => profile.Provisional?.Catalogue.Installation)).OfType<AepProvisionalInstallationPin>()
        .Distinct().ToArray() is [var stage] && stage.StageId == StageId ? stage : null;

    protected override async Task OnParametersSetAsync()
    {
        var context = new PanelContext(ContextKey, ExtensionId, Owner, InstanceId, StageId, RegistrationUid);
        if (context == loaded) return;
        loaded = context;
        ResetSelection();
        targets = [];
        target = null;
        error = null;
        using var request = BeginRead();
        try
        {
            var available = await Client.GetAsync(request.Token);
            if (request != active) return;
            targets = AllowedTargets(available, context.Owner, context.StageId is not null);
            target = targets.FirstOrDefault(choice => choice.Scope == context.Owner);
            if (target is null) { error = "TargetUnavailable"; return; }
            await ReadCatalogueAsync(context, target, request);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (AgentstrationApiException exception) { if (request == active) error = CatalogueError(exception); }
        catch (HttpRequestException) { if (request == active) error = "Unavailable"; }
        finally { EndRead(request); }
    }

    private async Task SelectTargetAsync(string value)
    {
        var choice = targets.SingleOrDefault(candidate => candidate.Scope.Value == value);
        if (StageId is not null || choice is null || target == choice) return;
        target = choice;
        await LoadCatalogueAsync();
    }

    private async Task LoadCatalogueAsync()
    {
        if (loaded is not { } context || target is not { } choice) return;
        ResetSelection();
        using var request = BeginRead();
        try { await ReadCatalogueAsync(context, choice, request); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (AgentstrationApiException exception) { if (request == active) error = CatalogueError(exception); }
        catch (HttpRequestException) { if (request == active) error = "Unavailable"; }
        finally { EndRead(request); }
    }

    private async Task ReadCatalogueAsync(PanelContext context, TargetChoice choice, CancellationTokenSource request)
    {
        var token = request.Token;
        var contents = Client.BrowseAepCatalogueAsync(new(choice.Target, context.ExtensionId, context.InstanceId, context.StageId), token);
        var installed = OptionalReadAsync(() => Extensions.GetExtensionInventoryAsync(token));
        var local = choice.Scope.Kind == ResourceScopeKind.Workspace ? ReadLocalAsync(token) : Task.FromResult<IReadOnlyList<BootstrapCatalogUnitPin>>([]);
        var records = context.RegistrationUid is { } registration ? OptionalReadAsync(() => Client.FindExtensionApplicationsAsync(choice.Scope, registration, token))
            : Task.FromResult<IReadOnlyList<ScopedBootstrapApplication>>([]);
        await Task.WhenAll(contents, installed, local, records);
        if (request != active) return;
        var exact = await contents;
        if (!MatchesCatalogue(exact, context, choice)) { error = "Unavailable"; return; }
        catalogue = exact;
        localCandidates = await local;
        history = (await records).Where(application => application.Scope == choice.Scope).ToArray();
        peers = (await installed).Where(peer => peer.EnrollmentStatus == AepEnrollmentState.Available
            && peer.EnrollmentInstanceId is { } id && id != context.InstanceId && peer.RegistrationScopeRef is { } owner
            && ContainsTarget(owner, choice)).DistinctBy(peer => peer.EnrollmentInstanceId).ToArray();
        RebuildSelection();
    }

    private async Task<IReadOnlyList<BootstrapCatalogUnitPin>> ReadLocalAsync(CancellationToken token)
    {
        try
        {
            var (index, installation) = await Client.BrowseLocalUnitsAsync(token);
            return index.Entries.Select(entry => new BootstrapCatalogUnitPin(new(index.Pin.Identity, entry.Identity),
                index.Pin.IndexDigest, entry.ContentDigest, entry.CanonicalDigest, installation)).ToArray();
        }
        catch (AgentstrationApiException) { return []; }
        catch (HttpRequestException) { return []; }
    }

    private static async Task<IReadOnlyList<T>> OptionalReadAsync<T>(Func<Task<IReadOnlyList<T>>> read)
    {
        try { return await read(); }
        catch (AgentstrationApiException) { return []; }
        catch (HttpRequestException) { return []; }
    }

    private static bool MatchesCatalogue(BootstrapAepSelectionCatalogue catalogue, PanelContext context, TargetChoice target)
    {
        bool Matches(BootstrapAepCataloguePin? installed, BootstrapProvisionalAepCataloguePin? staged) => context.StageId is { } stage
            ? installed is null && staged is { Installation: var provisional } && provisional.StageId == stage
                && provisional.TargetScope == target.Scope && provisional.ExtensionId == context.ExtensionId
            : staged is null && installed is { Installation: var existing } && existing.InstanceId == context.InstanceId
                && existing.ExtensionId == context.ExtensionId && (context.RegistrationUid is null || existing.Registration.Uid == context.RegistrationUid);
        return catalogue.Units.All(unit => Matches(unit.Aep, unit.ProvisionalAep))
            && catalogue.Profiles.All(profile => profile.Target == target.Target && Matches(profile.Enrolled?.Catalogue, profile.Provisional?.Catalogue));
    }

    private async Task SelectPeerAsync(string value)
    {
        if (target is not { } choice || loaded is not { } context) return;
        var peer = Guid.TryParse(value, out var id) ? peers.SingleOrDefault(item => item.EnrollmentInstanceId == id) : null;
        peerId = peer?.EnrollmentInstanceId;
        peerCandidates = [];
        error = null;
        readingPeer = peer is not null;
        RebuildSelection();
        if (peer?.EnrollmentInstanceId is not { } instance)
        {
            active?.Cancel();
            active = null;
            loading = false;
            return;
        }
        using var request = BeginRead();
        try
        {
            var result = await Client.BrowseAepCatalogueAsync(new(choice.Target, peer.ExtensionId, InstanceId: instance), request.Token);
            if (request == active && loaded == context && target == choice && peerId == instance) peerCandidates = result.Units;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (AgentstrationApiException) { if (request == active) error = "PeerUnavailable"; }
        catch (HttpRequestException) { if (request == active) error = "PeerUnavailable"; }
        finally
        {
            if (request == active) { readingPeer = false; EndRead(request); RebuildSelection(); }
        }
    }

    private async Task SetProfileAsync(BootstrapAepProfilePreviewRequest profile, bool selected)
    {
        if (target is not { } choice || catalogue?.Profiles.Contains(profile) != true) return;
        if (!selected)
        {
            profileRoots.Remove(profile);
            if (profileReads.Remove(profile, out var previous)) previous.Cancel();
            RebuildSelection();
            return;
        }
        if (profileRoots.Count >= 16 || profileRoots.Contains(profile)) return;
        profileRoots.Add(profile);
        if (profiles.ContainsKey(profile)) { RebuildSelection(); return; }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        profileReads.Add(profile, request);
        RebuildSelection();
        error = null;
        try
        {
            var summary = await Client.GetAepProfileAsync(profile, request.Token);
            if (profileReads.GetValueOrDefault(profile) != request) return;
            if (!summary.Valid || summary.Scope != choice.ScopeKind || summary.Name != ProfileName(profile) || summary.Version != ProfileVersion(profile))
            {
                profileRoots.Remove(profile);
                error = "ProfileUnavailable";
            }
            else profiles[profile] = summary;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception exception) when (exception is AgentstrationApiException or HttpRequestException)
        {
            if (profileReads.GetValueOrDefault(profile) == request && profileRoots.Remove(profile)) error = "ProfileUnavailable";
        }
        finally
        {
            if (profileReads.GetValueOrDefault(profile) == request) { profileReads.Remove(profile); RebuildSelection(); }
        }
    }

    private void RebuildSelection() => selection = target is not { } choice || catalogue is null
        || profileRoots.Any(profile => !profiles.ContainsKey(profile)) || readingPeer || readingSource ? null
        : new([], choice.Target)
        {
            Composition = new(BootstrapCompositionContract.Format, choice.ScopeKind,
                profileRoots.Select(profile => new BootstrapPinnedProfile(ProfileVersion(profile), profiles[profile].Digest)
                { Aep = profile.Enrolled, ProvisionalAep = profile.Provisional }).ToArray(), roots)
            { DependencyCandidates = localCandidates.Concat(peerCandidates).Concat(sourceCandidates).Distinct().ToArray() },
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 512)
        };

    private void RecordRoots(IReadOnlyList<BootstrapCatalogUnitPin> selected) => roots = selected;

    private void SetSourceCandidates(IReadOnlyList<BootstrapCatalogUnitPin> candidates)
    {
        sourceCandidates = candidates;
        RebuildSelection();
    }

    private void SetSourceLoading(bool value)
    {
        readingSource = value;
        RebuildSelection();
    }

    private void Review(BootstrapResourceSelectionPreview preview)
    {
        if (target?.Scope != preview.Preview.DeclarativePlan?.Target.ExistingScope || selection?.Composition is not { } draft
            || preview.Selection.Composition is not { } current || !draft.Profiles.SequenceEqual(current.Profiles) || !roots.SequenceEqual(current.UnitRoots)) return;
        if (StageId is { } id && preview.Preview.DeclarativePlan?.Actions.Any(action => action.Kind == BootstrapDeclarativeActionKind.Enroll
            && action.ProvisionalCatalogues is { Count: > 0 } pins && pins.All(pin => pin.Installation.StageId == id)) != true)
        {
            error = "StageUnavailable";
            return;
        }
        Navigation.NavigateTo(Handoff.Stage(preview, Navigation.ToBaseRelativePath(Navigation.Uri)));
    }

    private async Task CancelStageAsync(AepProvisionalInstallationPin stage)
    {
        if (target is not { } choice || stage != ExactStage) return;
        using var request = BeginRead();
        try
        {
            var cancelled = await Client.CancelAepCatalogueAsync(new(choice.Target, stage), request.Token);
            if (request != active) return;
            if (!cancelled) { error = "CannotDiscardStage"; return; }
            ResetSelection();
            await StageCancelled.InvokeAsync();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (AgentstrationApiException) { if (request == active) error = "CannotDiscardStage"; }
        catch (HttpRequestException) { if (request == active) error = "CannotDiscardStage"; }
        finally { EndRead(request); }
    }

    private readonly CancellationTokenSource lifetime = new();

    private CancellationTokenSource BeginRead()
    {
        active?.Cancel();
        error = null;
        loading = true;
        return active = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
    }

    private void EndRead(CancellationTokenSource request)
    {
        if (request == active) { active = null; loading = false; }
    }

    private void ResetSelection()
    {
        catalogue = null;
        peers = [];
        peerId = null;
        localCandidates = peerCandidates = sourceCandidates = roots = [];
        selection = null;
        history = [];
        foreach (var request in profileReads.Values) request.Cancel();
        profileReads.Clear();
        profileRoots.Clear();
        profiles.Clear();
        readingPeer = readingSource = false;
    }

    private string CatalogueError(AgentstrationApiException exception) => exception.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
        ? "AccessDenied" : StageId is not null ? "StageUnavailable" : "Unavailable";

    private IReadOnlyList<TargetChoice> AllowedTargets(BootstrapManagementView view, ResourceScopeRef owner, bool exact) =>
        new[] { new TargetChoice(ResourceScopeRef.Instance, null, BootstrapProfileScope.Instance, T("Instance")) }
            .Concat(view.Tenants.Select(tenant => new TargetChoice(ResourceScopeRef.Tenant(tenant.Id), new(tenant.Id), BootstrapProfileScope.Tenant, tenant.DisplayName)))
            .Concat(view.Workspaces.Select(workspace => new TargetChoice(ResourceScopeRef.Workspace(workspace.WorkspaceId),
                new(workspace.TenantId, workspace.WorkspaceId), BootstrapProfileScope.Workspace, $"{workspace.TenantDisplayName} / {workspace.WorkspaceDisplayName}")))
            .Where(choice => exact ? choice.Scope == owner : ContainsTarget(owner, choice)).ToArray();

    private static bool ContainsTarget(ResourceScopeRef owner, TargetChoice choice) => owner == ResourceScopeRef.Instance || owner == choice.Scope
        || choice.Target?.TenantId is { } tenant && owner == ResourceScopeRef.Tenant(tenant);

    private static string ProfileName(BootstrapAepProfilePreviewRequest profile) => profile.Enrolled?.Name ?? profile.Provisional!.Name;
    private static string ProfileVersion(BootstrapAepProfilePreviewRequest profile) => profile.Enrolled?.Version ?? profile.Provisional!.Version;
    private static string ProfileOrigin(BootstrapAepProfilePreviewRequest profile)
    {
        if (profile.Enrolled is { } enrolled) return $"{enrolled.Catalogue.Namespace}@{enrolled.Catalogue.Version} · {enrolled.Version} · {enrolled.Locale}";
        var staged = profile.Provisional!;
        return $"{staged.Catalogue.Namespace}@{staged.Catalogue.Version} · {staged.Version} · {staged.Locale}";
    }

    private string T(string key) => Localizer[$"Provisioning.{key}"];

    public void Dispose()
    {
        active = null;
        ResetSelection();
        lifetime.Cancel();
        lifetime.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed record PanelContext(string Key, string ExtensionId, ResourceScopeRef Owner, Guid? InstanceId, Guid? StageId, Guid? RegistrationUid);
    private sealed record TargetChoice(ResourceScopeRef Scope, BootstrapApplicationTarget? Target, BootstrapProfileScope ScopeKind, string Label);
}
