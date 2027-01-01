using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

[JsonConverter(typeof(JsonStringEnumConverter<ReferenceOrigin>))]
public enum ReferenceOrigin { ToolResults, Knowledge, ContextProviders, FlowInputs, UserMessages, History }

[JsonConverter(typeof(JsonStringEnumConverter<ReferencePresentation>))]
public enum ReferencePresentation { Auto, Reference, Value }

public sealed record ReferenceRuleDefinition(string Id, string DisplayName, string Pattern,
    int Priority = 100, bool Retired = false);

public sealed record ReferenceRulePolicy(string RuleId, bool? Enabled = null,
    IReadOnlyDictionary<ReferenceOrigin, bool>? Contexts = null);

public sealed record ReferenceProcessorPolicy(string Id, bool? Enabled = null, int? Order = null,
    IReadOnlyDictionary<ReferenceOrigin, bool>? Contexts = null);

/// <summary>Local intent only. Absence of a decision permits overrides by descendants.</summary>
public sealed record ReferencePolicyLayer
{
    public bool IssuanceEnabled { get; init; } = true;
    public bool BuiltinsDefaultEnabled { get; init; } = true;
    public bool? BuiltinsEnabled { get; init; }
    public IReadOnlyDictionary<ReferenceProcessingLimit, int> LimitOverrides { get; init; } = ImmutableDictionary<ReferenceProcessingLimit, int>.Empty;
    public IReadOnlyList<ReferenceRuleDefinition> Rules { get; init; } = [];
    public IReadOnlyList<ReferenceRulePolicy> Policies { get; init; } = [];
    public IReadOnlyList<ReferenceProcessorPolicy> Processors { get; init; } = [];
}

public sealed record ReferenceDecision(bool Enabled, ResourceScopeRef? Owner, string Reason)
{
    public bool Locked => Owner.HasValue;
}

public sealed record EffectiveReferenceRule(ReferenceRuleDefinition Rule, ResourceScopeRef Owner,
    ReferenceDecision Activation, IReadOnlyDictionary<ReferenceOrigin, ReferenceDecision> Contexts);

public sealed record EffectiveReferenceProcessor(string Id, int Order, ReferenceDecision Activation,
    IReadOnlyDictionary<ReferenceOrigin, ReferenceDecision> Contexts, ResourceScopeRef? OrderOwner);

public sealed record ReferencePolicySnapshot(ResourceScopeRef Scope, string Revision, ReferencePolicyLayer Local,
    bool IssuanceEnabled, IReadOnlyList<EffectiveReferenceRule> Rules, IReadOnlyList<EffectiveReferenceProcessor> Processors)
{
    public ReferenceProcessingLimits Limits { get; init; } = new();
    public ReferenceProcessingLimits DeploymentLimits { get; init; } = new();
    public ReferenceProcessingLimits MaximumLimits { get; init; } = new ReferenceProcessingOptions().MaximumLimits;

    // Private to trusted in-process callers preparing multi-document changes.
    [JsonIgnore] public IReadOnlySet<string> DescendantIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    [JsonIgnore] public IReadOnlyList<ScopedReferencePolicy> Ancestors { get; init; } = [];
}

public sealed record ScopedReferencePolicy(ResourceScopeRef Scope, ReferencePolicyLayer Layer);

public sealed class ReferencePolicyException(string code, string? ruleId = null, ResourceScopeRef? scope = null) : Exception(code)
{
    public string Code { get; } = code;
    public string? RuleId { get; } = ruleId;
    public ResourceScopeRef? Scope { get; } = scope;
}

/// <summary>Internal server use cases. Management and Bootstrap authorize the exact target before using this port.</summary>
public interface IRuntimeReferencePolicies
{
    Task<ReferencePolicySnapshot> ReadAsync(ResourceScopeRef scope, CancellationToken ct);
    ReferencePolicySnapshot Validate(ReferencePolicySnapshot current, ReferencePolicyLayer replacement);
    Task<ReferencePolicySnapshot> WriteAsync(ResourceScopeRef scope, string revision, ReferencePolicyLayer replacement,
        CancellationToken ct);
}
