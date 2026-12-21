using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeWorkerOperationGateway
{
    public async Task<FlowAgentConstraintReview?> ReviewAgentConstraintsAsync(ResourceScopeRef scope, string runId, string step,
        Guid reviewId, string? candidate, JsonElement? session, CancellationToken ct)
    {
        var rules = await ConstraintRulesAsync(scope, runId, step, ct);
        if (rules is null) return null;
        return candidate is null ? await constraints.ReadAsync(scope, runId, step, ct) ?? new(false, null, null, null, null)
            : session is { ValueKind: JsonValueKind.Object } checkpoint
                ? await constraints.ReviewAsync(scope, runId, step, reviewId, rules, candidate, checkpoint, ct)
                : throw new RuntimeGovernedOperationException("agent_constraint_session_invalid", "The Agent constraint review requires its session checkpoint.");
    }

    private async Task<IToolDispatchGate?> ResolveConstraintDispatchGateAsync(RuntimeGovernedToolRequest request, CancellationToken ct)
    {
        if (request.ContextPreparation is not null || request.StepName is not { } step || request.StepExecutionId is null)
            return null;
        var rules = await ConstraintRulesAsync(request.ExecutionScopeRef, request.RunId, step, ct);
        if (rules is null) return null;
        if (rules.Any(rule => rule.Tool == request.Tool.Id && (rule.ToolUid != request.Tool.Uid || rule.ToolGeneration != request.Tool.Generation)))
            throw new RuntimeGovernedOperationException("agent_constraint_tool_changed", "The declared Tool exposure changed.");
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request.Arguments)));
        return new ConstraintDispatchGate(constraints, request.ExecutionScopeRef, request.RunId, step, rules, request.Tool.Id,
            request.ToolCallId.ToString("N"), digest);
    }

    private async Task<FlowToolCallsConstraint[]?> ConstraintRulesAsync(ResourceScopeRef scope, string runId, string step, CancellationToken ct)
    {
        var run = (await flowRunRepository.GetRunExactAsync(scope, runId, ct))?.Value;
        if (run?.DefinitionSnapshot.Graph?.Steps.SingleOrDefault(value => value.Name == step)
            is not AgentFlowStepDefinition { Constraints.Count: > 0 } agent)
            return null;
        if (run.TransientPayloads || run.SecretInputs.Count > 0)
            throw new RuntimeGovernedOperationException("agent_constraint_requires_durable_input", "Agent constraints require durable invocation state.");
        return agent.Constraints.Cast<FlowToolCallsConstraint>().ToArray();
    }

    private sealed record ConstraintDispatchGate(FlowAgentConstraintLedger Ledger, ResourceScopeRef Scope, string RunId, string Step,
        IReadOnlyList<FlowToolCallsConstraint> Rules, string Tool, string CallId, string Digest) : IToolDispatchGate
    {
        public async ValueTask<ToolInvocationResult> DispatchAsync(Func<CancellationToken, ValueTask<ToolInvocationResult>> dispatch, CancellationToken ct) =>
            await Ledger.DispatchAsync(Scope, RunId, Step, Rules, Tool, CallId, Digest, dispatch, ct);
    }
}
