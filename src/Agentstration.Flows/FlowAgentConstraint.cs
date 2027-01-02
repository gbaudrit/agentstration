using System.Text.Json.Serialization;

namespace Agentstration.Flows;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(FlowToolCallsConstraint), "toolCalls")]
[JsonDerivedType(typeof(FlowOutputContractConstraint), "outputContract")]
public abstract record FlowAgentConstraint
{
    public required string Id { get; init; }
    [JsonPropertyOrder(2)] public int Retries { get; init; }

    internal virtual bool IsValid() =>
        !string.IsNullOrWhiteSpace(Id) && Id.Length <= 128 && !Id.Any(char.IsControl)
        && Retries is >= 0 and <= 10;
}

[JsonConverter(typeof(JsonStringEnumConverter<FlowToolCallOperator>))]
public enum FlowToolCallOperator
{
    [JsonStringEnumMemberName("exactly")] Exactly,
    [JsonStringEnumMemberName("atLeast")] AtLeast,
    [JsonStringEnumMemberName("atMost")] AtMost
}

[JsonConverter(typeof(JsonStringEnumConverter<FlowToolCallCountMode>))]
public enum FlowToolCallCountMode
{
    [JsonStringEnumMemberName("dispatched")] Dispatched,
    [JsonStringEnumMemberName("successful")] Successful
}

public sealed record FlowToolCallsConstraint : FlowAgentConstraint
{
    public required string Tool { get; init; }
    public required FlowToolCallOperator Operator { get; init; }
    public required FlowToolCallCountMode CountMode { get; init; }
    public required int Count { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? ToolUid { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? ToolGeneration { get; init; }

    // Keep the published toolCalls property order (id, correction, retries) for definition hashes.
    [JsonPropertyOrder(1)] public string? Correction { get; init; }

    internal override bool IsValid() => base.IsValid() && !string.IsNullOrWhiteSpace(Tool)
        && Correction is null or { Length: > 0 and <= 2000 }
        && Tool.Length <= 512 && !Tool.Any(char.IsControl)
        && Enum.IsDefined(Operator) && Enum.IsDefined(CountMode) && Count is >= 0 and <= 128;

    public FlowAgentConstraintTool? ResolveExposure(IReadOnlyList<FlowAgentConstraintTool> eligible)
    {
        FlowAgentConstraintTool? selected = null;
        foreach (var tool in eligible)
        {
            if ((tool.Id != Tool && tool.Label != Tool)
                || (ToolUid.HasValue && ToolUid != tool.Uid)
                || (ToolGeneration.HasValue && ToolGeneration != tool.Generation)) continue;
            if (selected is not null) return null;
            selected = tool;
        }
        return selected;
    }

    [JsonIgnore] public bool HasMaximum => Operator is FlowToolCallOperator.Exactly or FlowToolCallOperator.AtMost;
    [JsonIgnore] public bool HasMinimum => Operator is FlowToolCallOperator.Exactly or FlowToolCallOperator.AtLeast;
}

public sealed record FlowOutputContractConstraint : FlowAgentConstraint
{
    public FlowOutputContractConstraint() => Retries = 4;
}

public sealed record FlowAgentConstraintTool(string Id, string Label, Guid Uid, long Generation);
public sealed record FlowAgentConstraintChoicesRequest(FlowResourceReference Agent, Agentstration.Resources.ResourceNamespace Namespace);

public static class FlowAgentConstraints
{
    public static bool HasAgentConstraints(this FlowGraphDefinition? graph) =>
        graph?.Steps.OfType<AgentFlowStepDefinition>().Any(step => step.Constraints is { Count: > 0 }) == true;

    public static bool HasOutputContractConstraint(this FlowGraphDefinition? graph) => graph?.Steps.OfType<AgentFlowStepDefinition>()
        .Any(step => step.Constraints?.Any(rule => rule is FlowOutputContractConstraint) == true) == true;

    public static bool AreValid(this AgentFlowStepDefinition step) =>
        step.Constraints is null || step.Constraints is { Count: <= 16 }
        && step.Constraints.All(rule => rule is (FlowToolCallsConstraint or FlowOutputContractConstraint) && rule.IsValid())
        && step.Constraints.Count(rule => rule is FlowOutputContractConstraint) <= 1
        && step.Constraints.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() == step.Constraints.Count;
}
