namespace Agentstration.Knowledge;

/// <summary>Operational bounds for Knowledge discovery, query, and content access.</summary>
public sealed record KnowledgeAccessOptions
{
    public const string SectionName = "Agentstration:KnowledgeAccess";
    public int MaximumDescriptionBytes { get; init; } = 196_608;
    public int MaximumDocumentBytes { get; init; } = 1_048_576;
    public int MaximumReadChunkBytes { get; init; } = 65_536;
    public int MaximumCharacters { get; init; } = 32_768;
    public int MaximumCursorCharacters { get; init; } = 16_384;
    public int MaximumSessions { get; init; } = 256;
    public int MaximumConcurrentPreparations { get; init; } = 32;
    public int DefaultDocumentPageSize { get; init; } = 50;
    public int MaximumRegexMatches { get; init; } = 100;
    public int MaximumRegexContextCharacters { get; init; } = 1_000;
    public int MaximumRegexPatternCharacters { get; init; } = 512;
    public TimeSpan RegexTimeout { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan DocumentCursorLifetime { get; init; } = TimeSpan.FromMinutes(4);
    public TimeSpan PublicationWriteTimeout { get; init; } = TimeSpan.FromMinutes(4);
    public TimeSpan SessionLifetime { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan ClientPreparationWait { get; init; } = TimeSpan.FromMilliseconds(150);
    public TimeSpan ToolPreparationWait { get; init; } = TimeSpan.FromSeconds(60);
    public int PreparationRetryAfterMilliseconds { get; init; } = 500;

    public void Validate()
    {
        if (MaximumDescriptionBytes <= 0 || MaximumDocumentBytes <= 0 || MaximumDocumentBytes >= Array.MaxLength
            || MaximumReadChunkBytes <= 0 || MaximumCharacters <= 0 || MaximumCursorCharacters <= 0
            || MaximumSessions <= 0 || MaximumConcurrentPreparations <= 0 || DefaultDocumentPageSize <= 0
            || MaximumRegexMatches <= 0 || MaximumRegexContextCharacters < 0 || MaximumRegexPatternCharacters <= 0
            || RegexTimeout <= TimeSpan.Zero || RegexTimeout.TotalMilliseconds >= int.MaxValue
            || DocumentCursorLifetime <= TimeSpan.Zero || DocumentCursorLifetime.TotalMilliseconds >= uint.MaxValue
            || PublicationWriteTimeout <= TimeSpan.Zero || PublicationWriteTimeout.TotalMilliseconds >= uint.MaxValue
            || SessionLifetime <= TimeSpan.Zero || SessionLifetime.TotalMilliseconds >= uint.MaxValue
            || ClientPreparationWait <= TimeSpan.Zero || ToolPreparationWait < ClientPreparationWait
            || ToolPreparationWait.TotalMilliseconds >= uint.MaxValue || PreparationRetryAfterMilliseconds <= 0)
            throw new InvalidOperationException($"{SectionName} requires valid size, concurrency, and duration limits.");
    }
}
