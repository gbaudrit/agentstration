using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Core;

public sealed record RuntimeFlowOutputPlan(ResolvedDataContract? Contract, IReadOnlyList<string>? FullResponseProcessorIds);

public interface IRuntimeFlowReferenceOutputContracts
{
    Task<RuntimeFlowOutputPlan?> ResolveAsync(ResourceScopeRef scope, string runId, string? outputName,
        CancellationToken cancellationToken);
}

/// <summary>Checks an accepted candidate before the assignment can publish terminal success.</summary>
public sealed class RuntimeReferenceFinalizer(IRuntimeRunStore runs, IRuntimeExecutionMaterialResolver materials,
    RuntimeReferenceRegistry registry, TimeProvider clock, IRuntimeFlowReferenceOutputContracts? flowContracts = null,
    RuntimeOutputPipeline? outputPipeline = null)
{
    public async Task<bool> RequiresValidationAsync(RuntimeWorkerAssignment assignment, RuntimeAssignmentTerminalCommand command,
        CancellationToken cancellationToken)
    {
        if (Candidate(assignment, command)?.GetRawText() is { } raw && RuntimeReferenceDelivery.MayContainMarker(raw))
            return true;
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.FlowRun)
            return await FlowPlanAsync(assignment, cancellationToken) is { Contract: not null } or { FullResponseProcessorIds.Count: > 0 };
        var stored = await runs.GetExactAsync(assignment.ExecutionScopeRef, assignment.TargetRunId, cancellationToken);
        return stored?.Value.Properties.RequiresFullResponse == true;
    }

    public async Task<RuntimeAssignmentTerminalCommand> ValidateAsync(RuntimeWorkerAssignment assignment,
        RuntimeAssignmentTerminalCommand command, CancellationToken cancellationToken)
    {
        var remaining = assignment.CurrentAttempt?.LeaseExpiresAt - clock.GetUtcNow();
        if (remaining is null || remaining <= TimeSpan.Zero)
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LeaseExpired, "The assignment lease ended before result validation.");
        using var limit = new CancellationTokenSource(remaining.Value, clock);
        using var validation = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        var token = validation.Token;
        try
        {
            var material = await materials.ResolveAsync(assignment, token);
            var run = RuntimeReferenceRun.Authorized(assignment, material);
            var candidate = Candidate(assignment, command);
            var direct = material as RuntimeDirectAgentExecutionMaterial;
            var flow = direct is null ? await FlowPlanAsync(assignment, token) : null;
            var ids = direct is null ? flow?.FullResponseProcessorIds
                : (await runs.GetExactAsync(assignment.ExecutionScopeRef, assignment.TargetRunId, token))?.Value.Properties.FullResponseProcessorIds;
            var outputContract = direct is not null
                ? DataContracts.Declared(direct.Agent.OutputSchema, "agent/output") : flow?.Contract;
            var schema = outputContract?.Schema;
            var validateContract = outputContract is not null;
            if (candidate is null)
                return validateContract || ids is { Count: > 0 } ? Rejected(command, "reference_output_required") : command;
            if (candidate.Value.GetRawText().Length > RuntimeOutputPipeline.MaximumOutputLength)
                return Rejected(command, "reference_output_limit");
            if (ids is { Count: > 0 })
            {
                if (outputPipeline is null) return Rejected(command, "output_processor_unavailable");
                var symbolic = await outputPipeline.ProcessAsync(candidate.Value, ids, token);
                candidate = symbolic;
                command = direct is null ? command with { SymbolicFlowOutput = symbolic } : command with
                {
                    Candidate = symbolic,
                    Response = symbolic.ValueKind == JsonValueKind.String ? symbolic.GetString() : symbolic.GetRawText()
                };
            }

            var containsDocuments = false;
            Task<JsonElement> RenderAsync(bool maskDocuments) => RuntimeReferenceJson.MapStringsAsync(candidate.Value, schema,
                async (text, field, _, ct) =>
                {
                    if (!text.Contains("[[", StringComparison.Ordinal)) return text;
                    var output = new RuntimeReferenceOutputReader((alias, resolveToken) => registry.ResolveAsync(run, alias, resolveToken),
                        strictSyntax: true, requireResolution: validateContract, acceptReferences: !validateContract
                            || ReferencePresentationSchema.AcceptsReference(field, includePresentation: true),
                        resolveDocument: (alias, resolveToken) =>
                        {
                            containsDocuments = true;
                            return maskDocuments ? Task.FromResult<string?>(RuntimeReferenceDelivery.UnavailableValue)
                                : registry.ResolveDocumentAsync(run, alias, run.PrincipalId, null, resolveToken);
                        });
                    return await output.ReadAsync(text, final: true, ct);
                }, token);
            var rendered = await RenderAsync(maskDocuments: false);
            if (rendered.GetRawText().Length > RuntimeOutputPipeline.MaximumOutputLength)
                return Rejected(command, "reference_output_limit");
            if (validateContract)
            {
                var boundary = direct is not null ? "agent-output" : "flow-output";
                DataContracts.Validate(outputContract, rendered, boundary, assignment.TargetRunId);
                // Current permission may be lost after acceptance. The fallback must also satisfy the contract.
                if (containsDocuments)
                    DataContracts.Validate(outputContract, await RenderAsync(maskDocuments: true), boundary, assignment.TargetRunId);
            }
            token.ThrowIfCancellationRequested();
            return command;
        }
        catch (RuntimeGovernedOperationException exception)
        {
            return Rejected(command, exception.Code);
        }
        catch (DataContractException)
        {
            return Rejected(command, "reference_output_contract_invalid");
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new RuntimeAssignmentException(RuntimeAssignmentErrorCodes.LeaseExpired, "The assignment lease ended during result validation.");
        }
    }

    private static JsonElement? Candidate(RuntimeWorkerAssignment assignment, RuntimeAssignmentTerminalCommand command)
    {
        if (assignment.TargetKind == RuntimeAssignmentTargetKind.FlowRun)
            return RuntimeReferenceJson.Property(FlowTerminal(assignment), "output");
        if (command.Candidate is { } candidate) return candidate;
        return command.Response is { } text ? JsonSerializer.SerializeToElement(text) : null;
    }

    private async Task<RuntimeFlowOutputPlan?> FlowPlanAsync(RuntimeWorkerAssignment assignment,
        CancellationToken cancellationToken)
    {
        var terminal = FlowTerminal(assignment);
        if (flowContracts is null
            || string.Equals(RuntimeReferenceJson.ReadString(terminal, "outcome"), "error", StringComparison.OrdinalIgnoreCase)
            || string.Equals(RuntimeReferenceJson.ReadString(terminal, "status"), "failed", StringComparison.OrdinalIgnoreCase))
            return null;
        return await flowContracts.ResolveAsync(assignment.ExecutionScopeRef, assignment.TargetRunId,
            RuntimeReferenceJson.ReadString(terminal, "outputName"), cancellationToken);
    }

    private static JsonElement? FlowTerminal(RuntimeWorkerAssignment assignment) =>
        assignment.ExecutionEvents.LastOrDefault(item => item.RunId == assignment.TargetRunId
            && item.Kind == "RunCompleted")?.Payload;

    private static RuntimeAssignmentTerminalCommand Rejected(RuntimeAssignmentTerminalCommand command, string code) =>
        new(RuntimeAssignmentTerminalOutcome.Failed, command.EventId, Error: "The result could not be delivered under its output contract.", ErrorCode: code);
}
