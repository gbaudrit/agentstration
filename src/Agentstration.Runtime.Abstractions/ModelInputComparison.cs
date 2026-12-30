namespace Agentstration.Runtime.Abstractions;

/// <summary>One observed replacement at a JSON pointer or text position. Repeated matches stay separate.</summary>
public sealed record ModelInputChange(string Path, string RuleId, string Alias);

public sealed record ModelInputComparisonPart(
    int MessageIndex, int ContentIndex, string Role, string? ToolCallId,
    string Before, string Sent, IReadOnlyList<ModelInputChange> Changes, bool ChangedAfterReplacement = false)
{
    // Stored with the capture and removed by the audit reader before returning it.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ModelInputQueryReceipt? QueryReceipt { get; init; }
}

public sealed record ModelInputQueryReceipt(string RunId, string Location);

public enum ModelInputCaptureLimitKind { ObservationLength, ObservedPartCount, ComparisonLength }

/// <summary>An enforced capture-time bound. Only the configured threshold is reported.</summary>
public sealed record ModelInputCaptureLimit(ModelInputCaptureLimitKind Kind, int Maximum);

/// <summary>Authorized, bounded evidence for one physical call. Never include this in Run events.</summary>
public sealed record ModelInputComparison(
    Guid ModelCallId, Guid? TurnAttemptId, bool ReplacementEnabled, string PolicyRevision,
    bool Partial, bool Truncated, bool Interrupted, IReadOnlyList<ModelInputComparisonPart> Parts)
{
    public IReadOnlyList<ModelInputCaptureLimit> CaptureLimits { get; init; } = [];
}
