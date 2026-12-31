using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeWorkerOperationGateway
{
    public async Task<FlowAgentConstraintReview?> ReviewAgentConstraintsAsync(ResourceScopeRef scope, string runId, string step,
        Guid reviewId, string? candidate, JsonElement? session, CancellationToken ct)
    {
        if (await ConstraintStepAsync(scope, runId, step, ct) is not { } exact) return null;
        var rules = exact.Step.Constraints!;
        var output = rules.OfType<FlowOutputContractConstraint>().SingleOrDefault();
        var contract = output is null ? null : ResolveAgentOutput(exact.Run, exact.Step);
        return candidate is null ? await constraints.ReadAsync(scope, runId, step, ct) ?? new(false, null, null, null, null)
            : session is { ValueKind: JsonValueKind.Object } checkpoint
                ? await constraints.ReviewAsync(scope, runId, step, reviewId, rules.OfType<FlowToolCallsConstraint>().ToArray(), candidate, checkpoint, ct, output, contract)
                : throw new RuntimeGovernedOperationException("agent_constraint_session_invalid", "The Agent constraint review requires its session checkpoint.");
    }

    public async Task ValidateAcceptedGraphAgentOutputAsync(ResourceScopeRef scope, string runId, string step, JsonElement? output,
        CancellationToken cancellationToken)
    {
        if (await ConstraintStepAsync(scope, runId, step, cancellationToken) is not { } exact
            || await constraints.ReadAsync(scope, runId, step, cancellationToken) is not { Accepted: true, Candidate: { } candidate }
            || !SameOutput(output, DataContracts.ReadText(ResolveAgentOutput(exact.Run, exact.Step), candidate, "agent-output", runId, step)))
            throw new RuntimeGovernedOperationException("agent_constraint_review_required",
                "The Agent step output must match its accepted response.");
    }

    private static ResolvedDataContract ResolveAgentOutput(FlowRun run, AgentFlowStepDefinition step)
    {
        var agent = step.Agent;
        var origin = FormattableString.Invariant($"agent:{agent.Namespace ?? run.FlowId.Namespace}/{agent.ResourceId}@{agent.Version}/output");
        return FlowDataContracts.AgentOutput(run.DefinitionSnapshot.Graph, step.Name, run.Id, origin,
            agent.OutputSchema, agent.OutputContract, run.ContractContext, agent.InputSchema)
            ?? throw new RuntimeGovernedOperationException("agent_output_contract_required", "The Agent step requires an effective output contract.");
    }

    private async Task<IToolDispatchGate?> ResolveConstraintDispatchGateAsync(RuntimeGovernedToolRequest request, CancellationToken ct)
    {
        if (request.ContextPreparation is not null || request.StepName is not { } step || request.StepExecutionId is null)
            return null;
        if (await ConstraintStepAsync(request.ExecutionScopeRef, request.RunId, step, ct) is not { } exact) return null;
        var rules = exact.Step.Constraints!.OfType<FlowToolCallsConstraint>().ToArray();
        if (rules.Any(rule => rule.Tool == request.Tool.Id && (rule.ToolUid != request.Tool.Uid || rule.ToolGeneration != request.Tool.Generation)))
            throw new RuntimeGovernedOperationException("agent_constraint_tool_changed", "The declared Tool exposure changed.");
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request.Arguments)));
        return new ConstraintDispatchGate(constraints, request.ExecutionScopeRef, request.RunId, step, rules, request.Tool.Id,
            request.ToolCallId.ToString("N"), digest);
    }

    private async Task<(FlowRun Run, AgentFlowStepDefinition Step)?> ConstraintStepAsync(ResourceScopeRef scope, string runId, string step, CancellationToken ct)
    {
        var run = (await flowRunRepository.GetRunExactAsync(scope, runId, ct))?.Value;
        if (run?.DefinitionSnapshot.Graph?.Steps.SingleOrDefault(value => value.Name == step)
            is not AgentFlowStepDefinition { Constraints.Count: > 0 } agent)
            return null;
        if (run.TransientPayloads || run.SecretInputs.Count > 0)
            throw new RuntimeGovernedOperationException("agent_constraint_requires_durable_input", "Agent constraints require durable invocation state.");
        return (run, agent);
    }

    private sealed record ConstraintDispatchGate(FlowAgentConstraintLedger Ledger, ResourceScopeRef Scope, string RunId, string Step,
        IReadOnlyList<FlowToolCallsConstraint> Rules, string Tool, string CallId, string Digest) : IToolDispatchGate
    {
        public async ValueTask<ToolInvocationResult> DispatchAsync(Func<CancellationToken, ValueTask<ToolInvocationResult>> dispatch, CancellationToken ct) =>
            await Ledger.DispatchAsync(Scope, RunId, Step, Rules, Tool, CallId, Digest, dispatch, ct);
    }
}
