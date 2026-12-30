using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Infrastructure.Provisioning;

internal static class CatalogManifestCompatibility
{
    public static void Validate(ResourceManifestCatalogEntry entry, IAgentstrationVersionProvider versions)
    {
        if (entry.RequiredCapabilities.Count > 0
            || entry.MinimumAgentstrationVersion is { } minimum
            && (!SourceSemanticVersion.TryParse(minimum, out var minimumVersion)
                || !SourceSemanticVersion.TryParse(versions.CurrentVersion, out var current)
                || current.CompareTo(minimumVersion) < 0))
            throw new ResourceValidationException([new("catalog_compatibility_unavailable", "The runtime cannot verify that the manifest's compatibility requirements are met.")]);
    }
}
