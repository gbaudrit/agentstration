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
    public int DocumentQueryMaximumBytes { get; init; } = 8_192;
    public int DocumentQueryMaximumCursorCharacters { get; init; } = 32_768;
    public int DocumentQueryDefaultPageSize { get; init; } = 50;
    public TimeSpan DocumentQueryCursorLifetime { get; init; } = TimeSpan.FromMinutes(4);
    public int DocumentQueryMaximumInventory { get; init; } = 10_000;
    public int NamedQueryMaximumCursorCharacters { get; init; } = 65_536;
    public int DirectQueryMaximumRecords { get; init; } = 1000;
    public int DirectQueryMaximumPageSize { get; init; } = 100;
    public TimeSpan DirectQueryTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan DirectQueryPollInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    public void Validate()
    {
        if (MaximumValueBytes < 1 || MaximumHttpResponseBytes < 1)
            throw new InvalidOperationException($"{SectionName} byte limits must be positive.");
        if (MaximumPublicationAttempts < 1 || PublicationWriteTimeout <= TimeSpan.Zero
            || PublicationRetryInitialDelay <= TimeSpan.Zero
            || PublicationRetryMaximumDelay < PublicationRetryInitialDelay || PublicationRetryMaximumDelay.TotalMilliseconds >= uint.MaxValue)
            throw new InvalidOperationException($"{SectionName} publication retry bounds are invalid.");
        if (DocumentQueryMaximumBytes < 1 || DocumentQueryMaximumCursorCharacters < 1
            || NamedQueryMaximumCursorCharacters < 1 || DocumentQueryDefaultPageSize < 1 || DocumentQueryMaximumInventory < 1
            || DocumentQueryCursorLifetime <= TimeSpan.Zero || DocumentQueryCursorLifetime.TotalMilliseconds >= uint.MaxValue)
            throw new InvalidOperationException($"{SectionName} document query limits must be positive.");
        if (DirectQueryMaximumRecords < 1 || DirectQueryMaximumPageSize < 1 || DirectQueryMaximumPageSize > DirectQueryMaximumRecords
            || DirectQueryPollInterval <= TimeSpan.Zero || DirectQueryTimeout < DirectQueryPollInterval)
            throw new InvalidOperationException($"{SectionName} direct Query timing bounds are invalid.");
    }
}
