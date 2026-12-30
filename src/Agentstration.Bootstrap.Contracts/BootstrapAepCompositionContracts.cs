namespace Agentstration.Bootstrap.Contracts;

public sealed record BootstrapAepResourceRevision(Guid Uid, long Generation, string ETag);

/// <summary>Exact enrollment and registration revisions for an authenticated publishing installation.</summary>
public sealed record BootstrapAepInstallationPin(string ExtensionId, string ExtensionVersion, Guid InstanceId,
    BootstrapAepResourceRevision Registration, BootstrapAepResourceRevision Enrollment);

public sealed record BootstrapAepCataloguePin(BootstrapAepInstallationPin Installation, string Namespace, string Version, string Digest);

public sealed record BootstrapAepProfilePin(BootstrapAepCataloguePin Catalogue, string Name, string Version, string Locale, string Digest);

public sealed record BootstrapAepFileEvidence(string Path, int Length, string Digest);

public sealed record BootstrapAepProfileEvidence(BootstrapAepProfilePin Pin, IReadOnlyList<BootstrapAepFileEvidence> Files);
