namespace Agentstration.Infrastructure.Bootstrap;

public sealed record HistoricalDataSourceProfileBundle(
    string Id,
    string DisplayName,
    string Version,
    IReadOnlyList<string> ResourceManifests,
    string? Description = null,
    IReadOnlyList<string>? RequiredTools = null);
