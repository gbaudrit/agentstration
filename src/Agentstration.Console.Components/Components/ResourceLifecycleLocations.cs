using Microsoft.AspNetCore.WebUtilities;

namespace Agentstration.Web.Components;

internal static class ResourceLifecycleLocations
{
    public static string Inventory(IServiceProvider services) => ResourceOwnershipContext.PreserveNavigation("/resource-lifecycle", services);

    public static string Resource(IServiceProvider services, Guid uid, string? version = null) =>
        ResourceOwnershipContext.PreserveNavigation(QueryHelpers.AddQueryString("/resource-lifecycle",
            new Dictionary<string, string?> { ["uid"] = uid.ToString("D"), ["version"] = version }), services);
}
