using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

internal static class RuntimeToolCapturePolicy
{
    internal static (bool? PersistArguments, bool? PersistResponse, bool HasSecretInputs) Resolve(
        RuntimeExecutionMaterial material, bool transientPayloads)
    {
        var (persistArguments, persistResponse, hasSecretInputs) = material switch
        {
            RuntimeDirectAgentExecutionMaterial direct =>
                (direct.Execution.PersistToolArguments, direct.Execution.PersistToolResponses, false),
            RuntimeRootFlowExecutionMaterial flow =>
                (flow.PersistToolArguments, flow.PersistToolResponses, flow.HasSecretInputs),
            _ => ((bool?)null, (bool?)null, false)
        };
        return transientPayloads || hasSecretInputs || material is RuntimeRootFlowExecutionMaterial { HasProtectedPayloads: true }
            ? (false, false, hasSecretInputs)
            : (persistArguments, persistResponse, hasSecretInputs);
    }
}
