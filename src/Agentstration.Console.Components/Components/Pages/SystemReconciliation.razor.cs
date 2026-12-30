using System.Text.Json;
using Agentstration.Reconciliation.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.JSInterop;

namespace Agentstration.Web.Components.Pages;

public partial class SystemReconciliation
{
    [SupplyParameterFromQuery(Name = "context")] public string? ContextQuery { get; set; }
    [SupplyParameterFromQuery(Name = "namespace")] public string? NamespaceQuery { get; set; }
    [SupplyParameterFromQuery(Name = "root")] public string? RootQuery { get; set; }
    [SupplyParameterFromQuery(Name = "operation")] public string? OperationQuery { get; set; }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private CancellationTokenSource? cancellation;
    private long revision;
    private bool loading = true, busy, revalidated, canWrite, confirmExecution, submitting, readingOperation;
    private string? error, actionError, executionError;
    private string from = "", to = "";
    private ResourceScopeRef actor;
    private ResourceNamespace resourceNamespace = ResourceNamespace.Default;
    private IReadOnlyList<SystemGraphNode> candidates = [], consumers = [];
    private SystemGraphChangeResult? comparison;
    private ReconciliationPreview? review;
    private ReconciliationPreviewRequest? reviewedRequest;
    private ReconciliationExecutionRequest? submittedRequest;
    private ReconciliationExecutionResult? execution;
    private Guid? operationId;
    private readonly HashSet<string> pendingOperationNavigations = new(StringComparer.Ordinal);
    private ElementReference inspectButton, outcomesTitle;
    private bool reviewStale, focusAfterConfirmation;
    private string ExecutionStatus => execution is not null ? Status(execution.Status) : submitting || readingOperation ? T("ReconRunning") : "";
    private readonly HashSet<string> selected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> versions = new(StringComparer.Ordinal);
    private string T(string key) => Localizer[key];
    private string ExplorerUrl => NavigationContext.AddToUri(QueryHelpers.AddQueryString("/system-explorer", new Dictionary<string, string?> { ["context"] = ContextQuery, ["namespace"] = NamespaceQuery, ["root"] = RootQuery }));
    private string OperationUrl => Navigation.GetUriWithQueryParameters(new Dictionary<string, object?>
    {
        ["operation"] = operationId?.ToString("D"),
        ["context"] = actor.Value
    });
    private bool ExecutionActive => execution is not null && IsExecutionActive(execution.Status);
    private bool ReviewLocked => submitting || ExecutionActive || (submittedRequest is not null && execution is null);
    private bool CanConfirm => canWrite && review is { CanExecute: true } currentReview && reviewedRequest is not null && !busy && !ReviewLocked
        && (submittedRequest is null || submittedRequest.ExpectedDigest != currentReview.Digest);
    private bool CanRetry => canWrite && !submitting && !readingOperation && (ExecutionActive || (submittedRequest is not null && execution is null));
    protected override async Task OnParametersSetAsync()
    {
        // Adding a recovery link and removing a rejected one can both be in flight.
        if (pendingOperationNavigations.Remove(Navigation.Uri)) return;
        pendingOperationNavigations.Clear();
        focusAfterConfirmation = false;

        cancellation?.Cancel(); cancellation?.Dispose(); cancellation = new();
        var token = cancellation.Token;
        canWrite = busy = submitting = readingOperation = false;
        operationId = null; submittedRequest = null; execution = null; executionError = null;
        loading = true; error = null; candidates = []; ClearReview(); var current = revision;
        try
        {
            var context = await ContextProvider.GetAsync(token);
            var scope = ResourceScopeRef.Parse(ContextQuery ?? context.SelectedScopeRef);
            var ns = ResourceNamespace.Parse(NamespaceQuery ?? ResourceNamespace.DefaultValue);
            if (current != revision) return;
            actor = scope; resourceNamespace = ns;
            canWrite = scope.Value == context.SelectedScopeRef && context.Permissions.Contains("resources/write");
            if (Guid.TryParse(OperationQuery, out var savedOperation) && savedOperation != Guid.Empty)
            {
                operationId = savedOperation;
                await RefreshExecutionAsync();
            }
            else if (!string.IsNullOrEmpty(OperationQuery)) executionError = T("ReconOperationUnavailable");
            var page = await Inventory.ReadAsync(scope, ns, RootQuery, null, token);
            if (current != revision) return;
            candidates = page.Nodes;
            from = page.Nodes.Any(node => node.Id == RootQuery) ? RootQuery! : ""; to = "";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (current == revision) error = T("LoadFailed"); }
        finally { if (current == revision) loading = false; }
    }
    private void ClearReview() { ++revision; comparison = null; consumers = []; review = null; reviewedRequest = null; selected.Clear(); versions.Clear(); actionError = null; reviewStale = revalidated = confirmExecution = false; }
    private void Select(string id, bool value) { ++revision; if (value) selected.Add(id); else selected.Remove(id); review = null; reviewedRequest = null; revalidated = confirmExecution = false; }
    private string Version(string id) => versions.GetValueOrDefault(id, "");
    private void ChangeVersion(string id, string? value) { ++revision; versions[id] = value ?? ""; review = null; reviewedRequest = null; revalidated = confirmExecution = false; }
    private string NodeLabel(SystemGraphNode node)
    {
        var category = T(node.State switch
        {
            "definition" => "Definition",
            "recorded-generation" => "RecordedGeneration",
            "draft" => "Draft",
            "publication" or "published" => "Publication",
            "reference-identity" => "ReferenceIdentity",
            "recorded-deployment-configuration" => "DeploymentConfigurationState",
            "declared-external-service" => "WorkspaceExternalState",
            _ => "Metadata"
        });
        var version = node.Evidence?.Publication ?? node.Evidence?.Generation?.ToString(System.Globalization.CultureInfo.CurrentCulture) ?? "—";
        return $"{category} {version} · {node.Identity.Kind} · {node.Identity.OwnerScope.Value} · {node.Identity.Namespace}/{node.Identity.Name}";
    }
    private Task CompareAsync() => RunAsync(async (token, current) =>
    {
        var result = await Client.CompareAsync(actor, resourceNamespace, from, to, token);
        if (current != revision) return;
        comparison = result; selected.Clear(); versions.Clear(); review = null; reviewedRequest = null; revalidated = false;
        consumers = result.Previous.Nodes.Concat(result.Current.Nodes).Where(node => node.Id != from && node.Id != to
            && node.Identity.Kind is "Agent" or "AgentRevision" or "Flow" or "ToolSet" or "ToolDefinition")
            .DistinctBy(node => node.Id).OrderBy(node => node.Id, StringComparer.Ordinal).ToArray();
    });
    private Task PreviewAsync() => RunAsync(async (token, current) =>
    {
        var request = new ReconciliationPreviewRequest(from, to, selected.Order(StringComparer.Ordinal).ToArray(), resourceNamespace,
            versions.Where(pair => selected.Contains(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
        var result = await Client.PreviewAsync(actor, request, token);
        if (current != revision) return;
        reviewedRequest = request; review = result; revalidated = false;
    });
    private Task RevalidateAsync() => RunAsync(async (token, current) =>
    {
        if (reviewedRequest is null || review is null) return;
        var fresh = await Client.RevalidateAsync(actor, new(reviewedRequest, review.Digest), token);
        if (current != revision) return;
        review = fresh; revalidated = true;
    });
    private async Task RunAsync(Func<CancellationToken, long, Task> operation)
    {
        if (busy || ReviewLocked || cancellation is not { } session) return;
        busy = true; reviewStale = false; actionError = null; var current = revision;
        try { await operation(session.Token, current); }
        catch (OperationCanceledException) when (current != revision || session.IsCancellationRequested) { }
        catch (Exception) { if (current == revision) { review = null; reviewedRequest = null; revalidated = false; actionError = T("ReconFailed"); } }
        finally { if (ReferenceEquals(session, cancellation)) busy = false; }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!focusAfterConfirmation) return;
        focusAfterConfirmation = false;
        var target = operationId is null && executionError is null ? inspectButton : outcomesTitle;
        try { await target.FocusAsync(); }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) { }
    }

    private void ReplaceOperationUrl()
    {
        var target = OperationUrl;
        if (pendingOperationNavigations.Count == 0 && string.Equals(Navigation.Uri, target, StringComparison.Ordinal)) return;
        pendingOperationNavigations.Add(target);
        Navigation.NavigateTo(target, replace: true);
    }

    private Task ConfirmExecutionAsync()
    {
        confirmExecution = false;
        return CanConfirm && reviewedRequest is not null && review is not null
            ? SubmitExecutionAsync(new(Guid.NewGuid(), reviewedRequest, review.Digest))
            : Task.CompletedTask;
    }

    private Task RetryExecutionAsync()
    {
        if (!CanRetry) return Task.CompletedTask;
        return ExecutionActive ? ReadExecutionAsync(OperationCommand.Resume) : SubmitExecutionAsync(submittedRequest!);
    }

    private async Task SubmitExecutionAsync(ReconciliationExecutionRequest request)
    {
        if (submitting || cancellation is not { } session) return;
        if (operationId != request.OperationId) execution = null;
        operationId = request.OperationId;
        submittedRequest = request;
        submitting = focusAfterConfirmation = true;
        executionError = null;
        try
        {
            ReplaceOperationUrl();
            var result = await Client.ExecuteAsync(actor, request, session.Token);
            if (ReferenceEquals(session, cancellation) && submittedRequest == request) ApplyExecution(result, fromConfirmation: true);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (AgentstrationApiException exception) when (exception is
        { StatusCode: System.Net.HttpStatusCode.Conflict, ProblemTitle: "reconciliation_review_stale" or "reconciliation_execution_unavailable" }
            or { StatusCode: System.Net.HttpStatusCode.BadRequest, ProblemTitle: "reconciliation_request_invalid" })
        {
            if (ReferenceEquals(session, cancellation) && submittedRequest == request && execution is null)
            {
                submittedRequest = null;
                operationId = null;
                ClearReview();
                reviewStale = exception.ProblemTitle == "reconciliation_review_stale";
                if (!reviewStale) actionError = T("ReconFailed");
                focusAfterConfirmation = true;
                ReplaceOperationUrl();
            }
        }
        catch (AgentstrationApiException exception) when (exception.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            if (ReferenceEquals(session, cancellation))
            {
                submittedRequest = null;
                execution = null;
                ClearReview();
                executionError = T("ReconOperationUnavailable");
            }
        }
        catch (Exception)
        {
            if (ReferenceEquals(session, cancellation) && submittedRequest == request && execution is null) executionError = T("ReconExecutionUncertain");
        }
        finally { if (ReferenceEquals(session, cancellation)) submitting = false; }
    }

    private Task RefreshExecutionAsync() => ReadExecutionAsync(OperationCommand.Read);

    private Task CancelExecutionAsync() => canWrite && ExecutionActive ? ReadExecutionAsync(OperationCommand.Cancel) : Task.CompletedTask;

    private async Task ReadExecutionAsync(OperationCommand command)
    {
        if (readingOperation || operationId is not { } id || cancellation is not { } session) return;
        var current = revision;
        bool IsCurrent() => ReferenceEquals(session, cancellation) && operationId == id && current == revision;
        var readingDuringSubmission = command == OperationCommand.Read && submitting;
        readingOperation = true;
        executionError = null;
        try
        {
            var result = await (command switch
            {
                OperationCommand.Resume => Client.ResumeExecutionAsync(actor, id, session.Token),
                OperationCommand.Cancel => Client.CancelExecutionAsync(actor, id, session.Token),
                _ => Client.GetExecutionAsync(actor, id, session.Token)
            });
            if (!IsCurrent()) return;
            if (result is null)
            {
                // A read sent before admission may return 404 even after the confirmation has completed.
                if (readingDuringSubmission) return;
                execution = null;
                executionError = T("ReconOperationUnavailable");
                return;
            }
            ApplyExecution(result);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        catch (AgentstrationApiException exception) when (exception.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            if (IsCurrent())
            {
                execution = null;
                submittedRequest = null;
                if (!loading) ClearReview();
                executionError = T("ReconOperationUnavailable");
            }
        }
        catch (Exception)
        {
            if (IsCurrent()) executionError = T("ReconExecutionUncertain");
        }
        finally { if (ReferenceEquals(session, cancellation)) readingOperation = false; }
    }

    private void ApplyExecution(ReconciliationExecutionResult result, bool fromConfirmation = false)
    {
        if (operationId != result.OperationId) return;
        // A late confirmation must not undo cancellation. A fresh read may report that recovery is required.
        if (execution is not null && IsExecutionActive(result.Status)
            && (!ExecutionActive || (fromConfirmation && execution.Status == "cancelling" && result.Status != "cancelling"))) return;
        execution = result;
        executionError = null;
    }

    private bool ComparingToolSetPublications => candidates.Any(node => node.Id == from && node is { Identity.Kind: "ToolSet", State: "publication" })
        && candidates.Any(node => node.Id == to && node is { Identity.Kind: "ToolSet", State: "publication" });

    private string ExecutionConfirmationMessage => T(review?.Steps switch
    {
        [{ Reason: "agent-tool-set-adoption-reviewed" }, { Reason: "flow-publication-reviewed" }] => "ReconAgentToolSetFlowConfirmMessage",
        [{ Reason: "agent-tool-set-adoption-reviewed" }] => "ReconAgentToolSetConfirmMessage",
        [{ Reason: "tool-relay-publication-reviewed" }] => "ReconToolRelayConfirmMessage",
        [{ Reason: "tool-set-publication-reviewed" }] => "ReconToolSetConfirmMessage",
        _ => "ReconExecutionConfirmMessage"
    });

    private static bool IsExecutionActive(string status) => status is "pending" or "running" or "cancelling" or "retry-required";

    private string ExecutionConsumer(string id)
    {
        var identity = submittedRequest?.OperationId == operationId && submittedRequest?.ExpectedDigest == review?.Digest
            ? review?.Steps.FirstOrDefault(step => step.Consumer == id)?.Identity : null;
        if (identity is not null) return $"{identity.Kind} · {identity.Namespace}/{identity.Name}";
        return execution?.ConsumerNames?.GetValueOrDefault(id) ?? id;
    }

    private string Action(string action) => T(action switch { "no-op" => "ReconNoOp", "adopt" => "ReconAdopt", "publish" => "ReconPublish", _ => "ReconReview" });
    private string Status(string status) => T(status switch
    {
        "no-op" or "unchanged" => "ReconNoOp",
        "eligible" or "ready" => "ReconEligible",
        "blocked" or "unsupported" => "ReconBlocked",
        "pending" => "ReconPending",
        "running" => "ReconRunning",
        "cancelling" => "ReconCancelRequested",
        "retry-required" => "ReconInterrupted",
        "published" or "adopted" => "Published",
        "succeeded" or "completed" => "ReconSucceeded",
        "failed" => "ReconExecutionFailed",
        "partial" => "ReconPartialExecution",
        "cancelled" or "canceled" => "ReconCanceled",
        "conflict" or "stale" => "ReconStaleExecution",
        "denied" => "ReconDenied",
        "skipped" => "ReconSkipped",
        _ => "ReconUnknown"
    });
    private string Reason(string reason) => T(reason switch
    {
        "compatible-dynamic-no-republication" => "ReconCompatible",
        "same-observation" => "ReconSame",
        "contract-mismatch" => "ReconMismatch",
        "profile-adoption-reviewed" => "ReconProfileAdoptionReady",
        "flow-publication-reviewed" => "ReconFlowPublicationReady",
        "tool-set-publication-reviewed" => "ReconToolSetPublicationReady",
        "tool-relay-publication-reviewed" => "ReconToolRelayPublicationReady",
        "agent-tool-set-adoption-reviewed" => "ReconAgentToolSetAdoptionReady",
        "agent-adoption-policy-unavailable" => "ReconAgentUnavailable",
        "conditional-family-command-unavailable" => "ReconConditionalUnavailable",
        "source-unavailable" or "selection-unavailable" => "ReconUnavailable",
        "dependency-cycle" => "ReconCycle",
        "analysis-truncated" or "authoring-evidence-truncated" => "ReconTruncated",
        "partial-coverage" => "ReconPartial",
        "execution-not-available" => "ReconReadOnly",
        "action-result-unavailable" => "ReconInterrupted",
        "prerequisite-not-published" => "ReconMissingPublication",
        "agent-adoption-refused" => "ReconAdoptionRefused",
        "flow-publication-refused" => "ReconPublicationRefused",
        "tool-set-publication-refused" => "ReconToolSetPublicationRefused",
        "tool-relay-publication-refused" => "ReconToolRelayPublicationRefused",
        "agent-tool-set-adoption-refused" => "ReconAgentToolSetAdoptionRefused",
        "review-stale" => "ReconStaleExecution",
        _ => "ReconUnknown"
    });
    private enum OperationCommand { Read, Resume, Cancel }
    public void Dispose() { ++revision; cancellation?.Cancel(); cancellation?.Dispose(); GC.SuppressFinalize(this); }
}
