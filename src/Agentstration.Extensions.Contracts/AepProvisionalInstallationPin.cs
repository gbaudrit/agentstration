using Agentstration.Resources;

namespace Agentstration.Extensions.Contracts;

public sealed record AepProvisionalInstallationPin(Guid StageId, Guid RequestId, Guid EnrollmentUid,
    long EnrollmentGeneration, string EnrollmentETag, ResourceScopeRef TargetScope, AepEnrollmentMode Mode,
    string ExtensionId, string ExtensionVersion, DateTimeOffset ExpiresAt);

public sealed record AepProvisionalEnrollmentSession(Guid StageId, Guid RequestId, ResourceScopeRef TargetScope,
    AepEnrollmentMode Mode, DateTimeOffset ExpiresAt);

public sealed record AepFinalizedInstallation(Guid InstanceId, ResourceScopeRef TargetScope, string ExtensionId, string ExtensionVersion);
