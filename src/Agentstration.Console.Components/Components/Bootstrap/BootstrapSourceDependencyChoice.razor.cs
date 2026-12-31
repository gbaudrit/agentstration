using System.Globalization;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components.Bootstrap;

public partial class BootstrapSourceDependencyChoice
{
    [Parameter, EditorRequired] public ResourceScopeRef Target { get; set; }
    [Parameter] public Guid? TenantId { get; set; }
    [Parameter] public EventCallback<IReadOnlyList<BootstrapCatalogUnitPin>> CandidatesChanged { get; set; }
    [Parameter] public EventCallback<bool> LoadingChanged { get; set; }

    private IReadOnlyList<SourceConsoleListItem>? sources;
    private SourceConsoleListItem? source;
    private SourceConsoleDetailView? detail;
    private IReadOnlyList<SourceVersionResource> Versions { get; set; } = [];
    private Guid? version;
    private string snapshotOption = string.Empty;
    private CancellationTokenSource? active;
    private bool busy;
    private bool failed;

    private IReadOnlyList<SnapshotChoice> Snapshots => detail is { } loaded && loaded.Source.Source.ScopeRef is { } owner
        ? loaded.Channels.SelectMany(channel => channel.Snapshots.Where(snapshot => snapshot.Definition.SourceUid == loaded.Source.Source.Uid
                && snapshot.Definition.SourceVersionUid == loaded.SelectedVersion.Uid && snapshot.Definition.Channel == channel.Definition.Name)
            .SelectMany(snapshot => (snapshot.Definition.ResourceManifestCatalogs ?? []).Select(catalogue =>
                new SnapshotChoice(new(owner, loaded.Source.Source.Definition.Publisher, loaded.Source.Source.Name, loaded.SelectedVersion.Uid,
                        channel.Definition.Name, snapshot.Uid, SourceCatalogKinds.ResourceManifest, catalogue.Pin.Identity.Name),
                    loaded.Source.Source.Uid, snapshot.Definition.Artifact.Sha256, catalogue.Pin)))).Distinct().ToArray() : [];

    private Task LoadSourcesAsync() => ReadAsync(async (request, token) =>
    {
        var catalogues = await Sources.ListAsync(token);
        if (active == request)
            sources = catalogues.Where(entry => entry.LatestVersion is not null && entry.Source.Source.ScopeRef is { } owner && VisibleFrom(owner))
                .OrderBy(entry => entry.Source.Source.Definition.Publisher, StringComparer.Ordinal).ThenBy(entry => entry.Source.Source.Name, StringComparer.Ordinal)
                .ToArray();
    });

    private bool VisibleFrom(ResourceScopeRef owner) => owner == ResourceScopeRef.Instance || owner == Target
        || TenantId is { } tenant && owner == ResourceScopeRef.Tenant(tenant);

    private Task SelectSourceAsync(string value)
    {
        source = Guid.TryParse(value, out var uid) ? sources?.SingleOrDefault(item => item.Source.Source.Uid == uid) : null;
        detail = null;
        Versions = source?.LatestVersion is { } latest ? [latest] : [];
        version = null;
        snapshotOption = string.Empty;
        return ClearCandidatesAsync();
    }

    private Task SelectVersionAsync(string value)
    {
        var selected = Guid.TryParse(value, out var uid) ? Versions.SingleOrDefault(item => item.Uid == uid) : null;
        detail = null;
        version = selected?.Uid;
        snapshotOption = string.Empty;
        if (selected is null || source?.Source.Source is not { ScopeRef: { } owner } current) return ClearCandidatesAsync();
        return ReadAsync(async (request, token) =>
        {
            await CandidatesChanged.InvokeAsync([]);
            var loaded = await Sources.GetAsync(owner, current.Definition.Publisher, current.Name, selected.Uid, null, token);
            if (request != active) return;
            if (loaded.Source.Source.Uid == current.Uid && loaded.Source.Source.ScopeRef == owner
                && loaded.SelectedVersion.Uid == selected.Uid && loaded.SelectedVersion.Definition.SourceUid == current.Uid)
            {
                detail = loaded;
                Versions = loaded.Versions;
            }
            else failed = true;
        });
    }

    private Task SelectSnapshotAsync(string value)
    {
        var snapshots = Snapshots;
        snapshotOption = string.Empty;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= snapshots.Count) return ClearCandidatesAsync();
        var selected = snapshots[index];
        return ReadAsync(async (request, token) =>
        {
            await CandidatesChanged.InvokeAsync([]);
            var loaded = await Bootstrap.BrowseSourceUnitsAsync(selected.Pin, token);
            if (request != active) return;
            if (loaded is not { ManifestIndex: { } manifest } || manifest.Pin != selected.Catalogue
                || loaded.Provenance.SourceUid != selected.SourceUid || loaded.Provenance.SnapshotDigest != selected.SnapshotDigest)
            {
                failed = true;
                return;
            }
            snapshotOption = value;
            await CandidatesChanged.InvokeAsync(manifest.Entries.Select(entry => new BootstrapCatalogUnitPin(
                new(manifest.Pin.Identity, entry.Identity), manifest.Pin.IndexDigest, entry.ContentDigest, entry.CanonicalDigest,
                Source: new(selected.Pin, selected.SourceUid, selected.SnapshotDigest))).ToArray());
        });
    }

    private async Task ClearCandidatesAsync()
    {
        failed = false;
        active?.Cancel();
        active = null;
        await CandidatesChanged.InvokeAsync([]);
        if (busy) { busy = false; await LoadingChanged.InvokeAsync(false); }
    }

    private async Task ReadAsync(Func<CancellationTokenSource, CancellationToken, Task> read)
    {
        active?.Cancel();
        using var request = new CancellationTokenSource();
        active = request;
        busy = true;
        failed = false;
        await LoadingChanged.InvokeAsync(true);
        try { await read(request, request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception exception) when (exception is AgentstrationApiException or HttpRequestException)
        { if (request == active) failed = true; }
        finally
        {
            if (request == active) { active = null; busy = false; await LoadingChanged.InvokeAsync(false); }
        }
    }

    private string T(string key) => Localizer[$"Provisioning.{key}"];

    public void Dispose()
    {
        var request = active;
        active = null;
        request?.Cancel();
        GC.SuppressFinalize(this);
    }

    private sealed record SnapshotChoice(SourceCatalogContentSelection Pin, Guid SourceUid, string SnapshotDigest, ResourceManifestCatalogPin Catalogue);
}
