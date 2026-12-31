using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs.Contracts;
using Microsoft.AspNetCore.WebUtilities;

namespace Agentstration.Web.Components.Pages;

internal static class PackProfileNavigation
{
    internal const string RetainedPath = "/packs/available";
    private const int MaximumSelectionLength = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static string ForBuild(BootstrapPackBuildOrigin build, PackArchivePin archive) => QueryHelpers.AddQueryString(
        $"/pack-projects/{build.ProjectUid:D}/builds/{build.BuildUid:D}/profiles", new Dictionary<string, string?>
        {
            ["scopeRef"] = build.Owner.Value,
            ["publisher"] = archive.Identity.Publisher,
            ["packName"] = archive.Identity.Name,
            ["version"] = archive.Version,
            ["archiveDigest"] = archive.ArchiveDigest
        });

    internal static string ForRetained(PackIdentity pack, string? version = null, string? archiveDigest = null, string? returnUrl = null) =>
        QueryHelpers.AddQueryString(RetainedPath, new Dictionary<string, string?>
        {
            ["publisher"] = pack.Publisher,
            ["packName"] = pack.Name,
            ["version"] = version,
            ["archiveDigest"] = archiveDigest,
            ["returnUrl"] = returnUrl
        });

    internal static string ForBootstrap(PackAvailableVersion version, PackAvailableProfile profile, BootstrapPackBuildOrigin? build) =>
        QueryHelpers.AddQueryString("/settings/bootstrap", "packProfile", JsonSerializer.Serialize(ProfilePin(version, profile, build), Json));

    internal static BootstrapPinnedProfile ProfilePin(PackAvailableVersion version, PackAvailableProfile profile, BootstrapPackBuildOrigin? build)
    {
        var archive = new PackProfileSelection(version.Archive, profile.Identity, profile.Path);
        var pack = new BootstrapPackProfilePin(archive, build)
        { Imported = version.ImportCatalogueUid is { } uid ? new(uid) : null };
        return new(profile.Identity.Version, profile.Digest) { Pack = pack };
    }

    internal static BootstrapPinnedProfile? Read(string? value)
    {
        if (value is not { Length: > 0 and <= MaximumSelectionLength }) return null;
        try
        {
            return JsonSerializer.Deserialize<BootstrapPinnedProfile>(value, Json) is
            { Pack.Selection.Archive: not null, LocalProfile: null, Source: null, Aep: null } selection ? selection : null;
        }
        catch (JsonException) { return null; }
        catch (ArgumentException) { return null; }
    }
}
