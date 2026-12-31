using System.Globalization;
using System.Net;
using Agentstration.Api.Contracts;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace Agentstration.Web.Components.Pages;

public sealed class ExecutionComparisonStrings;

public partial class ExecutionComparisonPage
{
    private const int PageSize = 25;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? comparisonRequest;
    private CancellationTokenSource? pickerRequest;
    private (Guid User, string Scope)? activeContext;
    private (string? Agent, string? Flow)? lastEntry;
    private ExecutionComparison? result;
    private readonly HashSet<ExecutionComparisonReference> expandedRuns = [];
    private string? comparisonError;
    private string? pickerError;
    private string? entryError;
    private bool ready;
    private bool disposed;
    private bool comparing;
    private bool toolsExpanded;
    private bool pickerOpen;
    private bool pickerLoading;
    private bool hasMore;
    private int page;
    private string pickerKind = "AgentRun";
    private string pickId = "";
    private ExecutionComparisonReference? editingLabel;
    private string? labelDraft;
    private ClearableText? labelInput;
    private bool focusLabelInput;
    private UsageView view = UsageView.Inclusive;
    private IReadOnlyList<ComparisonRunOption> candidates = [];

    [SupplyParameterFromQuery] public string? AddAgentRun { get; set; }
    [SupplyParameterFromQuery] public string? AddFlowRun { get; set; }

    private enum UsageView { Direct, Inclusive, Preparation }

    private IReadOnlyList<ExecutionComparison> Matrix => result is null ? [] : [result];

    private void ToggleRun(ExecutionComparisonReference reference)
    {
        if (!expandedRuns.Remove(reference)) expandedRuns.Add(reference);
    }

    private bool CanRead => !Context.IsLoading && Context.Error is null
        && Context.HasPermission(AuthorizationPermissions.RunsRead)
        && Context.Current is { } context
        && (NavigationContext.ScopeRef is null || NavigationContext.ScopeRef == context.SelectedScopeRef);
    private bool AtLimit => Selection.Runs.Count >= ExecutionComparisonRequest.MaxRuns;
    private int BaselineIndex => Selection.Runs.ToList().FindIndex(option => option.Reference == Selection.Baseline);
    private string T(string key, params object[] arguments) => Localizer[key, arguments].Value;

    protected override void OnInitialized() => Context.Changed += ContextChanged;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (focusLabelInput && !disposed && editingLabel is not null && labelInput is not null)
        {
            focusLabelInput = false;
            await labelInput.FocusAsync();
        }

