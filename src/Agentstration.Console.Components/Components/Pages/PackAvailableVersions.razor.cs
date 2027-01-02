using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace Agentstration.Web.Components.Pages;

public partial class PackAvailableVersions
{
    [Parameter] public Guid? ProjectId { get; set; }
    [Parameter] public Guid? BuildId { get; set; }
    [SupplyParameterFromQuery(Name = "scopeRef")] public string? BuildScope { get; set; }
    [SupplyParameterFromQuery(Name = "publisher")] public string? Publisher { get; set; }
    [SupplyParameterFromQuery(Name = "packName")] public string? PackName { get; set; }
    [SupplyParameterFromQuery(Name = "version")] public string? Version { get; set; }
    [SupplyParameterFromQuery(Name = "archiveDigest")] public string? ArchiveDigest { get; set; }
    [SupplyParameterFromQuery(Name = "returnUrl")] public string? ReturnUrl { get; set; }
    [SupplyParameterFromQuery(Name = "installationUid")] public Guid? InstallationUid { get; set; }

    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<int, PackAvailableVersionCursor> cursors = [];
    private CancellationTokenSource? activeRequest;
    private PackAvailableVersionPage? result;
    private ResourceLoadState loadState = new(ResourceLoadStatus.Loading);
    private CollectionQuery query = new();
    private string? loadedKey;
    private bool interactive, disposed;

    private bool IsBuild => ProjectId is not null;
    private BootstrapPackBuildOrigin? BuildOrigin => ProjectId is { } project && BuildId is { } build
        && ResourceScopeRef.TryParse(BuildScope, out var owner) && owner.Kind == ResourceScopeKind.Workspace && owner.Value == BuildScope
        ? new(owner, project, build) : null;
    private ResourceScopeRef? WorkspaceContext => BuildOrigin?.Owner ?? PackDeploymentPresentation.Workspace(Context);
    private string RequestKey => $"{Context.Current?.UserId:D}|{Context.Current?.SelectedScopeRef}|{ProjectId:D}|{BuildId:D}|{BuildScope}|{Publisher}|{PackName}|{Version}|{ArchiveDigest}";
    private string? AgentReturn
    {
        get
        {
            if (IsBuild || !PackImport.CanReview(Context) || WorkspaceContext is not { } target || ConsoleResourceUrls.LocalReturnUrl(ReturnUrl) is not { } route)
                return null;
            var parts = route.Split(['?', '#'], 3);
            if (parts.Length < 2 || parts[0].Split('/') is not ["", "namespaces", { Length: > 0 }, "agents", { Length: > 0 }])
                return null;
            var query = QueryHelpers.ParseQuery(parts[1]);
            return query.TryGetValue("scopeRef", out var owner) && owner.Count == 1 && owner[0] == target.Value ? route : null;
        }
    }
    private (string Path, Guid Profile, PackIdentity Identity)? DeploymentReturn
    {
        get
        {
            if (IsBuild || !PackImport.CanReview(Context) || WorkspaceContext is not { } target
                || InstallationUid is not { } installation || installation == Guid.Empty
                || ConsoleResourceUrls.LocalReturnUrl(ReturnUrl) is not { } route) return null;
            var parts = route.Split(['?', '#'], 3);
            if (parts.Length < 2 || parts[0].Split('/') is not ["", "packs", "deployments", var publisher, var name, var uid]
                || !Guid.TryParseExact(uid, "D", out var profile) || profile == Guid.Empty) return null;
            var query = QueryHelpers.ParseQuery(parts[1]);
            return query.TryGetValue("scopeRef", out var owner) && owner.Count == 1 && owner[0] == target.Value
                ? (route, profile, new(Uri.UnescapeDataString(publisher), Uri.UnescapeDataString(name))) : null;
        }
    }
    private string BackLink => AgentReturn ?? ResourceOwnershipContext.PreserveNavigation(DeploymentReturn?.Path ?? (BuildOrigin is { } build
        ? $"/pack-projects/{build.ProjectUid:D}?scopeRef={Uri.EscapeDataString(build.Owner.Value)}#builds" : "/packs"), Services);
    private IReadOnlyList<PackAvailableVersion> Items => result?.Items ?? [];
    private CollectionPagination? Pagination => IsBuild || result is null ? null : new(query.Page, 20, result.Next is not null);
    private IReadOnlyList<CollectionFilter> Filters => IsBuild ? [] : [new("publisher", T("Publisher")), new("packName", T("Pack"))];

    protected override async Task OnInitializedAsync()
    {
        await Context.EnsureLoadedAsync(lifetime.Token);
        if (!disposed) Context.Changed += ContextChanged;
    }

    protected override Task OnParametersSetAsync()
    {
        if (loadedKey == RequestKey) return Task.CompletedTask;
        query = new CollectionQuery().WithFilter("publisher", new(Publisher ?? "")).WithFilter("packName", new(PackName ?? ""));
        return ResetAndLoadAsync();
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (!firstRender) return;
        interactive = true;
        StateHasChanged();
    }

    private Task ChangeQueryAsync(CollectionQuery next)
    {
        if (IsBuild) { query = next; return LoadAsync(); }
        if (!query.HasSameCriteria(next))
        {
            query = next with { Page = 1 };
            var publisher = query.Filter("publisher").Value.Trim();
            var name = query.Filter("packName").Value.Trim();
            Navigation.NavigateTo(Navigation.GetUriWithQueryParameters(new Dictionary<string, object?>
            {
                ["publisher"] = publisher.Length > 0 ? publisher : null,
                ["packName"] = name.Length > 0 ? name : null,
                ["version"] = null,
                ["archiveDigest"] = null
            }), replace: true);
            return ResetAndLoadAsync();
        }
        if (next.Page < 1 || next.Page > 1 && !cursors.ContainsKey(next.Page)) return Task.CompletedTask;
        query = next;
        return LoadAsync();
    }

