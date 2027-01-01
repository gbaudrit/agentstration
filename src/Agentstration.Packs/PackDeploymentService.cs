using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Packs;

/// <summary>Tracks the exact deployment effects reported by an approved Bootstrap application.</summary>
public sealed partial class PackDeploymentService(
    IResourceStore store,
    IResourceScopeOperations scopes,
    DescendantResourceUseAuthorizer scopeAccess,
    IResourceGovernanceContext governance,
    TimeProvider timeProvider)
{
    private static readonly ResourceGovernance Authority = ResourceGovernance.Core("packs.deployment");
    public const string VariantReconfigurationRequired = "pack_deployment_variant_reconfiguration_required";

    public Task<StoredResource<PackDeploymentResource>?> GetAsync(
        ResourceScopeRef target, PackIdentity identity, CancellationToken cancellationToken)
    {
        var address = Address(target, identity);
        return scopes.WriteAsync(address.Kind, target, AuthorizationPermissions.ResourcesRead,
            token => LoadAsync(address, identity, token), cancellationToken);
    }

    public Task<StoredResource<PackDeploymentResource>> BeginAsync(ResourceScopeRef target, PackIdentity identity,
        PackDeploymentAdmission admission, string? expectedETag, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(admission.Release);
        var address = Address(target, identity);
        var names = NormalizeProfiles(admission.EnabledProfiles);
        if (admission.ApplicationId == Guid.Empty || !IsSha256(admission.Release.ArchiveSha256))
            throw Invalid("pack_deployment_admission_invalid", "An exact Pack release and approved application ID are required.");
        if (admission.Variant is { } variant && !IsSelectionName(variant))
            throw Invalid("pack_deployment_variant_invalid", "The approved Pack variant must name one declared variant.");
        PackAuthoringService.ValidateCoordinate(identity.Publisher, identity.Name, admission.Release.Version);

        return scopes.WriteAsync(address.Kind, target, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var current = await LoadAsync(address, identity, token);
            if (ReplayAdmission(current, admission, names) is { } replay) return replay;
            if (current?.Value.Definition.LatestAttempt.Status == PackDeploymentAttemptStatus.Running)
                throw Invalid("pack_deployment_attempt_in_progress", "Another approved application is applying this Pack.");
            if (current?.ETag != expectedETag)
                throw new ResourceConcurrencyException("The approved Pack deployment state has changed.");

            var previous = current?.Value.Definition;
            if (previous?.Active?.ApplicationId == admission.ApplicationId)
                throw Invalid("pack_deployment_application_superseded", "This application is no longer the latest approved attempt.");
            ValidateRelease(previous?.Active?.Release, admission.Release);
            ValidateRelease(previous?.LatestAttempt.Release, admission.Release);
            RequireAdmittedVariant(previous?.Active, admission.Release, names, admission.Variant, admission.VariantTransition);

            var registry = (previous?.ProfileDeployments ?? []).ToDictionary(profile => profile.Profile, StringComparer.Ordinal);
            var enabled = new List<PackProfileDeployment>(names.Length);
            foreach (var name in names)
            {
                if (!registry.TryGetValue(name, out var profile))
                {
                    profile = new(Guid.NewGuid(), name);
                    registry.Add(name, profile);
                }
                enabled.Add(profile);
            }
            var attempt = new PackDeploymentAttempt(admission.ApplicationId, admission.Release, enabled.ToArray(),
                timeProvider.GetUtcNow(), PackDeploymentAttemptStatus.Running, null, [])
            { Variant = admission.Variant, VariantTransition = admission.VariantTransition };
            var next = new PackDeploymentProperties(identity, registry.Values.OrderBy(profile => profile.Profile, StringComparer.Ordinal).ToArray(),
                previous?.Active, attempt)
            {
                ToolCategoryRemovals = previous?.ToolCategoryRemovals,
                DefinitionRemovals = previous?.DefinitionRemovals
            };
            try { return await SaveAsync(address, current, next, token); }
            catch (ResourceConcurrencyException)
            {
                var concurrent = await LoadAsync(address, identity, token);
                if (ReplayAdmission(concurrent, admission, names) is { } committed) return committed;
                throw;
            }
        }, cancellationToken);
    }

    public Task<StoredResource<PackDeploymentResource>> RecordEffectAsync(ResourceScopeRef target, PackIdentity identity,
        Guid applicationId, PackDeploymentEffect effect, string expectedETag, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(effect);
        return UpdateAttemptAsync(target, identity, applicationId, expectedETag, async (current, token) =>
        {
            var attempt = current.LatestAttempt;
            var evidence = await ValidateEffectAsync(effect, target, attempt, token);
            var recorded = attempt.Effects.SingleOrDefault(value => value.EffectId == evidence.EffectId);
            if (recorded is not null)
            {
                if (recorded != evidence)
                    throw Invalid("pack_deployment_effect_conflict", "The effect ID already has different deployment evidence.");
                return current;
            }
            RequireRunning(attempt);
            RequireAdmittedVariant(current.Active, attempt);
            if (attempt.VariantTransition is { } transition && !MatchesVariantEffect(transition, evidence))
                throw Invalid("pack_deployment_variant_receipt_invalid", "The successor receipt does not match the authorized Pack action.");
            if (evidence.Kind == PackDeploymentEffectKind.Managed)
            {
                var native = evidence.Resource.Native;
                if (native.Namespace != identity.Namespace)
                    throw Invalid("pack_deployment_authority_mismatch", "A managed effect must use the verified Pack namespace.");
                RequireSingleSupplier(current, evidence.ProfileDeploymentUid, new(native.ScopeRef, native.Namespace, native.Kind, native.Name));
            }
            return current with { LatestAttempt = attempt with { Effects = [.. attempt.Effects, evidence] } };
        }, cancellationToken, effect.Kind == PackDeploymentEffectKind.Borrowed ? effect.Resource?.Native : null);
    }

    public Task<StoredResource<PackDeploymentResource>> FinishAsync(ResourceScopeRef target, PackIdentity identity,
        Guid applicationId, PackDeploymentAttemptStatus outcome, string expectedETag, CancellationToken cancellationToken)
    {
        if (outcome is not (PackDeploymentAttemptStatus.Succeeded or PackDeploymentAttemptStatus.Failed))
            throw Invalid("pack_deployment_outcome_invalid", "A Pack deployment attempt must finish with a terminal outcome.");
        return UpdateAttemptAsync(target, identity, applicationId, expectedETag, (current, _) =>
        {
            var attempt = current.LatestAttempt;
            if (attempt.Status == outcome) return Task.FromResult(current);
            RequireRunning(attempt);
            if (outcome == PackDeploymentAttemptStatus.Succeeded)
            {
                RequireAdmittedVariant(current.Active, attempt);
                if (attempt.VariantTransition is { } transition && !MatchesVariantEffects(transition, attempt.Effects))
                    throw Invalid("pack_deployment_variant_receipts_incomplete", "The exact Pack variant successor receipts are required for activation.");
            }
            var completed = timeProvider.GetUtcNow();
            var active = outcome != PackDeploymentAttemptStatus.Succeeded ? current.Active
                : attempt.VariantTransition is not null ? BuildVariantActivation(current.Active!, attempt, completed)
                : PreserveVariantModels(current.Active, BuildActivation(attempt, completed));
            return Task.FromResult(current with { Active = active, LatestAttempt = attempt with { Status = outcome, CompletedAt = completed } });
        }, cancellationToken);
    }

    private Task<StoredResource<PackDeploymentResource>> UpdateAttemptAsync(ResourceScopeRef target, PackIdentity identity,
        Guid applicationId, string expectedETag, Func<PackDeploymentProperties, CancellationToken, Task<PackDeploymentProperties>> update,
        CancellationToken cancellationToken, ResourceIdentitySnapshot? borrowed = null)
    {
        var address = Address(target, identity);
        if (applicationId == Guid.Empty || string.IsNullOrWhiteSpace(expectedETag))
            throw Invalid("pack_deployment_admission_invalid", "An approved application ID and current deployment ETag are required.");
        return scopes.WriteAsync(address.Kind, target, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var current = await ReadAttemptAsync();
            var definition = current.Value.Definition;
            var updated = await update(definition, token);
            if (ReferenceEquals(definition, updated)) return current;
            if (current.ETag != expectedETag) throw new ResourceConcurrencyException("The Pack deployment receipt has changed.");
            try { return await SaveAsync(address, current, updated, token, borrowed); }
            catch (ResourceConcurrencyException)
            {
                var concurrent = await ReadAttemptAsync();
                var committed = concurrent.Value.Definition;
                if (ReferenceEquals(committed, await update(committed, token))) return concurrent;
                throw;
            }

            async Task<StoredResource<PackDeploymentResource>> ReadAttemptAsync()
            {
                var stored = await LoadAsync(address, identity, token);
                if (stored is null || stored.Value.Definition.LatestAttempt.ApplicationId != applicationId)
                    throw Invalid("pack_deployment_application_mismatch", "The approved application is not the latest attempt for this Pack and Workspace.");
                return stored;
            }
        }, cancellationToken);
    }

    private async Task<StoredResource<PackDeploymentResource>?> LoadAsync(
        ScopedResourceAddress address, PackIdentity identity, CancellationToken cancellationToken)
    {
        var stored = await store.GetExactAsync<PackDeploymentResource>(address, cancellationToken);
        if (stored is not null) RequireOwned(stored.Value, address, identity);
        return stored;
    }

    private static void RequireOwned(PackDeploymentResource resource, ScopedResourceAddress address, PackIdentity identity)
    {
        if (resource.Definition.Identity != identity || resource.ScopeRef != address.ScopeRef || resource.Metadata.Name != address.Name
            || resource.Metadata.Namespace != address.Namespace || resource.Governance.ManagedBy != Authority.ManagedBy
            || resource.Governance.Origin != Authority.Origin)
            throw Invalid("pack_deployment_ownership_mismatch", "The deployment record is not owned by the Pack deployment service.");
    }

    private async Task<PackDeploymentEffect> ValidateEffectAsync(PackDeploymentEffect effect, ResourceScopeRef target,
        PackDeploymentAttempt attempt, CancellationToken cancellationToken)
    {
        if (effect.EffectId == Guid.Empty || !attempt.Profiles.Any(profile => profile.Uid == effect.ProfileDeploymentUid)
            || effect.Resource?.Native is not { } native || native.Uid == Guid.Empty || native.ScopeRef == default
            || string.IsNullOrWhiteSpace(native.Name) || string.IsNullOrWhiteSpace(native.Kind) || string.IsNullOrWhiteSpace(native.ETag)
            || (native.Generation < 1 && string.IsNullOrWhiteSpace(native.Version)) || !Enum.IsDefined(effect.Kind))
            throw Invalid("pack_deployment_effect_invalid", "The effect must identify an enabled profile and an exact native resource revision.");
        if (effect.Kind == PackDeploymentEffectKind.Managed && native.ScopeRef != target
            || effect.Kind == PackDeploymentEffectKind.Borrowed && !await scopeAccess.IsSameOrDescendantAsync(native.ScopeRef, target, cancellationToken))
            throw Invalid("pack_deployment_effect_scope_mismatch", "A managed effect must belong to this Workspace and a borrowed reference must be in its ownership tree.");
        if (effect.Resource.MaterializationFingerprint is { } fingerprint
            && (!fingerprint.StartsWith("sha256:", StringComparison.Ordinal) || !IsSha256(fingerprint[7..])))
            throw Invalid("pack_deployment_effect_invalid", "The materialization receipt fingerprint must be an exact SHA-256 digest.");
        return effect with { Resource = effect.Resource with { Native = native with { AccessPolicySource = null } } };
    }

    private async Task<StoredResource<PackDeploymentResource>> SaveAsync(ScopedResourceAddress address, StoredResource<PackDeploymentResource>? previous,
        PackDeploymentProperties properties, CancellationToken cancellationToken, ResourceIdentitySnapshot? borrowed = null)
    {
        using var reconciliation = governance.Push(Authority);
        var resource = previous?.Value ?? new PackDeploymentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = address.Kind,
            ScopeRef = address.ScopeRef,
            Metadata = new() { Name = address.Name, Namespace = address.Namespace },
            Definition = properties
        };
        var desired = resource with
        {
            Generation = checked((previous?.Value.Generation ?? 0) + 1),
            Definition = properties
        };
        return borrowed is not null && previous is not null && store is IPackDefinitionRemovalStore native
            ? await native.RecordBorrowedDefinitionAsync(desired, previous.ETag, borrowed, cancellationToken)
            : await store.PutExactAsync(address.ScopeRef, desired, previous?.ETag, previous is null, cancellationToken);
    }

    private static PackDeploymentActivation BuildActivation(PackDeploymentAttempt attempt, DateTimeOffset completed)
    {
        var profiles = attempt.Profiles.Select(profile =>
        {
            var effects = attempt.Effects.Where(effect => effect.ProfileDeploymentUid == profile.Uid)
                .GroupBy(effect => new
                {
                    Disposition = effect.Kind,
                    effect.Resource.Native.ScopeRef,
                    effect.Resource.Native.Namespace,
                    effect.Resource.Native.Kind,
                    effect.Resource.Native.Name
                })
                .Select(group => group.Last()).ToArray();
            return new PackProfileDeploymentInventory(profile,
                effects.Where(effect => effect.Kind == PackDeploymentEffectKind.Managed).Select(effect => effect.Resource).ToArray(),
                effects.Where(effect => effect.Kind == PackDeploymentEffectKind.Borrowed).Select(effect => effect.Resource).ToArray());
        }).ToArray();
        return new(attempt.ApplicationId, attempt.Release, completed, profiles) { Variant = attempt.Variant };
    }

    private static StoredResource<PackDeploymentResource>? ReplayAdmission(StoredResource<PackDeploymentResource>? current,
        PackDeploymentAdmission admission, IReadOnlyList<string> names)
    {
        if (current?.Value.Definition.LatestAttempt is not { } attempt || attempt.ApplicationId != admission.ApplicationId) return null;
        if (attempt.Release != admission.Release || attempt.Variant != admission.Variant
            || !SameVariantTransition(attempt.VariantTransition, admission.VariantTransition)
            || !attempt.Profiles.Select(profile => profile.Profile).SequenceEqual(names, StringComparer.Ordinal))
            throw Invalid("pack_deployment_admission_conflict", "The application ID already has a different approved Pack release, profile set or variant.");
        if (attempt.Status == PackDeploymentAttemptStatus.Running)
            RequireAdmittedVariant(current.Value.Definition.Active, attempt);
        return current;
    }

    private static void RequireUnchangedVariant(PackDeploymentActivation? active, string? requestedVariant)
    {
        if (active?.RequiresVariantReconfiguration(requestedVariant) == true)
            throw Invalid(VariantReconfigurationRequired, "Changing the active Pack variant requires a governed reconfiguration.");
    }

    private static void RequireRunning(PackDeploymentAttempt attempt)
    {
        if (attempt.Status != PackDeploymentAttemptStatus.Running)
            throw Invalid("pack_deployment_attempt_finished", "The Pack deployment attempt has already finished.");
    }

    private static void ValidateRelease(PackDeploymentRelease? previous, PackDeploymentRelease release)
    {
        if (previous?.Version == release.Version && previous != release)
            throw Invalid("pack_deployment_release_conflict", "The Pack version already identifies a different archive.");
    }

    private static bool IsSha256(string? value) => value is { Length: 64 }
        && value.All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');

    private static string[] NormalizeProfiles(IReadOnlyList<string>? profiles)
    {
        if (profiles is null || profiles.Any(name => !IsSelectionName(name)))
            throw Invalid("pack_deployment_profile_invalid", "Each enabled Pack profile must name one declared profile.");
        var names = profiles.Order(StringComparer.Ordinal).Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length != profiles.Count)
            throw Invalid("pack_deployment_profile_duplicate", "A Pack profile cannot be enabled twice in one application.");
        return names;
    }

    private static bool IsSelectionName(string? name) => !string.IsNullOrWhiteSpace(name) && name == name.Trim()
        && name is not ("." or "..") && !name.Any(character => char.IsControl(character) || character is '/' or '\\');

    private static ScopedResourceAddress Address(ResourceScopeRef target, PackIdentity identity)
    {
        RequireWorkspace(target);
        if (string.IsNullOrWhiteSpace(identity.Publisher) || string.IsNullOrWhiteSpace(identity.Name)
            || identity.Publisher.Length > 60 || identity.Name.Length > 60)
            throw Invalid("pack_deployment_identity_invalid", "An exact Pack publisher and name are required.");
        return new(target, ResourceNamespace.Default, PackDeploymentResource.ResourceKind, identity.ResourceName);
    }

    private static void RequireWorkspace(ResourceScopeRef target)
    {
        if (target.Kind != ResourceScopeKind.Workspace)
            throw new ResourceScopePolicyException("Choose an exact Workspace for the Pack deployment.");
    }

    private static PackValidationException Invalid(string code, string message) => new(code, message);
}
