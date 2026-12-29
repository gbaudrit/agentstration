using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Infrastructure.Runtime;

internal sealed class ModelInputOverrideAdmission(
    IRuntimeRunExecutionScope executionScopes, IRuntimeReferencePolicies policies) : IModelInputOverrideAdmission
{
    public async Task<ModelInputOverrides?> AdmitAsync(ModelInputOverrides? requested, ExactExecutionScope execution,
        ResourceScopeRef policyScope, bool delegated, CancellationToken cancellationToken)
    {
        if (requested is null || !requested.HasExclusions) return null;
        if (delegated)
            throw new ModelInputOverrideException("model_input_override_denied", "Delegated principals cannot disable model input processors.");

        var scope = new RuntimeRunScope(execution.TenantId ?? Guid.Empty, execution.WorkspaceId ?? default, execution.PrincipalId)
        {
            LogicalScopeRef = policyScope == execution.ScopeRef ? null : policyScope
        };
        try
        {
            await executionScopes.ValidateAsync(scope, cancellationToken);
            await executionScopes.ValidateProcessorOverrideAsync(scope, cancellationToken);
        }
        catch (RuntimeRunValidationException)
        {
            throw new ModelInputOverrideException("model_input_override_denied", "Changing model input processing requires write access in the execution scope.");
        }
        try
        {
            var policy = await policies.ReadAsync(policyScope, cancellationToken);
            return ModelInputOverridePolicy.Validate(requested, policy);
        }
        catch (ReferencePolicyException)
        {
            throw new ModelInputOverrideException("model_input_override_invalid", "The current processor policy could not be loaded.");
        }
    }
}
