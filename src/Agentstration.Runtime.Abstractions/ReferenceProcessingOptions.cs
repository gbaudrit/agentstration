using System.Text.Json.Serialization;

namespace Agentstration.Runtime.Abstractions;

[JsonConverter(typeof(JsonStringEnumConverter<ReferenceProcessingLimit>))]
public enum ReferenceProcessingLimit
{
    MaximumInputLength,
    MaximumMatches,
    MaximumEntriesPerRun,
    MaximumValueBytes,
    MaximumStoredValueBytesPerRun,
    MaximumSimulationLeaves,
    RegexTimeoutMilliseconds,
    MatchTimeoutMilliseconds,
    SimulationTimeoutMilliseconds
}

/// <summary>Limits applied to new substitutions and simulations.</summary>
public sealed record ReferenceProcessingLimits
{
    public int MaximumInputLength { get; init; } = 512 * 1024;
    public int MaximumMatches { get; init; } = 512;
    public int MaximumEntriesPerRun { get; init; } = 1024;
    public int MaximumValueBytes { get; init; } = 8192;
    public int MaximumStoredValueBytesPerRun { get; init; } = 2 * 1024 * 1024;
    public int MaximumSimulationLeaves { get; init; } = 2048;
    public int RegexTimeoutMilliseconds { get; init; } = 100;
    public int MatchTimeoutMilliseconds { get; init; } = 1000;
    public int SimulationTimeoutMilliseconds { get; init; } = 2000;

    public int Get(ReferenceProcessingLimit key) => key switch
    {
        ReferenceProcessingLimit.MaximumInputLength => MaximumInputLength,
        ReferenceProcessingLimit.MaximumMatches => MaximumMatches,
        ReferenceProcessingLimit.MaximumEntriesPerRun => MaximumEntriesPerRun,
        ReferenceProcessingLimit.MaximumValueBytes => MaximumValueBytes,
        ReferenceProcessingLimit.MaximumStoredValueBytesPerRun => MaximumStoredValueBytesPerRun,
        ReferenceProcessingLimit.MaximumSimulationLeaves => MaximumSimulationLeaves,
        ReferenceProcessingLimit.RegexTimeoutMilliseconds => RegexTimeoutMilliseconds,
        ReferenceProcessingLimit.MatchTimeoutMilliseconds => MatchTimeoutMilliseconds,
        ReferenceProcessingLimit.SimulationTimeoutMilliseconds => SimulationTimeoutMilliseconds,
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    public ReferenceProcessingLimits Apply(IReadOnlyDictionary<ReferenceProcessingLimit, int> overrides) => this with
    {
        MaximumInputLength = overrides.GetValueOrDefault(ReferenceProcessingLimit.MaximumInputLength, MaximumInputLength),
        MaximumMatches = overrides.GetValueOrDefault(ReferenceProcessingLimit.MaximumMatches, MaximumMatches),
        MaximumEntriesPerRun = overrides.GetValueOrDefault(ReferenceProcessingLimit.MaximumEntriesPerRun, MaximumEntriesPerRun),
        MaximumValueBytes = overrides.GetValueOrDefault(ReferenceProcessingLimit.MaximumValueBytes, MaximumValueBytes),
        MaximumStoredValueBytesPerRun = overrides.GetValueOrDefault(ReferenceProcessingLimit.MaximumStoredValueBytesPerRun, MaximumStoredValueBytesPerRun),
        MaximumSimulationLeaves = overrides.GetValueOrDefault(ReferenceProcessingLimit.MaximumSimulationLeaves, MaximumSimulationLeaves),
        RegexTimeoutMilliseconds = overrides.GetValueOrDefault(ReferenceProcessingLimit.RegexTimeoutMilliseconds, RegexTimeoutMilliseconds),
        MatchTimeoutMilliseconds = overrides.GetValueOrDefault(ReferenceProcessingLimit.MatchTimeoutMilliseconds, MatchTimeoutMilliseconds),
        SimulationTimeoutMilliseconds = overrides.GetValueOrDefault(ReferenceProcessingLimit.SimulationTimeoutMilliseconds, SimulationTimeoutMilliseconds),
    };

    public static bool IsValid(ReferenceProcessingLimit key, int value) =>
        Enum.IsDefined(key) && value > 0 && value < int.MaxValue;
}

/// <summary>Deployment defaults. Registry-wide memory and expiry are host settings.</summary>
public sealed record ReferenceProcessingOptions
{
    public const string SectionName = "Agentstration:RuntimeProcessors:References";
    public ReferenceProcessingLimits Limits { get; init; } = new();
    public ReferenceProcessingLimits MaximumLimits { get; init; } = new()
    {
        MaximumInputLength = 4 * 1024 * 1024,
        MaximumMatches = 4096,
        MaximumEntriesPerRun = 8192,
        MaximumValueBytes = 256 * 1024,
        MaximumStoredValueBytesPerRun = 16 * 1024 * 1024,
        MaximumSimulationLeaves = 8192,
        RegexTimeoutMilliseconds = 500,
        MatchTimeoutMilliseconds = 5000,
        SimulationTimeoutMilliseconds = 10000
    };
    public int MaximumTransientRuns { get; init; } = 256;
    public long MaximumTransientBytes { get; init; } = 64 * 1024 * 1024;
    public TimeSpan DurableLifetime { get; init; } = TimeSpan.FromDays(2);
    public TimeSpan TransientLifetime { get; init; } = TimeSpan.FromMinutes(15);

    public void Validate()
    {
        if (Limits is null || MaximumLimits is null ||
            Enum.GetValues<ReferenceProcessingLimit>().Any(key =>
                !ReferenceProcessingLimits.IsValid(key, MaximumLimits.Get(key)) ||
                !ReferenceProcessingLimits.IsValid(key, Limits.Get(key)) || Limits.Get(key) > MaximumLimits.Get(key)) ||
            MaximumTransientRuns <= 0 || MaximumTransientBytes <= 0 ||
            DurableLifetime <= TimeSpan.Zero || TransientLifetime <= TimeSpan.Zero ||
            DurableLifetime > DateTimeOffset.UtcNow - DateTimeOffset.MinValue ||
            TransientLifetime > DateTimeOffset.MaxValue - DateTimeOffset.UtcNow)
            throw new InvalidOperationException($"Invalid settings in {SectionName}.");
    }
}
