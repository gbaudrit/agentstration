namespace Agentstration.Infrastructure.Storage;

public sealed class StoreProfileDiscoveryOptions
{
    public const string SectionName = "Agentstration:StoreProfileDiscovery";

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);
    public int RetryCount { get; init; } = 1;

    internal void Validate()
    {
        if (Timeout < TimeSpan.FromMilliseconds(1) || Timeout > TimeSpan.FromMilliseconds(int.MaxValue))
            throw new InvalidOperationException($"{SectionName}:Timeout must be a positive finite HttpClient timeout.");
        if (RetryCount < 0)
            throw new InvalidOperationException($"{SectionName}:RetryCount must be non-negative.");
    }
}
