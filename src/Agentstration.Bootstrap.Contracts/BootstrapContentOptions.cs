namespace Agentstration.Bootstrap.Contracts;

/// <summary>Operator limits for acquiring and inspecting Bootstrap seed content.</summary>
public sealed record BootstrapContentOptions
{
    public const string SectionName = "Agentstration:BootstrapContent";
    public int MaximumArchiveBytes { get; init; } = 4 * 1024 * 1024;
    public long MaximumExpandedBytes { get; init; } = 32 * 1024 * 1024;
    public int MaximumEntries { get; init; } = 8192;
    public int MaximumDocumentBytes { get; init; } = 64 * 1024;

    public void Validate()
    {
        if (MaximumArchiveBytes < 1 || MaximumExpandedBytes < 1 || MaximumEntries < 1 || MaximumDocumentBytes < 1)
            throw new InvalidOperationException($"{SectionName} content limits must be positive.");
    }
}
