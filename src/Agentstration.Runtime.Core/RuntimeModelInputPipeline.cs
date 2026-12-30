using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed record RuntimeModelInput(
    IReadOnlyList<RuntimeGovernedModelMessage> Messages,
    IReadOnlyList<string> PreparedContext);

public sealed partial record RuntimeModelInputContext(
    ResourceScopeRef Scope,
    Guid PrincipalId,
    string RunId,
    string RootRunId,
    Guid TurnId,
    Guid TurnAttemptId,
    Guid? StepExecutionId,
    RuntimeExecutionAgentMaterial Agent,
    bool TransientPayloads)
{
    public ReferencePolicySnapshot? Policy { get; init; }
    public ModelInputOverrides? Overrides { get; init; }
}

public interface IRuntimeModelInputProcessor
{
    string Id { get; }
    int Order { get; }

    // Keep source records intact and preserve order, roles, Tool call IDs and protocol fields.
    ValueTask<RuntimeModelInput> ProcessAsync(RuntimeModelInput input, RuntimeModelInputContext context,
        CancellationToken cancellationToken);
}

public sealed class RuntimeModelInputPipeline
{
    private readonly IRuntimeModelInputProcessor[] processors;

    private readonly IRuntimeReferencePolicies? policies;

    public RuntimeModelInputPipeline(IEnumerable<IRuntimeModelInputProcessor> processors, IRuntimeReferencePolicies? policies = null)
    {
        this.policies = policies;
        this.processors = processors.OrderBy(processor => processor.Order)
            .ThenBy(processor => processor.Id, StringComparer.Ordinal).ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var processor in this.processors)
        {
            if (string.IsNullOrWhiteSpace(processor.Id) || !ids.Add(processor.Id))
                throw new InvalidOperationException("Model input processors require unique non-empty identifiers.");
        }
    }

    public async ValueTask<RuntimeModelInput> ProcessAsync(RuntimeModelInput input, RuntimeModelInputContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var policy = await ReadEffectivePolicyAsync(policies, context.Scope, context.Overrides, cancellationToken)
            ?? context.Policy;
        var order = policy?.Processors.ToDictionary(p => p.Id, StringComparer.Ordinal);
        if (policy != null) context = context with { Policy = policy };
        foreach (var processor in processors.OrderBy(p => order?.GetValueOrDefault(p.Id)?.Order ?? p.Order)
            .ThenBy(p => p.Id, StringComparer.Ordinal))
        {
            // The references processor still masks protected excerpts while issuance is disabled.
            if (order?.GetValueOrDefault(processor.Id) is { Activation.Enabled: false }
                && processor is not RuntimeReferenceInputProcessor) continue;
            input = await processor.ProcessAsync(input, context, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return input;
    }

    internal static async Task<ReferencePolicySnapshot?> ReadEffectivePolicyAsync(IRuntimeReferencePolicies? policies,
        ResourceScopeRef scope, ModelInputOverrides? overrides, CancellationToken cancellationToken)
    {
        var policy = policies is null ? null : await policies.ReadAsync(scope, cancellationToken);
        if (overrides is not { HasExclusions: true }) return policy;
        if (policy is null)
            throw new RuntimeGovernedOperationException("model_input_override_invalid", "The current processor policy is unavailable.");
        return ModelInputOverridePolicy.Apply(policy, overrides);
    }
}
