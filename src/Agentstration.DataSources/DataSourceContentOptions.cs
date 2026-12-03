namespace Agentstration.DataSources;

/// <summary>Bounds acquisition content and publication retries.</summary>
public sealed record DataSourceContentOptions
{
    public const string SectionName = "Agentstration:DataSourceContent";
    public const int DefaultMaximumValueBytes = 10 * 1024 * 1024;
    public int MaximumValueBytes { get; init; } = DefaultMaximumValueBytes;
    public int MaximumHttpResponseBytes { get; init; } = 10 * 1024 * 1024;
    public int MaximumPublicationAttempts { get; init; } = 6;
    public TimeSpan PublicationWriteTimeout { get; init; } = TimeSpan.FromMinutes(4);
    public TimeSpan PublicationRetryInitialDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan PublicationRetryMaximumDelay { get; init; } = TimeSpan.FromSeconds(20);

    public void Validate()
    {
        if (MaximumValueBytes < 1 || MaximumHttpResponseBytes < 1)
            throw new InvalidOperationException($"{SectionName} byte limits must be positive.");
        if (MaximumPublicationAttempts < 1 || PublicationWriteTimeout <= TimeSpan.Zero
            || PublicationRetryInitialDelay <= TimeSpan.Zero
            || PublicationRetryMaximumDelay < PublicationRetryInitialDelay || PublicationRetryMaximumDelay.TotalMilliseconds >= uint.MaxValue)
            throw new InvalidOperationException($"{SectionName} publication retry bounds are invalid.");
    }
}
