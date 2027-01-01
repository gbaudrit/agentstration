using System.Text.Json.Serialization;

namespace Agentstration.Runtime.Abstractions;

[JsonConverter(typeof(JsonStringEnumConverter<RetryDelayProgression>))]
public enum RetryDelayProgression
{
    [JsonStringEnumMemberName("fixed")] Fixed,
    [JsonStringEnumMemberName("linear")] Linear,
    [JsonStringEnumMemberName("exponential")] Exponential
}

public sealed record RetryPolicy
{
    public int MaximumRetries { get; init; }
    public TimeSpan InitialDelay { get; init; }
    public RetryDelayProgression Progression { get; init; }
    public TimeSpan? MaximumDelay { get; init; }

    [JsonIgnore]
    public bool IsValid => MaximumRetries >= 0 && InitialDelay >= TimeSpan.Zero
        && Enum.IsDefined(Progression) && (MaximumDelay is null || MaximumDelay >= InitialDelay);

    public TimeSpan DelayForRetry(int retryNumber)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retryNumber, 1);
        if (InitialDelay == TimeSpan.Zero) return TimeSpan.Zero;
        var ticks = Progression switch
        {
            RetryDelayProgression.Linear => InitialDelay.Ticks * (double)retryNumber,
            RetryDelayProgression.Exponential => Math.ScaleB(InitialDelay.Ticks, retryNumber - 1),
            _ => InitialDelay.Ticks
        };
        var limit = (MaximumDelay ?? TimeSpan.MaxValue).Ticks;
        return TimeSpan.FromTicks(ticks >= limit ? limit : (long)ticks);
    }
}

public sealed record ToolRetryDefaults
{
    public const string SectionName = "Agentstration:Runtime:ToolRetries";

    public RetryPolicy? ModelCorrection { get; init; }
    public RetryPolicy? TechnicalRetry { get; init; }
}
