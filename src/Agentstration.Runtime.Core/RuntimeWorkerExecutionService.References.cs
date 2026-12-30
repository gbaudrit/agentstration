using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed partial class RuntimeWorkerExecutionService
{
    public async Task<IReadOnlyList<string>> RegisterReferencesAsync(
        RuntimeAssignmentOwnershipProof proof, Guid tenantId, string runId,
        IReadOnlyList<RuntimeReferenceValue> values, RuntimeReferenceRegistry registry,
        IRuntimeReferencePolicies policies, CancellationToken cancellationToken)
    {
        var authorization = await AuthorizeSideEffectAsync(proof, cancellationToken);
        var assignment = authorization.Assignment;
        if (assignment.ExecutionScopeRef != proof.ExecutionScopeRef
            || !string.Equals(assignment.TargetRunId, runId, StringComparison.Ordinal))
            throw NotOwned();

        return await WithMaterialLeaseAsync(proof, authorization, async token =>
        {
            var material = await ResolveAssignedMaterialAsync(proof, assignment, token);
            if (material.TenantId != tenantId)
                throw NotOwned();
            var effective = await policies.ReadAsync(assignment.ExecutionScopeRef, token);
            var processor = effective.Processors.Single(value => value.Id == ReferencePolicyEvaluator.References);
            if (!effective.IssuanceEnabled || !processor.Activation.Enabled
                || values.Any(value => !Enum.TryParse<ReferenceOrigin>(value.Origin, out var origin)
                    || !processor.Contexts.TryGetValue(origin, out var decision) || !decision.Enabled))
                throw new RuntimeGovernedOperationException("reference_issuance_disabled", "Reference issuance is disabled for this input.");

            var rootRun = (material as RuntimeRootFlowExecutionMaterial)?.RootFlowRunId ?? material.RunId;
            var bag = new RuntimeReferenceRun(assignment.ExecutionScopeRef, rootRun, assignment.Id,
                material.PrincipalId, assignment.TransientPayloads);
            await AuthorizeSideEffectAsync(proof, token);
            var handles = await registry.RegisterAsync(bag, values, token, effective.Limits);
            await AuthorizeSideEffectAsync(proof, token);
            return handles;
        }, cancellationToken);
    }

    private static RuntimeAssignmentException NotOwned() =>
        new(RuntimeAssignmentErrorCodes.NotOwned, "The reference request does not match the authorized execution.");
}
