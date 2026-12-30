using System.Net;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.WebUtilities;

namespace Agentstration.Web.Components.Pages;

public partial class PackImport
{
    [SupplyParameterFromQuery] public string? SourceScope { get; set; }
    [SupplyParameterFromQuery] public string? SourcePublisher { get; set; }
    [SupplyParameterFromQuery] public string? SourceName { get; set; }
    [SupplyParameterFromQuery] public Guid? SourceVersionUid { get; set; }
    [SupplyParameterFromQuery] public string? Channel { get; set; }
    [SupplyParameterFromQuery] public Guid? SnapshotUid { get; set; }
    [SupplyParameterFromQuery] public string? CatalogName { get; set; }
    [SupplyParameterFromQuery] public string? EntryName { get; set; }

    private readonly CancellationTokenSource lifetime = new();
    private bool contextLoaded;
    private bool busy;
    private IBrowserFile? file;
    private byte[]? reviewedArchive;
    private string? reviewedScope;
    private SourcePackSelection? source;
    private PackImportPreview? preview;
    private PackImportResult? imported;
    private string? errorKey;

    internal static bool CanReview(ConsoleContextState context) => context.Error is null
        && context.Current?.Contexts.Any(value => value.Kind == ConsoleContextKind.Instance) == true;

    internal static string SourceUrl(SourcePackSelection selection) => QueryHelpers.AddQueryString("/packs/import", new Dictionary<string, string?>
    {
        [nameof(SourceScope)] = selection.ScopeRef.Value,
        [nameof(SourcePublisher)] = selection.SourcePublisher,
        [nameof(SourceName)] = selection.SourceName,
        [nameof(SourceVersionUid)] = selection.SourceVersionUid.ToString("D"),
        [nameof(Channel)] = selection.Channel,
        [nameof(SnapshotUid)] = selection.SnapshotUid.ToString("D"),
        [nameof(CatalogName)] = selection.CatalogName,
        [nameof(EntryName)] = selection.EntryName
    });

    protected override async Task OnInitializedAsync()
    {
        await Context.EnsureLoadedAsync(lifetime.Token);
        contextLoaded = true;
    }

    protected override void OnParametersSet()
    {
        var selected = ResourceScopeRef.TryParse(SourceScope, out var owner)
            && SourcePublisher is { Length: > 0 } publisher && SourceName is { Length: > 0 } name
            && SourceVersionUid is { } version && version != Guid.Empty && SnapshotUid is { } snapshot && snapshot != Guid.Empty
            && Channel is { Length: > 0 } channel && CatalogName is { Length: > 0 } catalogue && EntryName is { Length: > 0 } entry
            ? new SourcePackSelection(owner, publisher, name, version, channel, snapshot, catalogue, entry) : null;
        if (source == selected && reviewedScope == SourceScope) return;
        source = selected;
        reviewedScope = SourceScope;
        file = null;
        ResetReview();
    }

    private void SelectFile(InputFileChangeEventArgs input)
    {
        file = input.File;
        ResetReview();
    }

    private async Task ReviewAsync()
    {
        if (busy || (file is null && source is null) || !CanReview(Context)) return;
        var selection = source;
        var selectedFile = file;
        ResetReview();
        busy = true;
        try
        {
            if (selection is not null)
            {
                var reviewed = await Client.PreviewSourceImportAsync(selection, lifetime.Token);
                if (source == selection) preview = reviewed;
            }
            else
            {
                await using var input = selectedFile!.OpenReadStream(PackImportLimits.MaximumUploadBytes, lifetime.Token);
                using var buffer = new MemoryStream();
                await input.CopyToAsync(buffer, lifetime.Token);
                var bytes = buffer.ToArray();
                var reviewed = await Client.PreviewImportAsync(bytes, selectedFile.Name, lifetime.Token);
                if (file == selectedFile && source is null)
                {
                    reviewedArchive = bytes;
                    preview = reviewed;
                }
            }
        }
        catch (IOException) { errorKey = "Import.ReadFailed"; }
        catch (AgentstrationApiException exception) { errorKey = ErrorMessage(exception); }
        catch (HttpRequestException) { errorKey = "Import.Retry"; }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { busy = false; }
    }

    private async Task ImportAsync()
    {
        if (busy || imported is not null || preview is not { Validation: PackImportValidation.Ready } review
            || !CanReview(Context)) return;
        busy = true;
        errorKey = null;
        try
        {
            var result = review.Proof.Source is not null
                ? await Client.ImportSourceAsync(review.Proof, lifetime.Token)
                : await Client.ImportAsync(reviewedArchive!, review.LocalFileName!, review.Proof.Archive.ArchiveDigest, lifetime.Token);
            if (preview == review) imported = result;
        }
        catch (AgentstrationApiException exception)
        {
            errorKey = ErrorMessage(exception);
            if (exception.ProblemTitle is "pack_import_archive_conflict" or "pack_import_profile_conflict" or "pack_import_preview_changed")
                preview = null;
        }
        catch (HttpRequestException) { errorKey = "Import.Retry"; }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { busy = false; }
    }

    private void ResetReview()
    {
        preview = null;
        imported = null;
        reviewedArchive = null;
        errorKey = null;
    }

    private static string ErrorMessage(AgentstrationApiException exception) => exception.StatusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Import.Denied",
        HttpStatusCode.BadRequest => exception.ProblemTitle switch
        {
            "pack_import_archive_conflict" => "Import.Validation.ArchiveConflict",
            "pack_import_profile_conflict" => "Import.Validation.ProfileConflict",
            "pack_import_preview_changed" => "Import.ReviewChanged",
            "pack_import_artifact_invalid" => "Import.ArtifactInvalid",
            _ => "Import.Invalid"
        },
        _ => "Import.Retry"
    };

    private string T(string key, params object[] arguments) => arguments.Length == 0 ? Localizer[key] : Localizer[key, arguments];

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
