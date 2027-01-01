using Agentstration.Resources;

namespace Agentstration.Runtime.Abstractions;

public sealed record ReferencePolicyChange(ResourceScopeRef Scope, string Revision, ReferencePolicyLayer Local);

public sealed record ReferenceSimulationRequest(ResourceScopeRef Scope, string Input, ReferenceOrigin Origin,
    bool Json = false, string? RuleId = null, ReferenceRuleDefinition? Draft = null,
    ReferencePresentation Field = ReferencePresentation.Auto, ReferencePresentation Binding = ReferencePresentation.Auto,
    string? Format = null)
{
    public IReadOnlyList<string>? SelectedRuleIds { get; init; }
}

public sealed record SimulatedReference(string Path, int Start, int Length, string RuleId, string Handle);
public sealed record ReferenceExplanation(string RuleId, string Reason);
public sealed record ReferenceSimulationResult(string Revision, string Output, bool Isolated, bool IssuanceEnabled,
    IReadOnlyList<SimulatedReference> Matches, IReadOnlyList<ReferenceExplanation> Explanations);
