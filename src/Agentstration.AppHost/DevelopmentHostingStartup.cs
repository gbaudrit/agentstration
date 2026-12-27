namespace Agentstration.AppHost;

public static class DevelopmentHostingStartup
{
    public const string ExclusionsKey = "ASPNETCORE_HOSTINGSTARTUPEXCLUDEASSEMBLIES";

    public static string ExcludeApiEndpointDiscovery(string? configuredExclusions) =>
        string.Join(';', (configuredExclusions ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append("Microsoft.WebTools.ApiEndpointDiscovery")
            .Distinct(StringComparer.OrdinalIgnoreCase));
}
