using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Runtime;

/// <summary>Changes to an occurrence are admitted as immutable, consecutive versions.</summary>
public sealed class FlowAgentConstraintLedger(IRuntimeExecutionStateStore states, TimeProvider clock,
    IRuntimeDeferredPayloadProtector? protection = null, bool preserveToolDefinitionsDuringOutputCorrection = false)
{
    internal const string RuntimeType = "flow-agent-constraints";
    private const int MaximumCalls = 128;
    private const int MaximumPayloadBytes = 384 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal async Task<RuntimeGovernedModelResponse> InvokeModelAsync(RuntimeGovernedModelRequest request,
        string run, string step, Func<RuntimeGovernedModelRequest, Task<RuntimeGovernedModelResponse>> invoke, CancellationToken ct)
    {
        var scope = request.ExecutionScopeRef;
        var (_, state) = await LoadAsync(scope, run, step, ct);
        if (state.Review is { Accepted: true } || state.Review?.ErrorCode is not null)
            throw Error("agent_constraint_occurrence_closed");

        var isOutputCorrection = state.Review?.ContractFailure is not null;
        var correctingOutput = request.UsesDeferredGraphOutputCorrection && isOutputCorrection;
        if (isOutputCorrection) request = request with { IsOutputCorrection = true };
        if (correctingOutput && !state.PreserveToolDefinitionsDuringOutputCorrection)
            request = request with { Agent = request.Agent with { Tools = [] }, Tools = [] };

        // A constrained MAF turn begins with a user message. Each subsequent model request
        // contains the full Tool results received since that message, including parallel batches.
        var position = request.Messages.Reverse().TakeWhile(message => message.Role != RuntimeMessageRole.User)
            .SelectMany(message => message.Contents).Count(content => content is RuntimeGovernedModelToolResult);
        var round = state.Corrections.Values.Sum();
        var key = FormattableString.Invariant($"{step}/model/{round}/{position}");
        // A required-Tool correction may add a user message before output review starts.
        // Keep the normal coordinate for sessions that never need that correction.
        if (request.UsesDeferredGraphOutputCorrection)
        {
            var toolRound = request.Messages.Count(message => message.Role == RuntimeMessageRole.User) - round - 1;
            if (toolRound > 0) key += FormattableString.Invariant($"/required/{toolRound}");
        }
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { request.Messages, request.Tools, request.PreparedContext }, Json)));

        var previous = await states.GetExactAsync(scope, run, RuntimeType, key, ct);
        if (previous is null)
        {
            var response = await invoke(request);
            if (correctingOutput && response.Contents.Any(content => content is RuntimeGovernedModelToolCall))
                throw Error("agent_constraint_output_correction_tool_call");
            var payload = JsonSerializer.SerializeToElement(new ModelResponse(digest, response), Json);
            DemandBounded(payload.GetRawText());
            if (response.Contents.Any(content => content is RuntimeGovernedModelReasoning))
            {
                if (protection is null || request.AssignmentId is not { } assignment)
                    throw Error("agent_constraint_model_continuation_unavailable");
                payload = JsonSerializer.SerializeToElement(protection.Protect(scope, assignment, key, payload));
            }
            if (await states.TryCreateAsync(new(scope, run, RuntimeType, key, payload, clock.GetUtcNow(), step), ct))
                return response;
            previous = await states.GetExactAsync(scope, run, RuntimeType, key, ct);
        }
        var recordedPayload = previous?.Payload;
        if (recordedPayload is { ValueKind: JsonValueKind.String } protectedPayload)
        {
            if (protection is null || request.AssignmentId is not { } assignment)
                throw Error("agent_constraint_model_continuation_unavailable");
            recordedPayload = protection.Unprotect(scope, assignment, key, protectedPayload.GetString()!);
        }
        var recorded = recordedPayload?.Deserialize<ModelResponse>(Json);
        if (recorded is null || recorded.RequestDigest != digest)
            throw Error("agent_constraint_model_request_changed");
        return recorded.Response;
    }

    public async Task<ToolInvocationResult> DispatchAsync(ResourceScopeRef scope, string run, string step,
        IReadOnlyList<FlowToolCallsConstraint> constraints, string tool, string callId, string argumentDigest,
        Func<CancellationToken, ValueTask<ToolInvocationResult>> dispatch, CancellationToken ct)
    {
        var existing = await UpdateAsync<Call?>(scope, run, step, state =>
        {
            if (state.Calls.TryGetValue(callId, out var call))
            {
                if (call.Tool != tool || call.ArgumentDigest != argumentDigest) throw Error("agent_constraint_call_changed");
                return (null, call);
            }
            if (state.Review is { Accepted: true } || state.Review?.ErrorCode is not null)
                throw Error("agent_constraint_occurrence_closed");
            if (state.Review?.ContractFailure is not null)
                throw Error("agent_constraint_output_correction_tool_call");
            if (state.Calls.Count >= MaximumCalls || constraints.Any(rule => rule.Tool == tool && rule.HasMaximum
                && Count(state, rule, includePending: true) >= rule.Count))
                throw Error("agent_constraint_tool_limit");
            var reserved = new Call(tool, argumentDigest, false, false, null);
            return (state with { Calls = new(state.Calls, StringComparer.Ordinal) { [callId] = reserved } }, null);
        }, ct);
        if (existing is not null)
        {
            if (existing.Failure is { } failure) throw Error(failure);
            var outcome = await ReadOutputAsync(scope, run, step, callId, ct);
            if (outcome is null) throw Error("agent_constraint_call_pending");
            if (!existing.Finished) await FinishAsync(scope, run, step, callId, false, null, ct);
            return outcome;
        }

        string? failureCode = null;
        var refused = false;
        try
        {
            var result = await dispatch(ct);
            var payload = JsonSerializer.SerializeToElement(result, Json);
            DemandBounded(payload.GetRawText());
            await states.TryCreateAsync(new(scope, run, RuntimeType, OutputId(step, callId), payload, clock.GetUtcNow(), step), ct);
            return result;
        }
        catch (OperationCanceledException)
        {
            failureCode = "agent_constraint_tool_cancelled";
            throw;
        }
        catch (Exception exception)
        {
            failureCode = exception switch
            {
                RuntimeGovernedOperationException governed => governed.Code,
                ToolDefinitionInvocationException toolFailure => toolFailure.Code,
                ToolExecutionDeniedException denied => denied.Code,
                _ => "agent_constraint_tool_failed"
            };
            refused = exception is ToolExecutionDeniedException or AuthorizationDeniedException or ToolInputValidationException;
            throw;
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                await FinishAsync(scope, run, step, callId, refused, failureCode, ct);
        }
    }

    private Task<bool> FinishAsync(ResourceScopeRef scope, string run, string step, string callId, bool refused,
        string? failure, CancellationToken ct) => UpdateAsync(scope, run, step, state =>
    {
        var call = state.Calls[callId];
        if (call.Finished) return (null, false);
        var calls = new Dictionary<string, Call>(state.Calls, StringComparer.Ordinal)
        {
            [callId] = call with { Finished = true, Refused = refused, Failure = failure }
        };
        return (state with { Calls = calls }, true);
    }, ct);

    private async Task<ToolInvocationResult?> ReadOutputAsync(ResourceScopeRef scope, string run, string step,
        string callId, CancellationToken ct) =>
        (await states.GetExactAsync(scope, run, RuntimeType, OutputId(step, callId), ct))?.Payload.Deserialize<ToolInvocationResult>(Json);

    public async Task<FlowAgentConstraintReview?> ReadAsync(ResourceScopeRef scope, string run, string step, CancellationToken ct) =>
        (await LoadAsync(scope, run, step, ct)).State.Review;

    public async Task<FlowAgentConstraintReview> ReviewAsync(ResourceScopeRef scope, string run, string step, Guid reviewId,
        IReadOnlyList<FlowToolCallsConstraint> constraints, string candidate, JsonElement session, CancellationToken ct,
        FlowOutputContractConstraint? outputConstraint = null, ResolvedDataContract? outputContract = null)
    {
        DemandBounded(candidate);
        DemandBounded(session.GetRawText());
        var loaded = await LoadAsync(scope, run, step, ct);
        foreach (var call in loaded.State.Calls.Where(entry => !entry.Value.Finished))
            if (await ReadOutputAsync(scope, run, step, call.Key, ct) is not null)
                await FinishAsync(scope, run, step, call.Key, false, null, ct);

        return await UpdateAsync(scope, run, step, state =>
        {
            if (state.ReviewId == reviewId && state.Review is { } replay) return (null, replay);
            if (state.Review is { Accepted: true } || state.Review?.ErrorCode is not null)
                throw Error("agent_constraint_occurrence_closed");
            if (state.Calls.Values.Any(call => !call.Finished)) throw Error("agent_constraint_call_pending");

            var missing = constraints.FirstOrDefault(rule => rule.HasMinimum && Count(state, rule) < rule.Count);
            var budgets = new Dictionary<string, int>(state.Corrections, StringComparer.Ordinal);
            FlowAgentConstraintReview review;
            if (missing is null)
                review = ReviewOutput(run, step, candidate, session, outputConstraint, outputContract, budgets);
            else if (budgets.GetValueOrDefault(missing.Id) >= missing.Retries)
                review = new(false, null, "agent_constraint_tool_count_unsatisfied", null, null);
            else
            {
                budgets[missing.Id] = budgets.GetValueOrDefault(missing.Id) + 1;
                var count = Count(state, missing);
                var message = missing.Correction
                    ?? $"Complete the required Tool calls for '{missing.Tool}': {count} of {missing.Count} recorded. Then return your answer.";
                review = new(false, message, null, null, session.Clone());
            }
            // Keep the first repair's Tool declaration policy across authority restarts and later repairs.
            var preserveToolDefinitions = state.Review?.ContractFailure is not null
                ? state.PreserveToolDefinitionsDuringOutputCorrection
                : review is { ContractFailure: not null, ErrorCode: null } && preserveToolDefinitionsDuringOutputCorrection;
            return (state with
            {
                ReviewId = reviewId,
                Review = review,
                Corrections = budgets,
                PreserveToolDefinitionsDuringOutputCorrection = preserveToolDefinitions
            }, review);
        }, ct);
    }

    private static FlowAgentConstraintReview ReviewOutput(string run, string step, string candidate, JsonElement session,
        FlowOutputContractConstraint? rule, ResolvedDataContract? contract, Dictionary<string, int> budgets)
    {
        if (rule is null) return new(true, null, null, candidate, null);
        ArgumentNullException.ThrowIfNull(contract);
        try
        {
            _ = DataContracts.ReadText(contract, candidate, "agent-output", run, step);
            return new(true, null, null, candidate, null);
        }
        catch (DataContractException error)
        {
            if (budgets.GetValueOrDefault(rule.Id) >= rule.Retries)
                return new(false, null, error.Code, null, null) { ContractFailure = error.Failure };
            budgets[rule.Id] = budgets.GetValueOrDefault(rule.Id) + 1;
            const string instruction = "Correct the previous answer. Return only the result required by the output contract.";
            var correction = $"{instruction} Use the input and results already available. Do not call Tools again.\n{error.Message}";
            return new(false, correction, null, null, session.Clone()) { ContractFailure = error.Failure };
        }
    }

    private async Task<T> UpdateAsync<T>(ResourceScopeRef scope, string run, string step,
        Func<Ledger, (Ledger? Updated, T Result)> change, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (revision, current) = await LoadAsync(scope, run, step, ct);
            var (updated, result) = change(current);
            if (updated is null) return result;
            var next = checked(revision + 1);
            // The independently stored outcome payloads are not repeated when copying the counters.
            if (await states.TryCreateAsync(new(scope, run, RuntimeType, $"{step}/{next}",
                JsonSerializer.SerializeToElement(new Entry(next, updated), Json), clock.GetUtcNow(), $"{step}/ledger"), ct))
                return result;
        }
    }

    private async Task<(int Revision, Ledger State)> LoadAsync(ResourceScopeRef scope, string run, string step, CancellationToken ct)
    {
        var records = await states.ListExactAsync(scope, run, RuntimeType, $"{step}/ledger", ct);
        var latest = records.Select(record => record.Payload.Deserialize<Entry>(Json)!)
            .MaxBy(entry => entry.Revision);
        return (latest?.Revision ?? 0, latest?.State ?? new(new(StringComparer.Ordinal), new(StringComparer.Ordinal), null, null));
    }

    private static string OutputId(string step, string call) => $"{step}/result/{call}";
    private static int Count(Ledger state, FlowToolCallsConstraint rule, bool includePending = false) => state.Calls.Values
        .Count(call => call.Tool == rule.Tool && !call.Refused && (rule.CountMode == FlowToolCallCountMode.Dispatched
            || call.Finished && call.Failure is null || includePending && !call.Finished));

    private static void DemandBounded(string value)
    {
        if (Encoding.UTF8.GetByteCount(value) > MaximumPayloadBytes)
            throw Error("agent_constraint_state_limit");
    }

    private static RuntimeGovernedOperationException Error(string code) =>
        new(code, code switch
        {
            "agent_constraint_output_correction_tool_call" => "Output correction uses the Tool results already available for this Agent step.",
            "agent_constraint_tool_limit" => "The Agent step has reached its Tool call limit.",
            "agent_constraint_call_pending" => "A Tool call is still pending for this Agent step.",
            "agent_constraint_call_changed" => "The same logical Tool call must keep its exposure and arguments.",
            "agent_constraint_model_request_changed" => "The Agent model request differs from the recorded turn.",
            "agent_constraint_state_limit" => "The Agent constraint state exceeds its durable payload limit.",
            _ => "The Agent constraint operation could not complete."
        })
        { IsPublicDiagnostic = true };

    private sealed record ModelResponse(string RequestDigest, RuntimeGovernedModelResponse Response);
    private sealed record Call(string Tool, string ArgumentDigest, bool Finished, bool Refused, string? Failure);
    private sealed record Ledger(Dictionary<string, Call> Calls, Dictionary<string, int> Corrections,
        Guid? ReviewId, FlowAgentConstraintReview? Review, bool PreserveToolDefinitionsDuringOutputCorrection = false);
    private sealed record Entry(int Revision, Ledger State);
}
