using System.Text.Json;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;

namespace Agentstration.Runtime.Core;

/// <summary>Checks an accepted candidate before the assignment can publish terminal success.</summary>
public sealed class RuntimeReferenceFinalizer(IRuntimeRunStore runs, IRuntimeExecutionMaterialResolver materials,
    RuntimeReferenceRegistry registry, TimeProvider clock)
{
    public async Task<bool> RequiresValidationAsync(RuntimeWorkerAssignment assignment, RuntimeAssignmentTerminalCommand command,
        CancellationToken cancellationToken)
    {
        if (Candidate(assignment, command)?.GetRawText() is { } raw && RuntimeReferenceDelivery.MayContainMarker(raw))
            return true;
        if (assignment.TargetKind != RuntimeAssignmentTargetKind.RuntimeRun) return false;
        var stored = await runs.GetExactAsync(assignment.ExecutionScopeRef, assignment.TargetRunId, cancellationToken);
        return stored?.Value.Properties.BufferReferenceResponse == true;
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
            var schema = (material as RuntimeDirectAgentExecutionMaterial)?.Agent.OutputSchema;
            var validateContract = ReferencePresentationSchema.HasReferenceFields(schema, includePresentation: true);
            if (candidate is null)
                return validateContract ? Rejected(command, "reference_output_required") : command;
            if (candidate.Value.GetRawText().Length > 2 * 1024 * 1024)
                return Rejected(command, "reference_output_limit");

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
            if (rendered.GetRawText().Length > 2 * 1024 * 1024)
                return Rejected(command, "reference_output_limit");
            if (validateContract)
            {
                var contract = DataContracts.Declared(schema, "agent/output");
                DataContracts.Validate(contract, rendered, "agent-output", assignment.TargetRunId);
                // Current permission may be lost after acceptance. The fallback must also satisfy the contract.
                if (containsDocuments)
                    DataContracts.Validate(contract, await RenderAsync(maskDocuments: true), "agent-output", assignment.TargetRunId);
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
        if (command.Candidate is { } candidate) return candidate;
        if (command.Response is { } text) return JsonSerializer.SerializeToElement(text);
        if (assignment.TargetKind != RuntimeAssignmentTargetKind.FlowRun) return null;
        var payload = assignment.ExecutionEvents.LastOrDefault(item =>
            item.RunId == assignment.TargetRunId && item.Kind == "RunCompleted")?.Payload;
        return RuntimeReferenceJson.Property(payload, "output");
    }

    private static RuntimeAssignmentTerminalCommand Rejected(RuntimeAssignmentTerminalCommand command, string code) =>
        new(RuntimeAssignmentTerminalOutcome.Failed, command.EventId, Error: "The result could not be delivered under its output contract.", ErrorCode: code);
}
