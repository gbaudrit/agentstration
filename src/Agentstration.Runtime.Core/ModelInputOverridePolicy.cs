using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public static class ModelInputOverridePolicy
{
    public static bool IsRequired(EffectiveReferenceRule rule) =>
        rule.Activation.Enabled && (rule.Activation.Locked || HasRequiredOrigin(rule.Contexts));

    public static bool IsRequired(EffectiveReferenceProcessor processor, ReferencePolicySnapshot policy) =>
        processor.Activation.Enabled && (processor.Activation.Locked || HasRequiredOrigin(processor.Contexts)
            || processor.Id == ReferencePolicyEvaluator.References && policy.Rules.Any(IsRequired));

    public static ModelInputOverrides Validate(ModelInputOverrides requested, ReferencePolicySnapshot policy)
    {
        var processors = ValidateIds(requested.DisabledProcessors, policy.Processors.Count);
        var rules = ValidateIds(requested.DisabledRules, policy.Rules.Count);
        if (processors.Any(id => !policy.Processors.Any(processor => processor.Id == id && processor.Activation.Enabled))
            || rules.Any(id => !policy.Rules.Any(rule => rule.Rule.Id == id && rule.Activation.Enabled)))
            throw InvalidSelection();
        if (policy.Processors.Any(processor => processors.Contains(processor.Id) && IsRequired(processor, policy))
            || policy.Rules.Any(rule => rules.Contains(rule.Rule.Id) && IsRequired(rule)))
            throw new ModelInputOverrideException("model_input_override_locked", "A mandatory processor or rule cannot be disabled.");
        return new()
        {
            DisabledProcessors = processors.Order(StringComparer.Ordinal).ToArray(),
            DisabledRules = rules.Order(StringComparer.Ordinal).ToArray()
        };
    }

    public static ReferencePolicySnapshot Apply(ReferencePolicySnapshot policy, ModelInputOverrides overrides)
    {
        var processors = overrides.DisabledProcessors.ToHashSet(StringComparer.Ordinal);
        var rules = overrides.DisabledRules.ToHashSet(StringComparer.Ordinal);
        return policy with
        {
            Processors = policy.Processors.Select(processor =>
                processors.Contains(processor.Id) && processor.Activation.Enabled && !IsRequired(processor, policy)
                    ? processor with { Activation = new(false, null, "run_override") } : processor).ToArray(),
            Rules = policy.Rules.Select(rule =>
                rules.Contains(rule.Rule.Id) && rule.Activation.Enabled && !IsRequired(rule)
                    ? rule with { Activation = new(false, null, "run_override") } : rule).ToArray()
        };
    }

    private static bool HasRequiredOrigin(IReadOnlyDictionary<ReferenceOrigin, ReferenceDecision> contexts) =>
        contexts.Values.Any(context => context.Enabled && context.Locked);

    private static HashSet<string> ValidateIds(IReadOnlyList<string>? ids, int max)
    {
        if (ids is null || ids.Count > max || ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 63))
            throw InvalidSelection();
        var result = ids.ToHashSet(StringComparer.Ordinal);
        if (result.Count != ids.Count) throw InvalidSelection();
        return result;
    }

    private static ModelInputOverrideException InvalidSelection() =>
        new("model_input_override_invalid", "The processor or rule selection is invalid or no longer active.");
}
