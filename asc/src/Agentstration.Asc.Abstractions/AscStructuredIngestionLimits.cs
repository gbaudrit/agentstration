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
    public int MaximumIngestionReceiptBytes { get; set; } = AscDocuments.MaximumIngestionReceiptBytes;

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
            || MaximumIngestionReceiptBytes <= 0 || MaximumIngestionReceiptBytes >= Array.MaxLength)
            throw new InvalidOperationException($"{SectionName} requires positive limits, a supported JSON depth and room for the ASC request envelopes.");
    }
}
