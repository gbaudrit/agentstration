namespace Agentstration.Packs.Contracts;

public sealed record PackAvailableProfile(PackProfileIdentity Identity, string Path, string Digest, int ResourceCount);

public sealed record PackAvailableVersion(PackArchivePin Archive, IReadOnlyList<PackAvailableProfile> Profiles,
    Guid? ImportCatalogueUid = null, PackDeploymentRelease? ActiveRelease = null);

public sealed record PackAvailableVersionCursor(int PackOffset, int VersionOffset);

public sealed record PackAvailableVersionPage(IReadOnlyList<PackAvailableVersion> Items, PackAvailableVersionCursor? Next);
