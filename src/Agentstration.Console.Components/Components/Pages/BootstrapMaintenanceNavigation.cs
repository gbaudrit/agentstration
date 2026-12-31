using System.Text.Json;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Microsoft.AspNetCore.WebUtilities;

namespace Agentstration.Web.Components.Pages;

public sealed class BootstrapMaintenanceStrings;

internal static class BootstrapMaintenanceNavigation
{
    private const string Path = "/settings/bootstrap";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static bool SupportsLifecycleTarget(ResourceLifecycleTarget target) => target.Version is null
        || target.Address.Kind is ResourceLifecycleKinds.FlowVersion or SchemaResourceKinds.SchemaVersion;

    internal static string ForLifecycle(ResourceLifecycleTarget target) => QueryHelpers.AddQueryString(Path, new Dictionary<string, string?>
    {
        ["maintenance"] = "resource",
        ["maintenanceScope"] = target.Address.ScopeRef.Value,
        ["maintenanceUid"] = target.Uid.ToString("D"),
        ["maintenanceVersion"] = target.Version
    });

    internal static string ForDeletion(ScopedResourceAddress address, Guid uid) => QueryHelpers.AddQueryString(Path, new Dictionary<string, string?>
    {
        ["maintenance"] = "delete",
        ["maintenanceScope"] = address.ScopeRef.Value,
        ["maintenanceUid"] = uid.ToString("D"),
        ["maintenanceName"] = address.Name,
        ["maintenanceNamespace"] = address.Namespace.Value
    });

    internal static string ForArchive(ResourceScopeRef owner, PackArchivePin archive) => QueryHelpers.AddQueryString(Path, new Dictionary<string, string?>
    {
        ["maintenance"] = "pack",
        ["maintenanceScope"] = owner.Value,
        ["maintenanceArchive"] = JsonSerializer.Serialize(archive, Json)
    });

    internal static PackArchivePin? ReadArchive(string? value)
    {
        if (value is not { Length: > 0 and <= 4096 }) return null;
        try
        {
            return JsonSerializer.Deserialize<PackArchivePin>(value, Json) is
                { Identity: { Publisher.Length: > 0, Name.Length: > 0 }, Version.Length: > 0, ArchiveDigest.Length: > 0 } pin
                ? pin : null;
        }
        catch (JsonException) { return null; }
        catch (ArgumentException) { return null; }
    }
}
