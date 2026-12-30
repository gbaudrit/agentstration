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
            var flow = material as RuntimeRootFlowExecutionMaterial;
            var options = material is RuntimeDirectAgentExecutionMaterial direct ? direct.Execution : FlowModelOptions(flow);
            var effective = (await RuntimeModelInputPipeline.ReadEffectivePolicyAsync(policies,
                material.LogicalScopeRef ?? assignment.ExecutionScopeRef, options.ModelInputOverrides, token))!;
            var processor = effective.Processors.Single(value => value.Id == ReferencePolicyEvaluator.References);
            // The private request has origins but no rule provenance. If a rule is excluded,
            // only the governed model pipeline can attest that a value qualifies under the remaining rules.
            if (!effective.IssuanceEnabled || !processor.Activation.Enabled
                || effective.Rules.Any(rule => rule.Activation.Reason == "run_override")
                || values.Any(value => !Enum.TryParse<ReferenceOrigin>(value.Origin, out var origin)
                    || !processor.Contexts.TryGetValue(origin, out var decision) || !decision.Enabled))
                throw new RuntimeGovernedOperationException("reference_issuance_disabled", "Reference issuance is disabled for this input.");

            var bag = RuntimeReferenceRun.Authorized(assignment, material);
            await AuthorizeSideEffectAsync(proof, token);
            var handles = await registry.RegisterAsync(bag, values, token, effective.Limits);
            await AuthorizeSideEffectAsync(proof, token);
            return handles;
        }, cancellationToken);
    }

    private static RuntimeAssignmentException NotOwned() =>
        new(RuntimeAssignmentErrorCodes.NotOwned, "The reference request does not match the authorized execution.");
}
