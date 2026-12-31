using System.Net;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components.Bootstrap;

public partial class BootstrapResourceSelector
{
    /// <summary>The exact existing target and optional pinned profile roots for the application preview.</summary>
    [Parameter, EditorRequired] public BootstrapProfileSelection Selection { get; set; } = default!;
    [Parameter, EditorRequired] public ResourceScopeRef Target { get; set; }
    [Parameter, EditorRequired] public IReadOnlyList<BootstrapCatalogUnitPin> Catalogue { get; set; } = [];
    [Parameter] public EventCallback<IReadOnlyList<BootstrapCatalogUnitPin>> RootsChanged { get; set; }
    [Parameter] public EventCallback<BootstrapResourceSelectionPreview> Review { get; set; }

    private BootstrapProfileSelection? selectionContext;
    private IReadOnlyList<BootstrapCatalogUnitPin> previousCatalogue = [];
    private ResourceScopeRef previousTarget;
    private readonly List<BootstrapCatalogUnitPin> roots = [];
    private CancellationTokenSource? active;
    private long revision;
    private bool pending;
    private string? failure;
    private string filter = string.Empty;
    private BootstrapResourceSelectionPreview? result;

    private bool CanReview => !pending && result?.Preview.Composition?.Dependencies is { IsComplete: true }
        && result.Preview.DeclarativePlan is { } plan && plan.Issues.All(issue => !issue.BlocksApproval || issue.Code == "bootstrap_plan_input_missing");

    private BootstrapResourceSelectionRow[] VisibleRows => failure == "ClosureDenied" ? [] : BootstrapResourceSelectorModel.Rows(Catalogue, roots, Target, result?.Preview)
        .Where(row => string.IsNullOrWhiteSpace(filter) || row.Resource.ToString().Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase)
            || row.Pin is { } pin && (pin.Reference.Manifest.Version.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase)
                || Origin(pin).Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase))).ToArray();

    protected override Task OnParametersSetAsync()
    {
        if (ReferenceEquals(selectionContext, Selection) && previousTarget == Target && previousCatalogue.SequenceEqual(Catalogue))
            return Task.CompletedTask;
        if (!ReferenceEquals(selectionContext, Selection) || previousTarget != Target)
        {
            roots.Clear();
            roots.AddRange(Selection.Composition?.UnitRoots.Distinct() ?? []);
        }
        roots.RemoveAll(pin => !Catalogue.Contains(pin));
        selectionContext = Selection;
        previousTarget = Target;
        previousCatalogue = Catalogue.ToArray();
        return RefreshAsync();
    }

    private async Task SetRootAsync(BootstrapCatalogUnitPin pin, bool selected)
    {
        if (!Catalogue.Contains(pin)) return;
        if (selected)
        {
            if (roots.Contains(pin)) return;
            roots.Add(pin);
        }
        else if (!roots.Remove(pin)) return;
        var refresh = RefreshAsync();
        await RootsChanged.InvokeAsync(roots.ToArray());
        await refresh;
    }

    private async Task RefreshAsync()
    {
        var current = ++revision;
        active?.Cancel();
        active = null;
        result = null;
        failure = null;
        pending = false;
        if (Selection.Composition is not { } composition || roots.Count == 0 && composition.Profiles.Count == 0) return;

        var explicitRoots = roots.ToArray();
        var selected = Selection with
        {
            Composition = composition with
            {
                UnitRoots = explicitRoots,
                DependencyCandidates = Catalogue.Concat(composition.DependencyCandidates ?? []).Distinct().Except(explicitRoots).ToArray()
            }
        };
        using var request = new CancellationTokenSource();
        active = request;
        pending = true;
        try
        {
            var preview = await Client.PreviewAsync(selected, request.Token);
            if (current != revision) return;
            if (preview.Composition?.Dependencies is not null && preview.DeclarativePlan is { } plan
                && plan.Target.ExistingScope == Target && !string.IsNullOrWhiteSpace(plan.Fingerprint) && plan.Fingerprint == preview.Digest)
                result = new(selected, preview);
            else failure = "ClosureUnavailable";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (AgentstrationApiException exception)
        {
            if (current == revision) failure = exception.StatusCode == HttpStatusCode.Forbidden ? "ClosureDenied"
                : exception.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict ? "ClosureRefused" : "ClosureUnavailable";
        }
        catch (HttpRequestException)
        {
            if (current == revision) failure = "ClosureUnavailable";
        }
        finally
        {
            if (current == revision) { pending = false; active = null; }
        }
    }

    private Task ReviewAsync() => CanReview && result is { } verified ? Review.InvokeAsync(verified) : Task.CompletedTask;

    private string Origin(BootstrapCatalogUnitPin pin)
    {
        if (pin.Source is { } source)
            return T("SourceOrigin", $"{source.Selection.SourcePublisher}/{source.Selection.SourceName}", source.Selection.CatalogName,
                source.Selection.Channel, source.Selection.SnapshotUid);
        if (pin.ProvisionalAep is { } stage)
            return T("StagedExtensionOrigin", stage.Installation.ExtensionId, stage.Namespace, stage.Version);
        if (pin.Aep is { } installed)
            return T("ExtensionOrigin", installed.Installation.ExtensionId, installed.Namespace, installed.Version);
        return T("LocalOrigin", $"{pin.Reference.Catalog.Provider}/{pin.Reference.Catalog.Name}");
    }

    private string Issue(string code) => T(code switch
    {
        "reference-ambiguous" or "catalog-reference-ambiguous" or "bootstrap_plan_action_conflict" => "IssueConflict",
        "catalog-reference-incompatible" or "bootstrap_plan_dependency_incompatible" => "IssueIncompatible",
        "required-binding-missing" or "native-binding-invalid" => "IssueBinding",
        "dependency-cycle" or "bootstrap_plan_dependency_cycle" => "IssueCycle",
        "bootstrap_plan_effect_budget_exceeded" => "IssueBudget",
        "bootstrap_plan_input_missing" => "IssueInput",
        _ => "IssueUnresolved"
    });

    private string T(string key, params object[] arguments) => Localizer[key, arguments];

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        ++revision;
        active?.Cancel();
    }
}
