using System.Net;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components;

public partial class ResourceLifecyclePanel
{
    [Parameter, EditorRequired] public Guid Uid { get; set; }
    [Parameter] public string? Version { get; set; }
    [Parameter] public ScopedResourceAddress? ExpectedAddress { get; set; }
    [Parameter] public bool PermitChanges { get; set; }
    [Parameter] public bool PermitBootstrapReview { get; set; }

    private CancellationTokenSource? lifetime;
    private (Guid Uid, string? Version, ScopedResourceAddress? Address)? identity;
    private ResourceLifecycleSnapshot? snapshot;
    private ResourceLifecycleTarget? candidate;
    private string? error;
    private string replacementUid = string.Empty;
    private string replacementVersion = string.Empty;
    private bool loading;
    private bool saving;

    private bool Busy => loading || saving;
    private bool CanEdit => PermitChanges && snapshot?.CanManage == true;
    private bool CandidateInputValid => Guid.TryParse(replacementUid, out var uid) && uid != Guid.Empty
        && (snapshot?.State.Target.Version is null || !string.IsNullOrWhiteSpace(replacementVersion));

    protected override Task OnParametersSetAsync()
    {
        var next = (Uid, Version, ExpectedAddress);
        if (next == identity) return Task.CompletedTask;
        identity = next;
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = new();
        snapshot = null;
        candidate = null;
        replacementUid = replacementVersion = string.Empty;
        saving = false;
        return ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        var token = lifetime!.Token;
        loading = true;
        error = null;
        try
        {
            var result = await Client.GetAsync(Uid, Version, token);
            if (!token.IsCancellationRequested) snapshot = MatchesIdentity(result.State.Target) ? result : null;
            if (!token.IsCancellationRequested && snapshot is null) error = "Unavailable";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or AgentstrationApiException or OperationCanceledException)
        {
            if (!token.IsCancellationRequested) { snapshot = null; error = "Unavailable"; }
        }
        finally { if (!token.IsCancellationRequested) loading = false; }
    }

    private void ClearCandidate() => candidate = null;

    private async Task PreviewCandidateAsync()
    {
        if (!CanEdit || Busy || !CandidateInputValid) return;
        var token = lifetime!.Token;
        var target = snapshot!.State.Target;
        var uid = Guid.Parse(replacementUid);
        var version = target.Version is null ? null : replacementVersion.Trim();
        saving = true;
        error = null;
        candidate = null;
        try
        {
            var resolved = (await Client.GetAsync(uid, version, token)).State.Target;
            if (token.IsCancellationRequested) return;
            if (resolved.Uid == uid && resolved.Version == version && resolved != target && resolved.Address.Kind == target.Address.Kind)
                candidate = resolved;
            else error = "InvalidReplacement";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or AgentstrationApiException or OperationCanceledException)
        {
            if (!token.IsCancellationRequested) error = "InvalidReplacement";
        }
        finally { if (!token.IsCancellationRequested) saving = false; }
    }

    private async Task ChangeAsync(ResourceLifecycleOperation operation, ResourceLifecycleTarget? replacement = null)
    {
        if (!CanEdit || Busy || snapshot is not { } current) return;
        var token = lifetime!.Token;
        saving = true;
        error = null;
        try
        {
            var updated = await Client.ChangeAsync(new(current.State.Target, operation, replacement), current.ETag, token);
            if (token.IsCancellationRequested) return;
            if (updated.State.Target != current.State.Target) { snapshot = null; error = "Unavailable"; return; }
            snapshot = updated;
            candidate = null;
            replacementUid = replacementVersion = string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (AgentstrationApiException ex) when ((ex.IsConcurrencyConflict || ex.StatusCode == HttpStatusCode.Conflict) && !token.IsCancellationRequested)
        {
            candidate = null;
            await ReloadAsync();
            if (!token.IsCancellationRequested) error ??= "Conflict";
        }
        catch (Exception ex) when (ex is HttpRequestException or AgentstrationApiException or OperationCanceledException)
        {
            if (token.IsCancellationRequested) return;
            if (ex is AgentstrationApiException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized })
                snapshot = current with { CanManage = false };
            error = operation == ResourceLifecycleOperation.SetReplacement && ex is AgentstrationApiException { StatusCode: HttpStatusCode.UnprocessableEntity }
                ? "InvalidReplacement" : "ChangeFailed";
        }
        finally { if (!token.IsCancellationRequested) saving = false; }
    }

    private bool MatchesIdentity(ResourceLifecycleTarget target) => target.Uid == Uid && (Version is null || target.Version == Version)
        && (ExpectedAddress is null || target.Address == ExpectedAddress);

    public void Dispose()
    {
        lifetime?.Cancel();
        lifetime?.Dispose();
        GC.SuppressFinalize(this);
    }
}