    private Task ResetAndLoadAsync()
    {
        cursors.Clear();
        query = query with { Page = 1 };
        return LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (disposed) return;
        activeRequest?.Cancel();
        activeRequest?.Dispose();
        activeRequest = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = activeRequest.Token;
        var key = loadedKey = RequestKey;
        result = null;
        if (Context.Error is not null) { loadState = new(ResourceLoadStatus.Failed); return; }
        if (IsBuild && !Context.HasPermission(AuthorizationPermissions.ResourcesRead) || !IsBuild && !PackImport.CanReview(Context))
        { loadState = new(ResourceLoadStatus.Forbidden); return; }
        loadState = new(ResourceLoadStatus.Loading);
        try
        {
            var page = IsBuild ? await ReadBuildAsync(token) : await ReadRetainedAsync(token);
            if (disposed || token.IsCancellationRequested || RequestKey != key) return;
            result = page;
            cursors.Remove(query.Page + 1);
            if (page.Next is { } next) cursors[query.Page + 1] = next;
            loadState = new(ResourceLoadStatus.Ready);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is HttpRequestException or AgentstrationApiException or OperationCanceledException)
        {
            if (!disposed && !token.IsCancellationRequested && RequestKey == key)
                loadState = PackDeploymentPresentation.LoadFailure(exception);
        }
    }

    private async Task<PackAvailableVersionPage> ReadBuildAsync(CancellationToken token)
    {
        if (BuildOrigin is not { } build || string.IsNullOrWhiteSpace(Publisher) || string.IsNullOrWhiteSpace(PackName)
            || string.IsNullOrWhiteSpace(Version) || string.IsNullOrWhiteSpace(ArchiveDigest)) return new([], null);
        var pin = new PackArchivePin(new(Publisher, PackName), Version, ArchiveDigest);
        var version = await Client.GetBuildProfilesAsync(build.Owner, build.ProjectUid, build.BuildUid, pin, token);
        if (version.Archive != pin) throw new HttpRequestException(T("Catalogue.ReadFailed"));
        if (string.IsNullOrWhiteSpace(query.Search)) return new([version], null);
        var matches = version.Profiles.Where(profile => profile.Identity.Name.Contains(query.Search, StringComparison.OrdinalIgnoreCase)
            || profile.Identity.Locale.Contains(query.Search, StringComparison.OrdinalIgnoreCase)).ToArray();
        return new(matches.Length > 0 ? [version with { Profiles = matches }] : [], null);
    }

    private async Task<PackAvailableVersionPage> ReadRetainedAsync(CancellationToken token)
    {
        var publisher = query.Filter("publisher").Value.Trim();
        var name = query.Filter("packName").Value.Trim();
        if ((publisher.Length == 0) != (name.Length == 0))
            return new([], null);
        PackIdentity? filter = publisher.Length == 0 ? null : new(publisher, name);
        var exactVersion = publisher == Publisher && name == PackName ? Version : null;
        if (exactVersion is not null && ArchiveDigest is not null && filter is { } identity)
        {
            var exact = new PackArchivePin(identity, exactVersion, ArchiveDigest);
            var retained = await Client.GetRetainedVersionAsync(exact, WorkspaceContext, token);
            return new(retained?.Archive == exact ? [retained] : [], null);
        }
        return await Client.ListRetainedVersionsAsync(filter, WorkspaceContext, cursors.GetValueOrDefault(query.Page), token, exactVersion);
    }

    private static string AvailabilityKey(PackAvailableVersion version)
    {
        if (version.ActiveRelease is not { } current) return "Catalogue.Available";
        if (version.Archive.Version == current.Version && version.Archive.ArchiveDigest == $"sha256:{current.ArchiveSha256}")
            return "Catalogue.Active";
        return SourceSemanticVersion.TryParse(version.Archive.Version, out var available)
            && SourceSemanticVersion.TryParse(current.Version, out var active) && available.CompareTo(active) > 0
            ? "Catalogue.NewerVersion" : "Catalogue.Available";
    }

    private string? UpgradeLink(PackAvailableVersion version)
    {
        if (IsBuild || WorkspaceContext is not { } target || !PackImport.CanReview(Context) || version.ImportCatalogueUid is null
            || AvailabilityKey(version) != "Catalogue.NewerVersion") return null;
        var deployment = DeploymentReturn;
        if (InstallationUid is not null && (deployment is null || deployment.Value.Identity != version.Archive.Identity)) return null;
        return ResourceOwnershipContext.PreserveNavigation(BootstrapMaintenanceNavigation.ForArchive(target, version.Archive,
            InstallationUid, deployment?.Profile), Services);
    }

    private string T(string key, params object[] arguments) => Localizer[key, arguments].Value;
    private string ProfileLink(PackAvailableVersion version, PackAvailableProfile profile) =>
        ResourceOwnershipContext.PreserveNavigation(PackProfileNavigation.ForBootstrap(version, profile, BuildOrigin), Services);

    private void ContextChanged()
    {
        if (disposed) return;
        _ = InvokeAsync(async () => { var load = ResetAndLoadAsync(); StateHasChanged(); await load; StateHasChanged(); });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Context.Changed -= ContextChanged;
        lifetime.Cancel();
        activeRequest?.Dispose();
        lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
