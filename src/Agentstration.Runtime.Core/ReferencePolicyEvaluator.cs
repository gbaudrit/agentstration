using System.Text.RegularExpressions;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed record ReferenceProcessorDefinition(string Id, int Order, IReadOnlyList<ReferenceOrigin> Origins);

/// <summary>One evaluator for runtime, management and staged Bootstrap changes. First explicit owner wins.</summary>
public sealed partial class ReferencePolicyEvaluator
{
    public const string References = "references";
    private static readonly ReferenceOrigin[] Origins = Enum.GetValues<ReferenceOrigin>();
    public static IReadOnlyList<ReferenceRuleDefinition> Builtins { get; } =
    [
        new("builtin.url", "HTTP(S) URL", @"(?i)\bhttps?://[^\s<>""'\[\]\x00-\x1f]+", 10),
        new("builtin.uuid", "UUID / GUID", @"(?i)\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", 20)
    ];
    private readonly ReferenceProcessorDefinition[] installed;
    private readonly ReferenceProcessingLimits deploymentLimits;
    private readonly ReferenceProcessingLimits maximumLimits;

    public ReferencePolicyEvaluator(IEnumerable<ReferenceProcessorDefinition>? contributions = null, ReferenceProcessingOptions? options = null)
    {
        var settings = options ?? new();
        deploymentLimits = settings.Limits;
        maximumLimits = settings.MaximumLimits;
        installed = [new(References, 100, Origins), .. contributions ?? []];
        if (installed.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != installed.Length ||
            installed.Any(p => !IdPattern().IsMatch(p.Id) || p.Origins.Count == 0 ||
                p.Origins.Any(o => !Enum.IsDefined(o)) || p.Origins.Distinct().Count() != p.Origins.Count))
            throw new ReferencePolicyException("invalid_processor");
    }

