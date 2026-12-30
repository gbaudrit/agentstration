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
            // The batch protocol does not identify a participant or Turn. A Flow must issue
            // through the governed pipeline, where the actual (possibly nested) step is known.
            if (await ResolveAssignedMaterialAsync(proof, assignment, token) is not RuntimeDirectAgentExecutionMaterial direct
                || direct.TenantId != tenantId)
                throw NotOwned();
            var effective = (await RuntimeModelInputPipeline.ReadEffectivePolicyAsync(policies,
                direct.LogicalScopeRef ?? assignment.ExecutionScopeRef, direct.Execution.ModelInputOverrides, token))!;
            var processor = effective.Processors.Single(value => value.Id == ReferencePolicyEvaluator.References);
            // Rule exclusions also require the governed pipeline because the batch declares only origins.
            if (!CanIssueModelReferences(null, direct.Agent) || !effective.IssuanceEnabled || !processor.Activation.Enabled
                || effective.Rules.Any(rule => rule.Activation.Reason == "run_override")
                || values.Any(value => !Enum.TryParse<ReferenceOrigin>(value.Origin, out var origin)
                    || !processor.Contexts.TryGetValue(origin, out var decision) || !decision.Enabled))
                throw new RuntimeGovernedOperationException("reference_issuance_disabled", "Reference issuance is disabled for this input.");

            var bag = RuntimeReferenceRun.Authorized(assignment, direct);
            await AuthorizeSideEffectAsync(proof, token);
            var handles = await registry.RegisterAsync(bag, values, token, effective.Limits);
            await AuthorizeSideEffectAsync(proof, token);
            return handles;
        }, cancellationToken);
    }

    private static RuntimeAssignmentException NotOwned() =>
        new(RuntimeAssignmentErrorCodes.NotOwned, "The reference request does not match the authorized execution.");
}
