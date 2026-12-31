using System.Globalization;
using Agentstration.Aep.Abstractions;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Extensions.Aep;

public sealed partial class ExtensionEnrollmentPolicyService
{
    private const int MaximumDeclarativeEffects = 512;
    private const int MaximumDeclarativeTimeoutSeconds = 600;

    public async Task CreateConfiguredDeclarativeAsync(ExtensionEnrollmentPolicyResource resource, CancellationToken cancellationToken)
    {
        RequireSystem();
        var declarative = resource.Definition.DeclarativeProvisioning ?? throw DeclarativePolicyInvalid();
        Validate(resource.Definition);
        _ = await ResolveLevelAsync(declarative.TargetLevel, resource.Name, cancellationToken);
        _ = await SaveAsync(resource, null, cancellationToken);
    }

    public async Task<StoredResource<ExtensionEnrollmentPolicyResource>> SaveAdministratorDeclarativeAsync(RequestContext requester,
        string name, ExtensionEnrollmentPolicyProperties definition, string? expectedETag, CancellationToken cancellationToken)
    {
        await EnsureAdministratorPolicyAccessAsync(requester, cancellationToken);
        using var system = PushSystemPolicyScope();
        var declarative = definition.DeclarativeProvisioning ?? throw DeclarativePolicyInvalid();
        if (!ValidSegment(name)) throw DeclarativePolicyInvalid();
        Validate(definition);
        _ = await ResolveLevelAsync(declarative.TargetLevel, name, cancellationToken);
        var previous = await GetAsync(name, cancellationToken);
        if (previous is not null && string.IsNullOrWhiteSpace(expectedETag))
            throw new AepEnrollmentException("enrollment_policy_revision_required", "Provide the exact current revision to replace an enrollment policy.", 428);
        if (previous?.ETag != expectedETag)
            throw new ResourceConcurrencyException("The enrollment policy revision changed.");
        var resource = previous?.Value ?? new ExtensionEnrollmentPolicyResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.ExtensionEnrollmentPolicy,
            Metadata = new() { Name = name },
            Definition = definition
        };
        return await SaveAsync(resource with { Definition = definition }, previous, cancellationToken);
    }

    public async Task<StoredResource<ExtensionEnrollmentPolicyResource>> GetAdministratorDeclarativeAsync(RequestContext requester,
        string name, CancellationToken cancellationToken)
    {
        await EnsureAdministratorPolicyAccessAsync(requester, cancellationToken);
        using var system = PushSystemPolicyScope();
        if (!ValidSegment(name)) throw DeclarativePolicyInvalid();
        var stored = await GetAsync(name, cancellationToken);
        return stored?.Value.Definition.DeclarativeProvisioning is not null ? stored
            : throw new AepEnrollmentException("enrollment_policy_not_found", "The declarative enrollment policy was not found.", 404);
    }

    public async Task<ExtensionDeclarativePolicyDecision> AuthorizeDeclarativeAsync(ExtensionDeclarativePolicyRequest request,
        CancellationToken cancellationToken)
    {
        RequireSystem();
        if (!ValidSegment(request.PolicyName)) throw DeclarativePolicyDenied();
        var stored = await GetAsync(request.PolicyName, cancellationToken);
        return await AuthorizeDeclarativeAsync(request, stored, cancellationToken);
    }

    private async Task<ExtensionDeclarativePolicyDecision> AuthorizeDeclarativeAsync(ExtensionDeclarativePolicyRequest request,
        StoredResource<ExtensionEnrollmentPolicyResource>? stored, CancellationToken cancellationToken)
    {
        if (request.InstanceId == Guid.Empty || request.EffectCount < 1 || stored?.Value.Definition.DeclarativeProvisioning is not { } allowed
            || stored.Value.Uid == Guid.Empty || stored.Value.Generation < 1 || string.IsNullOrWhiteSpace(stored.ETag))
            throw DeclarativePolicyDenied();
        Validate(stored.Value.Definition);
        if (stored.Value.Definition.ExtensionId != request.ExtensionId || stored.Value.Definition.InstanceId != request.InstanceId
            || allowed.ExtensionVersion != request.ExtensionVersion || allowed.Endpoint != request.Endpoint || allowed.Catalogue != request.Catalogue
            || request.EffectCount > allowed.MaximumEffects || !Allows(allowed, request))
            throw DeclarativePolicyDenied();
        var destination = await ResolveLevelAsync(allowed.TargetLevel, stored.Value.Name, cancellationToken);
        if (destination.ScopeRef != request.TargetScope) throw DeclarativePolicyDenied();
        return new(new(stored.Value.Name, stored.Value.Uid, stored.Value.Generation, stored.ETag), request,
            allowed.MaximumEffects, allowed.TimeoutSeconds);
    }

    public async Task RevalidateDeclarativeAsync(ExtensionDeclarativePolicyDecision expected, CancellationToken cancellationToken)
    {
        RequireSystem();
        if (!ValidSegment(expected.Policy.Name)) throw DeclarativePolicyChanged();
        var stored = await GetAsync(expected.Policy.Name, cancellationToken);
        if (stored is null || stored.Value.Uid != expected.Policy.Uid || stored.Value.Generation != expected.Policy.Generation
            || stored.ETag != expected.Policy.ETag || expected.Policy.Name != expected.Request.PolicyName)
            throw DeclarativePolicyChanged();
        var observed = await AuthorizeDeclarativeAsync(expected.Request, stored, cancellationToken);
        if (observed != expected)
            throw DeclarativePolicyChanged();
    }

    private async Task EnsureAdministratorPolicyAccessAsync(RequestContext requester, CancellationToken cancellationToken)
    {
        if (requester.Restriction is not null || context.AccessMode is ControlPlaneAccessMode.Unavailable or ControlPlaneAccessMode.System
            || context.Current != requester || platformAuthorization is null
            || !await platformAuthorization.IsPlatformAdministratorAsync(requester.PrincipalId, cancellationToken))
            throw new ResourceScopeAccessDeniedException(ResourceScopeRef.Instance);
    }

    private IDisposable PushSystemPolicyScope() => (context as IRequestContextScopeFactory
        ?? throw new InvalidOperationException("Declarative enrollment policies require a mutable Control Plane context.")).PushSystem();

    private static bool Allows(ExtensionDeclarativeProvisioningPolicy policy, ExtensionDeclarativePolicyRequest request) => request.Operation switch
    {
        ExtensionDeclarativeOperation.Enroll => policy.AllowAutomaticEnrollment && request.EffectCount == 1
            && request.Dependency is null && request.Profile is null,
        ExtensionDeclarativeOperation.RequiredDependency => request.Dependency is { } unit && policy.RequiredDependencies.Contains(unit)
            && request.Profile is null,
        ExtensionDeclarativeOperation.ExplicitProfile => request.Profile is { } profile && policy.ExplicitProfiles.Contains(profile)
            && request.Dependency is null,
        _ => false
    };

    private static void ValidateDeclarative(ExtensionEnrollmentPolicyProperties definition, ExtensionDeclarativeProvisioningPolicy declarative)
    {
        if (definition.InstanceId is null || definition.AutoEnrollmentLevel is not null || string.IsNullOrWhiteSpace(declarative.TargetLevel)
            || string.IsNullOrWhiteSpace(declarative.ExtensionVersion) || declarative.ExtensionVersion.Length > 256
            || declarative.Endpoint is not { IsAbsoluteUri: true, Scheme: "https" or "http", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 }
            || declarative.Catalogue is not { } catalogue || !ValidDigest(catalogue.Digest)
            || !AepDeclarativeCatalogueProtocol.IsValid(new(definition.ExtensionId, declarative.ExtensionVersion,
                [new(catalogue.Namespace, catalogue.Version, null, [], [])]))
            || declarative.MaximumEffects is < 0 or > MaximumDeclarativeEffects
            || declarative.TimeoutSeconds is < 1 or > MaximumDeclarativeTimeoutSeconds
            || declarative.ConnectionPrerequisites is null || declarative.ConnectionPrerequisites.Count > MaximumDeclarativeEffects
            || declarative.ConnectionPrerequisites.Distinct().Count() != declarative.ConnectionPrerequisites.Count
            || declarative.ConnectionPrerequisites.Any(unit => string.IsNullOrWhiteSpace(unit.Kind) || string.IsNullOrWhiteSpace(unit.Name))
            || declarative.RequiredDependencies is null || declarative.RequiredDependencies.Count > MaximumDeclarativeEffects
            || declarative.RequiredDependencies.Distinct().Count() != declarative.RequiredDependencies.Count
            || declarative.RequiredDependencies.Any(unit => string.IsNullOrWhiteSpace(unit.Kind) || string.IsNullOrWhiteSpace(unit.Name))
            || declarative.ExplicitProfiles is null || declarative.ExplicitProfiles.Count > AepDeclarativeCatalogueProtocol.MaximumProfiles
            || declarative.ExplicitProfiles.Distinct().Count() != declarative.ExplicitProfiles.Count
            || declarative.ExplicitProfiles.Any(profile => !ValidProfile(profile)))
            throw DeclarativePolicyInvalid();
        ValidateLevel(declarative.TargetLevel);
    }

    private static bool ValidProfile(ExtensionDeclarativeProfileIdentity? profile)
    {
        if (profile is null || !PublicationIdentifier(profile.Name) || !PublicationIdentifier(profile.Version) || !ValidDigest(profile.Digest)) return false;
        if (profile.Locale == "neutral") return true;
        if (string.IsNullOrWhiteSpace(profile.Locale) || profile.Locale.Length > 128) return false;
        try { return CultureInfo.GetCultureInfo(profile.Locale).Name == profile.Locale; }
        catch (CultureNotFoundException) { return false; }
    }

    private static bool PublicationIdentifier(string? value) => value is { Length: > 0 and <= 128 }
        && char.IsAsciiLetterOrDigit(value[0]) && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '+');

    private static bool ValidDigest(string? digest) => digest is { Length: 71 }
        && digest.StartsWith("sha256:", StringComparison.Ordinal)
        && digest[7..].All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static AepEnrollmentException DeclarativePolicyInvalid() =>
        new("enrollment_policy_invalid", "The declarative policy requires an exact installation, endpoint, publication, destination and bounded operations.");

    private static AepEnrollmentException DeclarativePolicyDenied() =>
        new("enrollment_policy_denied", "No exact administrator policy permits this declarative operation.", 403);

    private static AepEnrollmentException DeclarativePolicyChanged() =>
        new("enrollment_policy_changed", "The administrator policy changed after the plan was approved.", 409);
}
