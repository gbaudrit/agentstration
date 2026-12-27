using System.Text.Json;
using Agentstration.Reconciliation.Contracts;
using Agentstration.SystemGraph;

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
        var entry = await store.GetAsync(key, cancellationToken);
        if (entry is null)
        {
            try
            {
                var reviewed = await preview.ReviewAsync(request.Review, cancellationToken);
                if (!string.Equals(reviewed.Preview.Digest, request.ExpectedDigest, StringComparison.Ordinal))
                    throw new ReconciliationPreviewException("reconciliation_review_stale");
                if (reviewed.Cohort is not { } cohort || cohort.Owner.Value != key.Scope)
                    throw new ReconciliationPreviewException("reconciliation_execution_unavailable");
                var initial = new Plan(fingerprint, cohort, Guid.NewGuid(), Guid.NewGuid());
                entry = await store.GetOrCreateAsync(key, JsonSerializer.Serialize(initial, Json),
                    Serialize(new State(new("pending"), new("pending"))), cancellationToken);
            }
            catch (Exception exception) when (exception is ReconciliationPreviewException or SystemGraphException { Code: "system_graph_changed" })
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
            var accepted = await store.TryUpdateAsync(key, entry.Version, Serialize(admitted), cancellationToken);
            if (accepted is null)
            {
                entry = await RequireEntryAsync(key, cancellationToken);
                continue;
            }

            // Admitted actions keep a stable family key. A repeat can recover the family result
            // even if the request stopped after publication and before writing this checkpoint.
            var outcome = action == Action.Agent
                ? await families.AdoptAsync(plan.Cohort, plan.AgentActionId, cancellationToken)
                : await families.PublishAsync(plan.Cohort, plan.FlowActionId, state.Agent.ContinuationEvidence!, cancellationToken);
            if (action == Action.Agent && Succeeded(outcome.Status) && outcome.ContinuationEvidence is null)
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
        var entry = await store.GetAsync(key, cancellationToken);
        if (entry is null) return null;
        var plan = ReadPlan(entry);
        await RequireVisibilityAsync(plan, cancellationToken);
        while (true)
        {
            var state = Deserialize<State>(entry.StateJson);
            if (Next(state) is null || state.CancelRequested) return Present(operationId, plan, state);
            var cancelled = state with { CancelRequested = true };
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

    private async Task RequireVisibilityAsync(Plan plan, CancellationToken ct)
    {
        if (!await families.IsVisibleAsync(plan.Cohort, ct))
            throw new ReconciliationPreviewException("reconciliation_execution_forbidden");
    }

    private async Task<ReconciliationExecutionEntry> RequireEntryAsync(ReconciliationExecutionKey key, CancellationToken ct) =>
        await store.GetAsync(key, ct) ?? throw new ReconciliationPreviewException("reconciliation_operation_unavailable");

    private static string Fingerprint(ReconciliationExecutionRequest request)
    {
        var review = request.Review;
        if (request.OperationId == Guid.Empty || request.ExpectedDigest is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit)
            || review is null || review.From is null or { Length: > 512 } || review.To is null or { Length: > 512 }
            || review.Consumers is not { Count: 2 } || review.Consumers.Any(id => id is null or { Length: > 512 })
            || review.TargetVersions is not { Count: 1 } || review.TargetVersions.Any(pair => pair.Key.Length > 512 || pair.Value is null or { Length: > 128 }))
            throw new ReconciliationPreviewException("reconciliation_request_invalid");
        return JsonSerializer.Serialize(new
        {
            Digest = digest,
            review.From,
            review.To,
            review.Namespace,
            Consumers = review.Consumers.Order(StringComparer.Ordinal).ToArray(),
            Versions = review.TargetVersions.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray()
        }, Json);
    }

    private static bool Succeeded(string status) => status is "published" or "unchanged";
    private static bool Admitted(string status) => status is "running" or "retry-required";

    private static Action? Next(State state)
    {
        if (Admitted(state.Agent.Status) || (state.Agent.Status == "pending" && !state.CancelRequested)) return Action.Agent;
        if (Succeeded(state.Agent.Status) && (Admitted(state.Flow.Status) || (state.Flow.Status == "pending" && !state.CancelRequested)))
            return Action.Flow;
        return null;
    }

    private static Step Select(State state, Action action) => action == Action.Agent ? state.Agent : state.Flow;
    private static State With(State state, Action action, Step value) =>
        action == Action.Agent ? state with { Agent = value } : state with { Flow = value };

    private static ReconciliationExecutionResult Present(Guid operationId, Plan plan, State state)
    {
        var next = Next(state);
        var status = next is { } action
            ? Select(state, action).Status == "retry-required" ? "retry-required" : state.CancelRequested ? "cancelling" : "running"
            : Succeeded(state.Flow.Status) ? "completed" : state.CancelRequested ? "cancelled" : Succeeded(state.Agent.Status) ? "partial" : "failed";
        var agent = state.Agent;
        var flow = state.Flow;
        if (next is null)
        {
            if (agent.Status == "pending") agent = new("cancelled");
            if (flow.Status == "pending") flow = state.CancelRequested ? new("cancelled") : new("blocked", "prerequisite-not-published");
        }
        return new(operationId, status,
        [
            new(plan.Cohort.Selection.AgentRevision.Id, "adopt", agent.Status, agent.Reason, agent.Publication),
            new(plan.Cohort.Selection.FlowVersion.Id, "publish", flow.Status, flow.Reason, flow.Publication)
        ]);
    }

    private static Plan ReadPlan(ReconciliationExecutionEntry entry) => Deserialize<Plan>(entry.PlanJson);
    private static T Deserialize<T>(string value) where T : class => JsonSerializer.Deserialize<T>(value, Json)
        ?? throw new ReconciliationPreviewException("reconciliation_operation_unavailable");
    private static string Serialize(State state) => JsonSerializer.Serialize(state, Json);

    private enum Action { Agent, Flow }
    private sealed record Plan(string Fingerprint, ReviewedReconciliationCohort Cohort, Guid AgentActionId, Guid FlowActionId);
    private sealed record Step(string Status, string? Reason = null, string? Publication = null, string? ContinuationEvidence = null);
    private sealed record Attempt(Guid Id, DateTimeOffset ExpiresAt);
    private sealed record State(Step Agent, Step Flow, bool CancelRequested = false, Attempt? Attempt = null);
}
