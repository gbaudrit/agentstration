using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Reconciliation.Contracts;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Reconciliation;

public sealed class ReconciliationExecutionService(ReconciliationPreviewService preview, IReconciliationExecutionFamilies families,
    IReconciliationExecutionStore store, TimeProvider? clock = null) : IReconciliationExecutionService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan AttemptDuration = TimeSpan.FromMinutes(2);
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    public async Task<ReconciliationExecutionResult> ExecuteAsync(ReconciliationExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var fingerprint = Fingerprint(request);
        var key = await families.GetOperationKeyAsync(request.OperationId, cancellationToken);
        await RequireWritePermissionAsync(key, cancellationToken);
        var entry = await store.GetAsync(key, cancellationToken);
        if (entry is null)
        {
            try
            {
                var reviewed = await preview.ReviewAsync(request.Review, cancellationToken);
                if (!string.Equals(reviewed.Preview.Digest, request.ExpectedDigest, StringComparison.Ordinal))
                    throw new ReconciliationPreviewException("reconciliation_review_stale");
                if ((reviewed.Cohort?.Owner ?? reviewed.ToolSet?.Owner ?? reviewed.ToolRelay?.Owner ?? reviewed.AgentToolSet?.Owner)?.Value != key.Scope)
                    throw new ReconciliationPreviewException("reconciliation_execution_unavailable");
                var hasFlow = reviewed.Cohort is not null || reviewed.AgentToolSet?.FlowEvidence is not null;
                var initial = new Plan(fingerprint, reviewed.Cohort, Guid.NewGuid(),
                    hasFlow ? Guid.NewGuid() : null, reviewed.ToolSet, reviewed.ToolRelay, reviewed.AgentToolSet);
                await RequireWritePermissionAsync(key, cancellationToken);
                entry = await store.GetOrCreateAsync(key, JsonSerializer.Serialize(initial, Json),
                    Serialize(new State(new("pending"), hasFlow ? new("pending") : null)), cancellationToken);
            }
            catch (Exception exception) when (exception is ReconciliationPreviewException { Code: not "reconciliation_execution_forbidden" }
                or SystemGraphException { Code: "system_graph_changed" })
            {
                // Another identical confirmation may have accepted the plan and moved its evidence.
                entry = await store.GetAsync(key, cancellationToken);
                if (entry is null) throw;
            }
        }

        var plan = ReadPlan(entry);
        await RequireVisibilityAsync(plan, cancellationToken);
        if (plan.Fingerprint != fingerprint)
            throw new ReconciliationPreviewException("reconciliation_operation_identity_reused");
        return await RunAsync(key, plan, entry, cancellationToken);
    }

    public async Task<ReconciliationExecutionResult?> ResumeAsync(Guid operationId, CancellationToken cancellationToken)
    {
        var key = await families.GetOperationKeyAsync(operationId, cancellationToken);
        await RequireWritePermissionAsync(key, cancellationToken);
        var entry = await store.GetAsync(key, cancellationToken);
        if (entry is null) return null;
        return await RunAsync(key, ReadPlan(entry), entry, cancellationToken);
    }

    private async Task<ReconciliationExecutionResult> RunAsync(ReconciliationExecutionKey key, Plan plan,
        ReconciliationExecutionEntry entry, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RequireVisibilityAsync(plan, cancellationToken);
            var state = Deserialize<State>(entry.StateJson);
            if (Next(state) is not { } action)
                return Present(key.OperationId, plan, state);

            var now = time.GetUtcNow();
            if (state.Attempt is { } currentAttempt && currentAttempt.ExpiresAt > now)
                return Present(key.OperationId, plan, state);
            var attempt = new Attempt(Guid.NewGuid(), now + AttemptDuration);
            var uncertainty = state.Attempt is not null || Select(state, action).Status == "retry-required";
            var admitted = With(state, action, new("running")) with { Attempt = attempt };
            await RequireWritePermissionAsync(key, cancellationToken);
            var accepted = await store.TryUpdateAsync(key, entry.Version, Serialize(admitted), cancellationToken);
            if (accepted is null)
            {
                entry = await RequireEntryAsync(key, cancellationToken);
                continue;
            }

            // Admitted actions keep a stable family key. A repeat can recover the family result
            // even if the request stopped after publication and before writing this checkpoint.
            var outcome = plan switch
            {
                { AgentToolSet: { } agentToolSet } when action == Action.First =>
                    await families.AdoptAgentToolSetAsync(agentToolSet, plan.FirstActionId, cancellationToken),
                { AgentToolSet: { } agentToolSet } => await families.PublishAgentToolSetFlowAsync(agentToolSet,
                    plan.FirstActionId, plan.SecondActionId!.Value, state.First.ContinuationEvidence!, cancellationToken),
                { ToolRelay: { } relay } => await families.PublishToolRelayAsync(relay, plan.FirstActionId, cancellationToken),
                { ToolSet: { } toolSet } => await families.PublishToolSetAsync(toolSet, plan.FirstActionId, cancellationToken),
                _ when action == Action.First => await families.AdoptAsync(plan.Cohort!, plan.FirstActionId, cancellationToken),
                _ => await families.PublishAsync(plan.Cohort!, plan.SecondActionId!.Value, state.First.ContinuationEvidence!, cancellationToken)
            };
            if (action == Action.First && state.Second is not null && Succeeded(outcome.Status) && outcome.ContinuationEvidence is null)
                outcome = new("retry-required", "action-result-unavailable");
            // A timed-out process may still return an authoritative family receipt. A takeover
            // may report a refusal, but it cannot prove the old writer did not commit.
            if (uncertainty && !Succeeded(outcome.Status)) outcome = new("retry-required", "action-result-unavailable");
            var written = await WriteOutcomeAsync(key, accepted, action, attempt, outcome, cancellationToken);
            if (outcome.Status == "retry-required")
            {
                await RequireVisibilityAsync(plan, cancellationToken);
                return Present(key.OperationId, plan, Deserialize<State>(written.StateJson));
            }
            entry = written;
        }
    }

    public async Task<ReconciliationExecutionResult?> GetAsync(Guid operationId, CancellationToken cancellationToken)
    {
        var key = await families.GetOperationKeyAsync(operationId, cancellationToken);
        var entry = await store.GetAsync(key, cancellationToken);
        if (entry is null) return null;
        var plan = ReadPlan(entry);
        await RequireVisibilityAsync(plan, cancellationToken);
        return Present(operationId, plan, Deserialize<State>(entry.StateJson));
    }

    public async Task<ReconciliationExecutionResult?> CancelAsync(Guid operationId, CancellationToken cancellationToken)
    {
        var key = await families.GetOperationKeyAsync(operationId, cancellationToken);
        await RequireWritePermissionAsync(key, cancellationToken);
        var entry = await store.GetAsync(key, cancellationToken);
        if (entry is null) return null;
        var plan = ReadPlan(entry);
        await RequireVisibilityAsync(plan, cancellationToken);
        while (true)
        {
            var state = Deserialize<State>(entry.StateJson);
            if (Next(state) is null || state.CancelRequested) return Present(operationId, plan, state);
            var cancelled = state with { CancelRequested = true };
            await RequireWritePermissionAsync(key, cancellationToken);
            var updated = await store.TryUpdateAsync(key, entry.Version, Serialize(cancelled), cancellationToken);
            if (updated is not null) return Present(operationId, plan, cancelled);
            entry = await RequireEntryAsync(key, cancellationToken);
        }
    }

    private async Task<ReconciliationExecutionEntry> WriteOutcomeAsync(ReconciliationExecutionKey key, ReconciliationExecutionEntry entry,
        Action action, Attempt attempt, ReconciliationFamilyOutcome outcome, CancellationToken ct)
    {
        while (true)
        {
            var current = Deserialize<State>(entry.StateJson);
            if (Next(current) != action) return entry;
            if (current.Attempt?.Id != attempt.Id && !Succeeded(outcome.Status)) return entry;
            var updated = With(current, action, new(outcome.Status, outcome.Reason, outcome.Publication, outcome.ContinuationEvidence))
                with
            { Attempt = null };
            var written = await store.TryUpdateAsync(key, entry.Version, Serialize(updated), ct);
            if (written is not null) return written;
            entry = await RequireEntryAsync(key, ct);
        }
    }

    private async Task RequireWritePermissionAsync(ReconciliationExecutionKey key, CancellationToken ct)
    {
        if (!await families.HasCurrentWritePermissionAsync(key, ct))
            throw new ReconciliationPreviewException("reconciliation_execution_forbidden");
    }

    private async Task RequireVisibilityAsync(Plan plan, CancellationToken ct)
    {
        var visible = plan switch
        {
            { AgentToolSet: { } agentToolSet } => await families.IsAgentToolSetVisibleAsync(agentToolSet, ct),
            { ToolRelay: { } relay } => await families.IsToolRelayVisibleAsync(relay, ct),
            { ToolSet: { } toolSet } => await families.IsToolSetVisibleAsync(toolSet, ct),
            _ => await families.IsVisibleAsync(plan.Cohort!, ct)
        };
        if (!visible)
            throw new ReconciliationPreviewException("reconciliation_execution_forbidden");
    }

    private async Task<ReconciliationExecutionEntry> RequireEntryAsync(ReconciliationExecutionKey key, CancellationToken ct) =>
        await store.GetAsync(key, ct) ?? throw new ReconciliationPreviewException("reconciliation_operation_unavailable");

    private static string Fingerprint(ReconciliationExecutionRequest request)
    {
        var review = request.Review;
        if (request.OperationId == Guid.Empty || request.ExpectedDigest is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit)
            || review is null || review.From is null or { Length: > 512 } || review.To is null or { Length: > 512 }
            || review.Consumers is not { Count: 1 or 2 } || review.Consumers.Any(id => id is null or { Length: > 512 })
            || (review.Consumers.Count == 2 && review.TargetVersions?.Count != 1) || review.TargetVersions?.Count > 1
            || review.TargetVersions?.Any(pair => pair.Key.Length > 512 || pair.Value is null or { Length: > 128 }) == true)
            throw new ReconciliationPreviewException("reconciliation_request_invalid");
        return JsonSerializer.Serialize(new
        {
            Digest = digest,
            review.From,
            review.To,
            review.Namespace,
            Consumers = review.Consumers.Order(StringComparer.Ordinal).ToArray(),
            Versions = review.TargetVersions?.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray() ?? []
        }, Json);
    }

    private static bool Succeeded(string status) => status is "published" or "unchanged";
    private static bool Admitted(string status) => status is "running" or "retry-required";

    private static Action? Next(State state)
    {
        if (Admitted(state.First.Status) || (state.First.Status == "pending" && !state.CancelRequested)) return Action.First;
        if (state.Second is { } second && Succeeded(state.First.Status)
            && (Admitted(second.Status) || (second.Status == "pending" && !state.CancelRequested)))
            return Action.Second;
        return null;
    }

    private static Step Select(State state, Action action) => action == Action.First ? state.First : state.Second!;
    private static State With(State state, Action action, Step value) =>
        action == Action.First ? state with { First = value } : state with { Second = value };

    private static ReconciliationExecutionResult Present(Guid operationId, Plan plan, State state)
    {
        var next = Next(state);
        var status = next is { } action
            ? Select(state, action).Status == "retry-required" ? "retry-required" : state.CancelRequested ? "cancelling" : "running"
            : Succeeded((state.Second ?? state.First).Status) ? "completed"
            : state.CancelRequested ? "cancelled" : Succeeded(state.First.Status) ? "partial" : "failed";
        var first = state.First;
        var second = state.Second;
        if (next is null)
        {
            if (first.Status == "pending") first = new("cancelled");
            if (second?.Status == "pending") second = state.CancelRequested ? new("cancelled") : new("blocked", "prerequisite-not-published");
        }
        if (plan.AgentToolSet is { } agentToolSet)
        {
            var adoption = (agentToolSet.Selection.SourceRevision, "adopt", first);
            return agentToolSet.Selection.Flow is { } flow && second is not null
                ? Result(adoption, (flow.Publication, "publish", second))
                : Result(adoption);
        }
        if ((plan.ToolRelay?.Selection.PreviousPublication ?? plan.ToolSet?.Selection.ToolSetVersion) is { } selectedPublication)
            return Result((selectedPublication, "publish", first));
        var selection = plan.Cohort!.Selection;
        return Result((selection.AgentRevision, "adopt", first), (selection.FlowVersion, "publish", second!));

        // The plan's selected nodes have already passed the current visibility check. Return only their scoped names.
        ReconciliationExecutionResult Result(params (SystemGraphNode Node, string Action, Step Step)[] selected) =>
            new(operationId, status, selected.Select(item => new ReconciliationExecutionAction(item.Node.Id,
                item.Action, item.Step.Status, item.Step.Reason, item.Step.Publication)).ToArray())
            {
                ConsumerNames = selected.ToDictionary(item => item.Node.Id,
                    item => $"{item.Node.Identity.Namespace}/{item.Node.Identity.Name}", StringComparer.Ordinal)
            };
    }

    private static Plan ReadPlan(ReconciliationExecutionEntry entry)
    {
        var plan = Deserialize<Plan>(entry.PlanJson);
        if (plan is not ({ Cohort: not null, ToolSet: null, ToolRelay: null, AgentToolSet: null, SecondActionId: not null }
            or { Cohort: null, ToolSet: not null, ToolRelay: null, AgentToolSet: null, SecondActionId: null }
            or { Cohort: null, ToolSet: null, ToolRelay: not null, AgentToolSet: null, SecondActionId: null }
            or { Cohort: null, ToolSet: null, ToolRelay: null, AgentToolSet: { Selection.Flow: null, FlowEvidence: null }, SecondActionId: null }
            or { Cohort: null, ToolSet: null, ToolRelay: null, AgentToolSet: { Selection.Flow: not null, FlowEvidence: not null }, SecondActionId: not null }))
            throw new ReconciliationPreviewException("reconciliation_operation_unavailable");
        return plan;
    }
    private static T Deserialize<T>(string value) where T : class => JsonSerializer.Deserialize<T>(value, Json)
        ?? throw new ReconciliationPreviewException("reconciliation_operation_unavailable");
    private static string Serialize(State state) => JsonSerializer.Serialize(state, Json);

    private enum Action { First, Second }
    private sealed record Plan(string Fingerprint, ReviewedReconciliationCohort? Cohort,
        [property: JsonPropertyName("agentActionId")] Guid FirstActionId,
        [property: JsonPropertyName("flowActionId")] Guid? SecondActionId,
        ReviewedToolSetReconciliation? ToolSet = null, ReviewedToolRelayPublication? ToolRelay = null,
        ReviewedAgentToolSetAdoption? AgentToolSet = null);
    private sealed record Step(string Status, string? Reason = null, string? Publication = null, string? ContinuationEvidence = null);
    private sealed record Attempt(Guid Id, DateTimeOffset ExpiresAt);
    private sealed record State([property: JsonPropertyName("agent")] Step First,
        [property: JsonPropertyName("flow")] Step? Second, bool CancelRequested = false, Attempt? Attempt = null);
}
