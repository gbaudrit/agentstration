using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.Extensions.Contracts;

public sealed record ExtensionEnrollmentPolicyProperties
{
    public required string ExtensionId { get; init; }
    public Guid? InstanceId { get; init; }
    // A null destination explicitly keeps this selector's assignment manual.
    public string? AutoEnrollmentLevel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExtensionDeclarativeProvisioningPolicy? DeclarativeProvisioning { get; init; }
}

public sealed record ExtensionEnrollmentPolicyResource : Resource
{
    public required ExtensionEnrollmentPolicyProperties Definition { get; init; }
}

public sealed record ExtensionDeclarativeCatalogueOrigin(string Namespace, string Version, string Digest);

public sealed record ExtensionDeclarativeProfileIdentity(string Name, string Version, string Locale, string Digest);

public sealed record ExtensionDeclarativeProvisioningPolicy
{
    public required string TargetLevel { get; init; }
    public required string ExtensionVersion { get; init; }
    public required Uri Endpoint { get; init; }
    public required ExtensionDeclarativeCatalogueOrigin Catalogue { get; init; }
    public bool AllowAutomaticEnrollment { get; init; }
    public IReadOnlyList<ResourceAddress> ConnectionPrerequisites { get; init; } = [];
    public IReadOnlyList<ResourceAddress> RequiredDependencies { get; init; } = [];
    public IReadOnlyList<ExtensionDeclarativeProfileIdentity> ExplicitProfiles { get; init; } = [];
    public required int MaximumEffects { get; init; }
    public required int TimeoutSeconds { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ExtensionDeclarativeOperation>))]
public enum ExtensionDeclarativeOperation
{
    [JsonStringEnumMemberName("enroll")] Enroll,
    [JsonStringEnumMemberName("requiredDependency")] RequiredDependency,
    [JsonStringEnumMemberName("explicitProfile")] ExplicitProfile
}

public sealed record ExtensionDeclarativePolicyRequest(string PolicyName, string ExtensionId, Guid InstanceId,
    string ExtensionVersion, Uri Endpoint, ResourceScopeRef TargetScope, ExtensionDeclarativeCatalogueOrigin Catalogue,
    ExtensionDeclarativeOperation Operation, int EffectCount, ResourceAddress? Dependency = null,
    ExtensionDeclarativeProfileIdentity? Profile = null);

public sealed record ExtensionDeclarativePolicyRevision(string Name, Guid Uid, long Generation, string ETag);

public sealed record ExtensionDeclarativePolicyDecision(ExtensionDeclarativePolicyRevision Policy,
    ExtensionDeclarativePolicyRequest Request, int MaximumEffects, int TimeoutSeconds);
