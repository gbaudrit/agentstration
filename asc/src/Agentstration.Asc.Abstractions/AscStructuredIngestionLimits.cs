namespace Agentstration.Asc.Abstractions;

/// <summary>Operational limits for structured ingress and its protected ASC transport.</summary>
public sealed class AscStructuredIngestionLimits
{
    public const string SectionName = "Agentstration:StructuredIngestion";

    public int MaximumInputBytes { get; set; } = 10 * 1024 * 1024;
    public int MaximumLogicalBytes { get; set; } = 10 * 1024 * 1024;
    public int MaximumJsonDepth { get; set; } = 16;
    public int MaximumJsonArrayItems { get; set; } = 1024;
    public int MaximumRecordsPerPublication { get; set; } = 10_000;
    public int MaximumDefinitionBytes { get; set; } = 64 * 1024;
    public int MaximumRequestBytes { get; set; } = 100_000;
    public int MaximumIngestionRequestBytes { get; set; } = 11 * 1024 * 1024;
    public int MaximumIngestionReceiptBytes { get; set; } = AscDocuments.DefaultMaximumIngestionReceiptBytes;
    public int MaximumDocumentBytes { get; set; } = AscDocuments.DefaultMaximumDocumentBytes;
    public int MaximumResultBytes { get; set; } = AscDocuments.DefaultMaximumResultBytes;
    public int DefaultPageSize { get; set; } = 50;
    public int MaximumPageSize { get; set; } = 100;
    public int MaximumSelectedDocumentIds { get; set; } = 100;
    public int MaximumRecordsPerWrite { get; set; } = 100;
    public int MaximumRecordsPerMutableHead { get; set; } = 100;
    public int MaximumRecordsPerLegacyCollection { get; set; } = 10_000;
    public int MaximumMutationReceiptsPerAuthority { get; set; } = 1024;
    public int MutationReceiptCleanupBatchSize { get; set; } = 256;
    public int MaximumPublicationsPerEntitySet { get; set; } = 256;
    public int MaximumODataQueryCharacters { get; set; } = 8_192;
    public int MaximumODataFilterCharacters { get; set; } = 4_096;
    public int MaximumODataOrderByCharacters { get; set; } = 1_024;
    public int MaximumODataSelectCharacters { get; set; } = 1_024;
    public int MaximumODataApplyCharacters { get; set; } = 2_048;
    public int MaximumODataFilterClauses { get; set; } = 16;
    public int MaximumODataFilterValueCharacters { get; set; } = 1024;
    public int MaximumODataSortKeys { get; set; } = 4;
    public int MaximumODataSelectedFields { get; set; } = 16;
    public int MaximumODataSelectionDepth { get; set; } = 8;
    public int MaximumODataGroupKeys { get; set; } = 4;
    public int MaximumODataAggregates { get; set; } = 8;
    public int MaximumODataAggregateAliasCharacters { get; set; } = 64;
    public int MaximumODataExpressionNodes { get; set; } = 64;
    public int MaximumODataExpressionDepth { get; set; } = 12;
    public int MaximumODataInListItems { get; set; } = 32;
    public int MaximumCursorCharacters { get; set; } = 4096;
    public TimeSpan DocumentRequestValidity { get; set; } = AscValidation.MaximumRequestValidity;
    public TimeSpan DocumentOperationTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan DocumentCursorLifetime { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan DocumentBindingLifetime { get; set; } = TimeSpan.FromSeconds(30);
    public int MaximumDocumentBindings { get; set; } = 1024;
    public const int DefaultMaximumDocumentBindingReplyBytes = 4096;
    public int MaximumDocumentBindingReplyBytes { get; set; } = DefaultMaximumDocumentBindingReplyBytes;
    public TimeSpan DocumentDiscoveryTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public AscDocumentPolicy BoundPolicy(AscDocumentPolicy requested) => requested with
    {
        MaximumPageSize = Math.Min(requested.MaximumPageSize, MaximumPageSize),
        MaximumDocumentBytes = Math.Min(requested.MaximumDocumentBytes, MaximumDocumentBytes),
        MaximumResultBytes = Math.Min(requested.MaximumResultBytes, MaximumResultBytes)
    };

    public AscException PublicationCountExceeded(int received, string step) => new(
        "structured_ingestion_records_limit", FormattableString.Invariant(
            $"{step}: received {received} documents; the effective publication limit is {MaximumRecordsPerPublication}."))
    { ProviderFailure = AscProviderFailureKind.Rejected };

    public void Validate()
    {
        if (MaximumInputBytes <= 0 || MaximumLogicalBytes <= 0 || MaximumRecordsPerPublication <= 0 || MaximumDefinitionBytes <= 0
            || MaximumJsonDepth <= 0 || MaximumJsonDepth >= AscContract.JsonOptions.MaxDepth || MaximumJsonArrayItems <= 0
            || MaximumRequestBytes >= Array.MaxLength || MaximumRequestBytes <= MaximumDefinitionBytes || MaximumIngestionRequestBytes < MaximumRequestBytes
            || MaximumIngestionRequestBytes <= MaximumLogicalBytes
            || MaximumIngestionReceiptBytes <= 0 || MaximumIngestionReceiptBytes >= Array.MaxLength
            || MaximumDocumentBytes <= 0 || MaximumResultBytes < MaximumDocumentBytes || MaximumResultBytes >= Array.MaxLength
            || DefaultPageSize <= 0 || MaximumPageSize <= 0 || MaximumPageSize == int.MaxValue
            || MaximumSelectedDocumentIds <= 0 || MaximumRecordsPerWrite <= 0 || MaximumRecordsPerMutableHead <= 0
            || MaximumRecordsPerLegacyCollection <= 0 || MaximumMutationReceiptsPerAuthority <= 0 || MutationReceiptCleanupBatchSize <= 0
            || MaximumPublicationsPerEntitySet <= 0 || MaximumCursorCharacters <= 0 || MaximumDocumentBindings <= 0
            || MaximumODataQueryCharacters <= 0 || MaximumODataFilterCharacters <= 0 || MaximumODataOrderByCharacters <= 0
            || MaximumODataFilterClauses <= 0 || MaximumODataFilterValueCharacters <= 0
            || MaximumODataSelectCharacters <= 0 || MaximumODataApplyCharacters <= 0 || MaximumODataSortKeys <= 0
            || MaximumODataSelectedFields <= 0 || MaximumODataSelectionDepth <= 0 || MaximumODataGroupKeys <= 0
            || MaximumODataAggregates <= 0 || MaximumODataAggregateAliasCharacters <= 0
            || MaximumODataExpressionNodes <= 0 || MaximumODataExpressionDepth <= 0 || MaximumODataInListItems <= 0
            || MaximumDocumentBindingReplyBytes <= 0 || MaximumDocumentBindingReplyBytes >= Array.MaxLength
            || DocumentDiscoveryTimeout <= TimeSpan.Zero || DocumentDiscoveryTimeout.TotalMilliseconds > int.MaxValue
            || DocumentRequestValidity <= TimeSpan.Zero || DocumentRequestValidity.TotalMilliseconds >= uint.MaxValue
            || DocumentOperationTimeout <= TimeSpan.Zero || DocumentBindingLifetime <= TimeSpan.Zero || DocumentCursorLifetime <= TimeSpan.Zero
            || DocumentOperationTimeout.TotalMilliseconds > int.MaxValue || DocumentBindingLifetime.TotalMilliseconds >= uint.MaxValue || DocumentCursorLifetime.TotalMilliseconds >= uint.MaxValue)
            throw new InvalidOperationException($"{SectionName} requires positive limits, a supported JSON depth and room for the ASC request envelopes.");
    }
}