    [GeneratedRegex(@"^[a-z][a-z0-9.-]{0,62}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex IdPattern();

    public ReferencePolicySnapshot Resolve(ResourceScopeRef scope, string revision, ReferencePolicyLayer local,
        IReadOnlyList<ScopedReferencePolicy> ancestors)
        => ResolveCore(scope, revision, local, ancestors, null);

    public ReferencePolicySnapshot Validate(ReferencePolicySnapshot current, ReferencePolicyLayer replacement)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(replacement);
        var next = ResolveCore(current.Scope, current.Revision, replacement, current.Ancestors, current.Local);
        if (replacement.Rules.Any(r => current.DescendantIds.Contains(r.Id)))
            throw new ReferencePolicyException("duplicate_id");
        return next with { DescendantIds = current.DescendantIds };
    }

    private ReferencePolicySnapshot ResolveCore(ResourceScopeRef scope, string revision, ReferencePolicyLayer local,
        IReadOnlyList<ScopedReferencePolicy> ancestors, ReferencePolicyLayer? before)
    {
        ScopedReferencePolicy[] chain = [.. ancestors, new(scope, local)];
        if (chain[0].Scope != ResourceScopeRef.Instance ||
            chain.Any(c => c.Layer == null) || chain.Select(c => c.Scope.Kind).Distinct().Count() != chain.Length)
            throw new ReferencePolicyException("scope_unavailable");

        var root = chain[0].Layer;
        if (root.LimitOverrides == null || root.LimitOverrides.Any(pair =>
                !ReferenceProcessingLimits.IsValid(pair.Key, pair.Value) ||
                (scope == ResourceScopeRef.Instance && before is not null && pair.Value > maximumLimits.Get(pair.Key)
                    && before.LimitOverrides.GetValueOrDefault(pair.Key) != pair.Value)))
            throw new ReferencePolicyException("invalid_limits");
        // Lowering a host ceiling must take effect even if an Instance already saved a higher override.
        var effectiveLimits = root.LimitOverrides.ToDictionary(pair => pair.Key,
            pair => Math.Min(pair.Value, maximumLimits.Get(pair.Key)));
        var limits = deploymentLimits.Apply(effectiveLimits);

        var catalog = Builtins.ToDictionary(r => r.Id, r => (Rule: r, Owner: ResourceScopeRef.Instance), StringComparer.Ordinal);
        foreach (var level in chain)
        {
            var layer = level.Layer;
            if (level.Scope != ResourceScopeRef.Instance &&
                (!layer.IssuanceEnabled || !layer.BuiltinsDefaultEnabled || layer.BuiltinsEnabled.HasValue ||
                    layer.LimitOverrides is not { Count: 0 }))
                throw new ReferencePolicyException("instance_only");
            if (layer.Rules == null || layer.Rules.Count > 64 || layer.Policies == null || layer.Policies.Count > 200 ||
                layer.Processors == null || layer.Processors.Count > installed.Length)
                throw new ReferencePolicyException("catalog_limit");

            foreach (var r in layer.Rules)
            {
                if (r == null || string.IsNullOrEmpty(r.Id) || !IdPattern().IsMatch(r.Id) ||
                    r.Id.StartsWith("builtin.", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(r.DisplayName) ||
                    r.DisplayName.Length > 120 || r.Priority is < 0 or > 10000)
                    throw new ReferencePolicyException("invalid_definition");
                if (!catalog.TryAdd(r.Id, (r, level.Scope)))
                    throw new ReferencePolicyException("duplicate_id", r.Id);
                _ = ReferenceMatcher.Detector(r, limits.RegexTimeoutMilliseconds);
            }
            var decisions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in layer.Policies)
            {
                if (p == null || string.IsNullOrEmpty(p.RuleId) || !catalog.ContainsKey(p.RuleId) ||
                    !decisions.Add(p.RuleId) || p.Contexts?.Keys.Any(k => !Enum.IsDefined(k)) == true)
                    throw new ReferencePolicyException("invalid_rule_target");
            }
            decisions.Clear();
            foreach (var p in layer.Processors)
            {
                if (p == null || installed.SingleOrDefault(x => x.Id == p.Id) is not { } definition ||
                    !decisions.Add(p.Id) || p.Order is < 0 or > 10000 ||
                    p.Contexts?.Keys.Any(k => !definition.Origins.Contains(k)) == true)
                    throw new ReferencePolicyException("invalid_processor");
            }
        }
        if (before != null)
            foreach (var old in before.Rules)
            {
                if (local.Rules.SingleOrDefault(r => r.Id == old.Id) is not { } next || old.Retired && next != old)
                    throw new ReferencePolicyException("immutable_id", old.Id);
            }

        // Preserve the original descendant settings when a new ancestor requirement takes precedence.
        var parent = ancestors.Count == 0 ? null : ResolveCore(ancestors[^1].Scope, revision,
            ancestors[^1].Layer, ancestors.SkipLast(1).ToArray(), null);
        var processors = installed.Select(p =>
        {
            var entries = chain.Select(c => (c.Scope, Policy: c.Layer.Processors.SingleOrDefault(a => a.Id == p.Id))).ToArray();
            var old = before?.Processors.SingleOrDefault(a => a.Id == p.Id);
            if (p.Id == References && parent != null && entries[^1].Policy is { } current)
            {
                var imposed = parent.Rules.Where(r => r.Activation.Enabled &&
                    (r.Activation.Locked || r.Contexts.Values.Any(c => c.Enabled && c.Locked))).ToArray();
                var allowed = current.Contexts?.ToDictionary();
                foreach (var mandatory in imposed)
                {
                    if (current.Enabled == false)
                    {
                        if (before != null && old?.Enabled != false)
                            throw new ReferencePolicyException("required_context", mandatory.Rule.Id, mandatory.Activation.Owner);
                        current = current with { Enabled = null };
                    }
                    foreach (var (origin, choice) in mandatory.Contexts)
                    {
                        if (choice is not { Enabled: true, Locked: true } ||
                            allowed?.TryGetValue(origin, out var included) != true || included) continue;
                        if (before != null && (old?.Contexts?.TryGetValue(origin, out var prior) != true || prior))
                            throw new ReferencePolicyException("required_context", mandatory.Rule.Id, choice.Owner);
                        allowed.Remove(origin);
                    }
                }
                entries[^1] = (scope, current with { Contexts = allowed });
            }
            if (parent?.Processors.Single(item => item.Id == p.Id) is { } inherited)
            {
                // Inherit only the decisions that survived evaluation at the parent scope.
                for (var index = 0; index < entries.Length - 1; index++)
                {
                    var (owner, saved) = entries[index];
                    if (saved is null) continue;
                    entries[index] = (owner, saved with
                    {
                        Enabled = inherited.Activation.Owner == owner ? inherited.Activation.Enabled : null,
                        Contexts = inherited.Contexts.Where(pair => pair.Value.Owner == owner)
                            .ToDictionary(pair => pair.Key, pair => pair.Value.Enabled)
                    });
                }
            }
            var order = entries.FirstOrDefault(e => e.Policy?.Order != null);
            if (before != null && order.Policy != null && order.Scope != scope && entries[^1].Policy?.Order is { } v && v != old?.Order)
                throw new ReferencePolicyException("locked_order", p.Id, order.Scope);
            var decision = Evaluate(p.Id, p.Origins, entries.Select(e => new Choice(e.Scope, e.Policy?.Enabled, e.Policy?.Contexts)).ToArray(),
                new(scope, old?.Enabled, old?.Contexts), before != null, new(true, null, "default_on"), null);
            return new EffectiveReferenceProcessor(p.Id, order.Policy?.Order ?? p.Order, decision.Activation,
                decision.Contexts, order.Policy == null ? null : order.Scope);
        }).OrderBy(p => p.Order).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();

        var processor = processors.Single(p => p.Id == References);
        var rules = new List<EffectiveReferenceRule>();
        foreach (var (rule, owner) in catalog.Values.OrderBy(r => r.Rule.Priority).ThenBy(r => r.Rule.Id, StringComparer.Ordinal))
        {
            var builtin = rule.Id.StartsWith("builtin.", StringComparison.Ordinal);
            var enabled = !builtin || root.BuiltinsDefaultEnabled;
            var initial = rule.Retired ? new ReferenceDecision(false, owner, "retired") :
                builtin && root.BuiltinsEnabled is { } group
                    ? new(group, ResourceScopeRef.Instance, "group")
                    : new(enabled, null, enabled ? "default_on" : "default_off");
            var entries = chain.Select(c =>
            {
                var policy = c.Layer.Policies.SingleOrDefault(a => a.RuleId == rule.Id);
                return new Choice(c.Scope, policy?.Enabled, policy?.Contexts);
            }).ToArray();
            var old = before?.Policies.SingleOrDefault(a => a.RuleId == rule.Id);
            if (before != null && !rule.Retired && entries[^1].Enabled == true &&
                processor.Activation is { Enabled: false, Owner: { } disabled } && disabled != scope && old?.Enabled != true)
                throw new ReferencePolicyException("locked_policy", rule.Id, disabled);
            var (activation, contexts) = Evaluate(rule.Id, Origins, entries, new(scope, old?.Enabled, old?.Contexts),
                before != null, initial, processor);
            rules.Add(new(rule, owner, activation, contexts));
        }

        return new(scope, revision, local, root.IssuanceEnabled, rules, processors)
        {
            Ancestors = ancestors,
            Limits = limits,
            DeploymentLimits = deploymentLimits,
            MaximumLimits = maximumLimits
        };
    }

    private sealed record Choice(ResourceScopeRef Scope, bool? Enabled, IReadOnlyDictionary<ReferenceOrigin, bool>? Contexts)
    {
        public bool? At(ReferenceOrigin origin) => Contexts?.TryGetValue(origin, out var value) == true ? value : null;
    }

    private static (ReferenceDecision Activation, Dictionary<ReferenceOrigin, ReferenceDecision> Contexts) Evaluate(
        string id, IReadOnlyList<ReferenceOrigin> origins, Choice[] entries, Choice old, bool validate,
        ReferenceDecision initial, EffectiveReferenceProcessor? processor)
    {
        var activation = initial;
        var contexts = origins.ToDictionary(o => o, _ => new ReferenceDecision(true, null, "all_origins"));
        foreach (var entry in entries)
        {
            var checking = validate && entry.Scope == old.Scope;
            void Conflict(bool changed, ResourceScopeRef? owner)
            {
                if (checking && changed) throw new ReferencePolicyException("locked_policy", id, owner);
            }

            // Evaluate ancestors first. A later ancestor lock can temporarily suppress an existing local choice.
            if (processor != null && processor.Activation is { Enabled: false, Owner: { } disabledAt } && disabledAt == entry.Scope)
            {
                if (contexts.Values.Any(c => c is { Enabled: true, Locked: true }))
                {
                    if (checking) throw new ReferencePolicyException("required_context", id, disabledAt);
                }
            }
            if (entry.Enabled is { } enabled)
            {
                var required = contexts.Values.FirstOrDefault(c => c is { Locked: true, Enabled: true });
                if (activation.Locked)
                    Conflict(entry.Enabled != old.Enabled && activation.Enabled != enabled, activation.Owner);
                else if (!enabled && required != null)
                    Conflict(entry.Enabled != old.Enabled, required.Owner);
                else activation = new(enabled, entry.Scope, enabled ? "enabled" : "disabled");
            }
            foreach (var origin in origins)
            {
                if (entry.At(origin) is not { } value) continue;
                var changed = entry.At(origin) != old.At(origin);
                var context = contexts[origin];
                if (context.Locked) Conflict(changed && context.Enabled != value, context.Owner);
                else if (value && !activation.Enabled && activation.Locked)
                    Conflict(changed || entry.Enabled != old.Enabled, activation.Owner);
                else if (value && processor is not null &&
                    (!processor.Activation.Enabled || !processor.Contexts[origin].Enabled))
                {
                    var blocker = !processor.Activation.Enabled ? processor.Activation.Owner : processor.Contexts[origin].Owner;
                    if (checking) throw new ReferencePolicyException("required_context", id, blocker);
                }
                else
                {
                    contexts[origin] = new(value, entry.Scope, value ? "required" : "excluded");
                    if (value && !activation.Enabled) activation = new(true, entry.Scope, "required");
                }
            }
            if (activation is { Enabled: true, Locked: true } && contexts.Values.All(c => !c.Enabled))
            {
                if (checking) throw new ReferencePolicyException("required_context", id, activation.Owner);
                foreach (var origin in origins.Where(origin => contexts[origin].Owner == entry.Scope))
                    contexts[origin] = new(true, null, "all_origins");
            }
        }
        return (activation, contexts);
    }
}
