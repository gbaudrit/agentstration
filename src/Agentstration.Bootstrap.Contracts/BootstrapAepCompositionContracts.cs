using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Bootstrap.Contracts;

public sealed record BootstrapAepResourceRevision(Guid Uid, long Generation, string ETag);

/// <summary>Exact enrollment and registration revisions for an authenticated publishing installation.</summary>
public sealed record BootstrapAepInstallationPin(string ExtensionId, string ExtensionVersion, Guid InstanceId,
    BootstrapAepResourceRevision Registration, BootstrapAepResourceRevision Enrollment);

public sealed record BootstrapAepCataloguePin(BootstrapAepInstallationPin Installation, string Namespace, string Version, string Digest);

public sealed record BootstrapAepProfilePin(BootstrapAepCataloguePin Catalogue, string Name, string Version, string Locale, string Digest);

public sealed record BootstrapAepFileEvidence(string Path, int Length, string Digest);

public sealed record BootstrapAepProfileEvidence(BootstrapAepProfilePin Pin, IReadOnlyList<BootstrapAepFileEvidence> Files);

public sealed record BootstrapProvisionalAepCataloguePin(AepProvisionalInstallationPin Installation, string Namespace, string Version, string Digest);

public sealed record BootstrapProvisionalAepProfilePin(BootstrapProvisionalAepCataloguePin Catalogue, string Name, string Version,
    string Locale, string Digest);

public sealed record BootstrapAepCatalogueBrowseRequest(BootstrapApplicationTarget? Target, string ExtensionId,
    Guid? InstanceId = null, Guid? StageId = null);

public sealed record BootstrapAepCatalogueCancellation(BootstrapApplicationTarget? Target, AepProvisionalInstallationPin Stage);

public sealed record BootstrapAepSelectionCatalogue(IReadOnlyList<BootstrapCatalogUnitPin> Units,
    IReadOnlyList<BootstrapAepProfilePreviewRequest> Profiles);

public sealed record BootstrapAepProfilePreviewRequest(BootstrapApplicationTarget? Target,
    BootstrapAepProfilePin? Enrolled = null, BootstrapProvisionalAepProfilePin? Provisional = null);

public sealed record BootstrapProvisionalAepProfileEvidence(BootstrapProvisionalAepProfilePin Pin, IReadOnlyList<BootstrapAepFileEvidence> Files);

public sealed record BootstrapAepEnrollmentReceipt(BootstrapAepInstallationPin Installation,
    BootstrapVersionedComposition Composition, BootstrapDeclarativePlan? Plan);