        if (!firstRender) return;
        ready = true;
        await Context.EnsureLoadedAsync(lifetime.Token);
        if (disposed) return;
        await ApplyContextAsync();
        if (!disposed) StateHasChanged();
    }

    protected override Task OnParametersSetAsync() => ready ? ApplyContextAsync() : Task.CompletedTask;

    private void ContextChanged()
    {
        if (!ready || disposed) return;
        _ = InvokeAsync(async () =>
        {
            await ApplyContextAsync();
            if (!disposed) StateHasChanged();
        });
    }

    private async Task ApplyContextAsync()
    {
        if (disposed) return;
        var snapshot = CanRead ? Context.Current : null;
        (Guid User, string Scope)? next = snapshot is null ? null : (snapshot.UserId, snapshot.SelectedScopeRef);
        var changed = activeContext != next;
        if (changed)
        {
            expandedRuns.Clear();
            activeContext = next;
            lastEntry = null;
            Selection.SetContext(snapshot);
            CancelLabel();
            comparisonRequest?.Cancel();
            pickerRequest?.Cancel();
            result = null;
            comparisonError = entryError = pickerError = null;
            comparing = pickerOpen = pickerLoading = false;
            candidates = [];
        }

        if (next is null) return;
        var entry = (AddAgentRun, AddFlowRun);
        var pendingId = entry.AddAgentRun ?? entry.AddFlowRun;
        if (pendingId is null || lastEntry == entry)
        {
            if (changed) await CompareAsync();
            return;
        }

        lastEntry = entry;
        var scope = ResourceScopeRef.Parse(next.Value.Scope);
        try
        {
            var option = entry.AddAgentRun is not null
                ? AgentOption(await Runtime.GetRunAsync(pendingId, scope, lifetime.Token), scope)
                : FlowOption(await Flows.GetFlowRunAsync(pendingId, scope, lifetime.Token), scope);
            if (disposed || activeContext != next || !CanRead || lastEntry != entry) return;
            if (option is null || option.Reference.RunId != pendingId) entryError = "RunUnavailable";
            else if (!Selection.Add(option)) entryError = Selection.Runs.Any(run => run.Reference == option.Reference) ? "Duplicate" : "SelectionLimit";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception exception) when (exception is AgentstrationApiException or HttpRequestException or OperationCanceledException)
        {
            if (activeContext == next && lastEntry == entry) entryError = ErrorKey(exception);
        }

        if (disposed || activeContext != next || !CanRead || lastEntry != entry) return;
        Navigation.NavigateTo(NavigationContext.AddToUri("/execution-comparison"), replace: true);
        await CompareAsync();
    }

    private async Task CompareAsync()
    {
        comparisonRequest?.Cancel();
        comparisonRequest?.Dispose();
        comparisonRequest = null;
        comparisonError = null;
        result = null;
        comparing = false;
        if (!CanRead || activeContext is not { } context || Selection.Runs.Count < 2) return;

        comparisonRequest = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = comparisonRequest.Token;
        comparing = true;
        var query = new ExecutionComparisonRequest(Selection.Runs.Select(run => run.Reference).ToArray(), BaselineIndex);
        try
        {
            var payload = await Client.CompareAsync(query, token);
            if (Current(context, token)) result = payload;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is AgentstrationApiException or HttpRequestException or OperationCanceledException)
        {
            if (!Current(context, token)) return;
            comparisonError = ErrorKey(exception);
            if (comparisonError is "Forbidden" or "RunUnavailable")
            {
                // A failed batch does not identify which reference is no longer visible.
                expandedRuns.Clear();
                Selection.Clear();
                CancelLabel();
                pickerRequest?.Cancel();
                pickerOpen = pickerLoading = false;
                candidates = [];
            }
        }
        finally
        {
            if (Current(context, token)) comparing = false;
        }
    }

    private bool Current((Guid User, string Scope) context, CancellationToken token) =>
        !disposed && !token.IsCancellationRequested && CanRead && activeContext == context;

    private async Task TogglePickerAsync()
    {
        pickerOpen = !pickerOpen;
        if (pickerOpen) await ReadCandidatesAsync(0);
        else pickerRequest?.Cancel();
    }

    private async Task PickerKindChangedAsync(string kind)
    {
        pickerKind = kind == "FlowRun" ? "FlowRun" : "AgentRun";
        await ReadCandidatesAsync(0);
    }

    private async Task ReadCandidatesAsync(int requestedPage)
    {
        if (!CanRead || activeContext is not { } context) return;
        pickerRequest?.Cancel();
        pickerRequest?.Dispose();
        pickerRequest = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = pickerRequest.Token;
        pickerLoading = true;
        pickerError = null;
        pickId = "";
        candidates = [];
        page = requestedPage;
        hasMore = false;
        var scope = ResourceScopeRef.Parse(context.Scope);
        try
        {
            if (pickerKind == "AgentRun")
            {
                var response = await Runtime.GetExecutionsPageAsync(scope, checked(page * PageSize), PageSize, token);
                if (!Current(context, token)) return;
                candidates = response.Items.Where(item => Enum.TryParse<RuntimeRunState>(item.Status, out var status) && status.IsTerminal())
                    .Select(item => new ComparisonRunOption(new("AgentRun", scope.Value, item.Id), item.Agent, item.Version, item.StartedAt, item.TotalTokens)).ToArray();
                hasMore = response.HasMore;
            }
            else
            {
                var response = await Flows.GetFlowRunsPageAsync(scope, checked(page * PageSize), PageSize, token);
                if (!Current(context, token)) return;
                candidates = response.Value.Select(run => FlowOption(run, scope)).OfType<ComparisonRunOption>().ToArray();
                hasMore = !string.IsNullOrWhiteSpace(response.NextLink);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is AgentstrationApiException or HttpRequestException or OperationCanceledException)
        {
            if (Current(context, token)) pickerError = ErrorKey(exception);
        }
        finally
        {
            if (Current(context, token)) pickerLoading = false;
        }
    }

    private static ComparisonRunOption? AgentOption(RuntimeRun run, ResourceScopeRef scope) =>
        run.Status.State.IsTerminal() && run.Scope.AccessScopeRef == scope
            ? new(new("AgentRun", scope.Value, run.Id), run.Properties.Agent.ResourceId,
                run.Properties.Agent.Version.ToString(CultureInfo.InvariantCulture), run.Status.StartedAt ?? run.Status.CreatedAt, run.Status.TotalTokens) : null;

    private static ComparisonRunOption? FlowOption(FlowRun run, ResourceScopeRef scope) =>
        run.Status.IsTerminal() && run.Scope.AccessScopeRef == scope
            ? new(new("FlowRun", scope.Value, run.Id), run.FlowId.ToString(), run.FlowVersion, run.StartedAt ?? run.CreatedAt,
                run.TokenUsage.Inclusive.Coverage == FlowRunTokenUsageCoverage.Unavailable ? null : run.TokenUsage.Inclusive.TotalTokens,
                run.TokenUsage.Inclusive.Coverage == FlowRunTokenUsageCoverage.Partial || run.TokenUsage.State == FlowRunTokenUsageState.Collecting) : null;

    private async Task AddPickedAsync()
    {
        var option = candidates.FirstOrDefault(run => run.Reference.RunId == pickId);
        if (!CanRead || option is null || !Selection.Add(option)) return;
        pickId = "";
        entryError = null;
        if (AtLimit) pickerOpen = false;
        await CompareAsync();
    }

    private async Task RemoveAsync(ExecutionComparisonReference reference)
    {
        if (!CanRead) return;
        expandedRuns.Remove(reference);
        Selection.Remove(reference);
        if (editingLabel == reference) CancelLabel();
        entryError = null;
        await CompareAsync();
    }

    private async Task ClearAsync()
    {
        expandedRuns.Clear();
        Selection.Clear();
        CancelLabel();
        entryError = null;
        await CompareAsync();
    }

    private void EditLabel(ComparisonRunOption option)
    {
        editingLabel = option.Reference;
        labelDraft = option.Label ?? "";
        focusLabelInput = true;
    }

    private void HandleLabelKeys(KeyboardEventArgs args)
    {
        if (args.Key == "Escape") CancelLabel();
    }

    private void CancelLabel()
    {
        editingLabel = null;
        focusLabelInput = false;
    }

    private void SaveLabel(ExecutionComparisonReference reference)
    {
        if (!CanRead || editingLabel != reference) return;
        Selection.SetLabel(reference, labelDraft);
        CancelLabel();
    }

    private async Task SetBaselineAsync(ExecutionComparisonReference reference)
    {
        if (!CanRead || reference == Selection.Baseline) return;
        var index = Selection.Runs.ToList().FindIndex(option => option.Reference == reference);
        Selection.SetBaseline(index);
        await CompareAsync();
    }

    private ExecutionComparisonTokens Usage(ComparedExecution row) => view switch
    {
        UsageView.Direct => row.Direct,
        UsageView.Inclusive => row.Inclusive,
        _ => row.Preparation.Attributed
    };

    private ComparedUsageDeltas? UsageDeltas(ComparedExecution row) => view switch
    {
        UsageView.Direct => row.Deltas?.Direct,
        UsageView.Inclusive => row.Deltas?.Inclusive,
        _ => row.Deltas?.Preparation
    };

    private ExecutionEvidencePage<ComparedModelCall> Calls(ComparedExecution row) => view switch
    {
        UsageView.Direct => row.DirectEvidence.ModelCalls,
        UsageView.Inclusive => row.InclusiveCalls,
        _ => row.PreparationCalls
    };

    // The width of the stack and height of each bar use one drawing scale. Neither
    // dimension supplies a measured total, a delta or a missing provider counter.
    private decimal? ChartScale(ExecutionComparison comparison) => comparison.Runs.Max(row =>
    {
        var usage = Usage(row);
        var input = (decimal?)usage.Input.Value;
        var output = (decimal?)usage.Output.Value;
        decimal? stackWidth = input + output ?? input ?? output;
        return new[] { stackWidth, usage.ProviderTotal.Value, Calls(row).Items.Max(call => (decimal?)call.CumulativeProviderTotal) }.Max();
    });

    private string PickerLabel(ComparisonRunOption option)
    {
        var tokens = option.TotalTokens is >= 0 and { } value
            ? T(option.TokensPartial ? "PickerTokensPartial" : "PickerTokens", value.ToString("N0", CultureInfo.CurrentCulture))
            : T("PickerTokensUnavailable");
        return T("PickerOption", tokens, OptionLabel(option));
    }

    private static (string? Namespace, string Id) ToolKey(ComparedTool tool) => (tool.Namespace, tool.Id);

    private static IEnumerable<ComparedTool> ToolRows(ExecutionComparison comparison) => comparison.Runs
        .SelectMany(run => run.DirectTools.Tools.Items).GroupBy(ToolKey)
        .Select(group => (group.FirstOrDefault(tool => tool.Name != tool.Id) ?? group.First()) with
        { TechnicalId = group.Select(tool => tool.TechnicalId).FirstOrDefault(id => id is not null) })
        .OrderBy(tool => tool.Name, StringComparer.CurrentCulture).ThenBy(tool => tool.Id, StringComparer.Ordinal);

    private string TokenValue(long? value) => value?.ToString("N0", CultureInfo.CurrentCulture) ?? T("Unavailable");

    private string? TokenShare(ComparedExecution row, ComparedTool tool)
    {
        var share = view switch
        {
            UsageView.Direct => tool.DirectShare,
            UsageView.Inclusive => tool.InclusiveShare,
            _ => null
        };
        return share is null ? null : T(Usage(row).ProviderTotal.Coverage == "Complete" ? "TokenShare" : "TokenShareObserved",
            share.Value.ToString("P1", CultureInfo.CurrentCulture));
    }

    private string OptionLabel(ComparisonRunOption option) =>
        T("OptionLabel", option.Name, option.Version ?? T("Unknown"), OptionDate(option), ShortId(option.Reference.RunId));

    private string ColumnTitle(ComparisonRunOption option) => option.Label ?? T("DefaultRunTitle");

    private string VersionLabel(ComparisonRunOption option) => T("Version", option.Version ?? T("Unknown"));

    private string ColumnLabel(ComparisonRunOption option, char marker) =>
        T("ColumnLabel", ColumnTitle(option), option.Name, VersionLabel(option), OptionDate(option), marker);

    private static string OptionDate(ComparisonRunOption option) => option.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    private static string ShortId(string id) => id.Length > 10 ? $"…{id[^10..]}" : id;

    private string DetailsHref(ExecutionComparisonReference reference) => NavigationContext.AddToUri(
        $"/{(reference.Kind == "AgentRun" ? "runs" : "flow-runs")}/{Uri.EscapeDataString(reference.RunId)}?scopeRef={Uri.EscapeDataString(reference.ScopeRef)}");

    // The API leaves exact deltas empty for partial measurements. Only compare the displayed counts here.
    private static ExecutionMetricDelta ObservedDelta(long value, long baseline)
    {
        var amount = (decimal)value - baseline;
        return baseline == 0
            ? new(amount, null, "zero_baseline")
            : new(amount, amount * 100m / baseline, "partial_coverage");
    }

    private static string FormatPercent(decimal ratio) => ratio.ToString("+0.#%;-0.#%;0%", CultureInfo.CurrentCulture);

    private string FormatDelta(ExecutionMetricDelta delta, bool duration = false, bool compact = false)
    {
        if (delta.Absolute is not { } amount) return T("Unavailable");
        var format = duration && compact && Math.Abs(amount) >= 10 ? "+#,0.##;-#,0.##;0" : "+#,0.#######;-#,0.#######;0";
        var absolute = (duration ? amount / 1000 : amount).ToString(format, CultureInfo.CurrentCulture);
        var value = duration ? T("Seconds", absolute) : absolute;
        return delta.RelativePercent is { } percent ? T("DeltaWithPercent", value, FormatPercent(percent / 100)) : value;
    }

    private static string ErrorKey(Exception exception) => ((exception as AgentstrationApiException)?.StatusCode
        ?? (exception as HttpRequestException)?.StatusCode) switch
    {
        HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "Forbidden",
        HttpStatusCode.NotFound or HttpStatusCode.Conflict => "RunUnavailable",
        _ => "Error"
    };

    public void Dispose()
    {
        disposed = true;
        Context.Changed -= ContextChanged;
        lifetime.Cancel();
        pickerRequest?.Dispose();
        comparisonRequest?.Dispose();
        lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
