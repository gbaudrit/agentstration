using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Security.Contracts;

namespace Agentstration.Extensions.Aep;

public sealed class AepEnrollmentException(string code, string message, int statusCode = 422) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public interface IAepEnrollmentAnnouncementProvisioner
{
    AepEnrollmentMethod Method { get; }
    Task ValidateAsync(AepEnrollmentAnnouncement announcement, AepEnrollmentProof? proof, CancellationToken cancellationToken);
    Task<string> ProvisionAsync(AepEnrollmentAnnouncement announcement, ResourceScopeRef targetScopeRef, bool automatic, CancellationToken cancellationToken);
}

public interface IAepProvisionalCatalogueCredentialProvider
{
    Task<SecretValue> ReadCatalogueCredentialAsync(AepEnrollmentAnnouncement announcement, CancellationToken cancellationToken);
}

public interface IAepEnrollmentResourceProvisioner
{
    Task ProvisionAsync(
        ExtensionRegistrationResource registration,
        AepManifest? authenticatedManifest,
        CancellationToken cancellationToken);
}

public sealed partial class AepEnrollmentService(
    IResourceStore store,
    IAuthorizationService authorization,
    IPlatformAuthorizationService platformAuthorization,
    ResourceScopeOperationService scopeOperations,
    IEnumerable<ISecretVaultProvider> vaultProviders,
    IHttpClientFactory httpClients,
    AepTransportSecurityOptions transportOptions,
    ICurrentRequestContext requestContext,
    ISecurityAuditWriter audit,
    AepEnrollmentSettingsService enrollmentSettings,
    IEnumerable<IAepEnrollmentAnnouncementProvisioner> announcementProvisioners,
    IEnumerable<IAepEnrollmentResourceProvisioner> resourceProvisioners,
    TimeProvider timeProvider, ISecretResolver? secretResolver = null, AepDescriptorDiscovery? descriptorDiscovery = null)
{
    public const int MaximumAttempts = 5;
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromSeconds(60);
    private const string VaultName = "aep-enrollment-vault";

    public Task<AepEnrollmentAnnouncementResponse> AnnounceAsync(AepEnrollmentAnnouncement announcement, CancellationToken cancellationToken) =>
        AnnounceAsync(announcement, null, cancellationToken);

    public async Task<AepEnrollmentAnnouncementResponse> AnnounceAsync(
        AepEnrollmentAnnouncement announcement,
        AepEnrollmentProof? proof,
        CancellationToken cancellationToken)
    {
        await EnsureEnrollmentModeEnabledAsync(announcement.Method, cancellationToken);
        using var scopeContext = RequestScopes().PushSystem();
        ValidateAnnouncement(announcement);
        if (announcement.Method == AepEnrollmentMethod.SharedKeyFile)
            await ValidateAnnouncementProofAsync(announcement, proof, cancellationToken);
        var scope = ResourceScopeRef.Instance;
        var name = announcement.InstanceId.ToString("N");
        var existing = await store.GetExactAsync<AepEnrollmentRequestResource>(Address(scope, name), cancellationToken);
        if (existing is not null)
        {
            var definition = existing.Value.Definition;
            if (!string.Equals(definition.ExtensionId, announcement.Extension.Id, StringComparison.Ordinal)
                || definition.Endpoint != Normalize(announcement.Endpoint)
                || definition.PairingUri != NormalizeOptional(announcement.PairingUri)
                || definition.EnrollmentMode != EnrollmentMode(announcement.Method))
                throw new AepEnrollmentException("instance_mismatch", "The extension instance is already bound to another enrollment request.", 409);
            if (definition.State == AepEnrollmentState.Pending && definition.TargetScopeRef is null
                && definition.SupportsProvisionalCatalogue != announcement.SupportsProvisionalCatalogue)
            {
                try { _ = await UpdateAsync(existing, definition with { SupportsProvisionalCatalogue = announcement.SupportsProvisionalCatalogue }, cancellationToken); }
                catch (ResourceConcurrencyException) { return await AnnounceAsync(announcement, proof, cancellationToken); }
            }
            return new(announcement.InstanceId, State(definition.State));
        }

        var now = timeProvider.GetUtcNow();
        var initialState = AepEnrollmentState.Pending;
        var resource = new AepEnrollmentRequestResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.AepEnrollmentRequest,
            Metadata = new ResourceMetadata { Name = name },
            ScopeRef = scope,
            Generation = 1,
            Status = Succeeded(),
            Definition = new AepEnrollmentRequestProperties
            {
                InstanceId = announcement.InstanceId,
                ExtensionId = announcement.Extension.Id.Trim(),
                ExtensionName = announcement.Extension.Name.Trim(),
                ExtensionVersion = announcement.Extension.Version.Trim(),
                Endpoint = Normalize(announcement.Endpoint),
                PairingUri = NormalizeOptional(announcement.PairingUri),
                EnrollmentMode = EnrollmentMode(announcement.Method),
                SupportsProvisionalCatalogue = announcement.SupportsProvisionalCatalogue,
                State = initialState,
                AnnouncedAt = now,
                Outcome = null
            }
        };
        try { _ = await store.PutExactAsync(scope, resource, null, true, cancellationToken); }
        catch (ResourceConcurrencyException)
        {
            // A simultaneous restart announced the same deterministic instance.
            return await AnnounceAsync(announcement, proof, cancellationToken);
        }
        await AuditAsync(SecurityAuditActions.AepEnrollmentAnnounced, resource, null, cancellationToken);
        return new(announcement.InstanceId, State(initialState));
    }

    public async Task<StoredResource<AepEnrollmentRequestResource>> GetSavedExactAsync(RequestContext context, ResourceScopeRef owner, ResourceNamespace ns, Guid requestId, CancellationToken token)
    {
        using var scopeContext = PushFallbackContext(context);
        await AuthorizeAsync(context, token);
        if (owner != ResourceScopeRef.Instance || !ns.IsDefault || requestId == Guid.Empty)
            throw new AepEnrollmentException("request_not_found", "The enrollment request was not found.", 404);
        var saved = await GetVisibleAsync(context, requestId, token);
        return saved with { Value = Sanitize(saved.Value) };
    }

    public async Task<IReadOnlyList<AepEnrollmentRequestResource>> ListAsync(RequestContext context, CancellationToken cancellationToken)
    {
        using var scopeContext = PushFallbackContext(context);
        await AuthorizeAsync(context, cancellationToken);
        var isPlatformAdministrator = await platformAuthorization.IsPlatformAdministratorAsync(context.PrincipalId, cancellationToken);
        return (await store.ListExactAsync<AepEnrollmentRequestResource>(
            ResourceScopeRef.Instance, ExtensionKinds.AepEnrollmentRequest, 0, 200, cancellationToken))
            .Select(value => Sanitize(value.Value))
            .Where(value => value.Definition.TargetScopeRef is null
                ? isPlatformAdministrator
                : IsVisibleFrom(value.Definition.TargetScopeRef, context))
            .OrderByDescending(value => value.Definition.AnnouncedAt)
            .ToArray();
    }

    public Task AssignAsync(
        RequestContext context,
        Guid requestId,
        ResourceScopeRef targetScopeRef,
        CancellationToken cancellationToken) => AssignAsync(context, requestId, targetScopeRef, DefaultProvisioningState, cancellationToken);

    public Task AssignEnrollmentOnlyAsync(
        RequestContext context,
        Guid requestId,
        ResourceScopeRef targetScopeRef,
        CancellationToken cancellationToken) => AssignAsync(context, requestId, targetScopeRef,
            AepEnrollmentProvisioningState.NotRequested, cancellationToken);

    private async Task AssignAsync(
        RequestContext context,
        Guid requestId,
        ResourceScopeRef targetScopeRef,
        AepEnrollmentProvisioningState? provisioningState,
        CancellationToken cancellationToken)
    {
        using var scopeContext = PushFallbackContext(context);
        StoredResource<AepEnrollmentRequestResource> stored;
        using (RequestScopes().PushInstance(context))
            stored = await GetAsync(requestId, cancellationToken);
        if (!await platformAuthorization.IsPlatformAdministratorAsync(context.PrincipalId, cancellationToken))
            throw new ResourceScopeAccessDeniedException(ResourceScopeRef.Instance);
        if (stored.Value.Definition.TargetScopeRef is { } existing)
        {
            if (existing != targetScopeRef && stored.Value.Definition.State != AepEnrollmentState.Unpaired)
                throw new AepEnrollmentException("scope_already_assigned", "The enrollment request is already assigned to another scope.", 409);
            if (stored.Value.Definition.State != AepEnrollmentState.Unpaired)
            {
                if ((stored.Value.Definition.ProvisioningState ?? DefaultProvisioningState) != provisioningState)
                    throw new AepEnrollmentException("enrollment_intent_conflict", "The enrollment request already has a different provisioning intent.", 409);
                if (stored.Value.Definition.State != AepEnrollmentState.Verifying
                    || stored.Value.Definition.ManualAssignmentLeaseExpiresAt is not { } lease || lease > timeProvider.GetUtcNow())
                    return;
            }
        }
        await AssignCoreAsync(stored, targetScopeRef,
            targetScopeRef.Kind == ResourceScopeKind.Instance ? null : context.TenantId, false, provisioningState, cancellationToken);
    }

    public async Task AssignAutomaticallyAsync(
        Guid requestId,
        AutomaticEnrollmentTarget target,
        CancellationToken cancellationToken)
    {
        if (requestContext.AccessMode != ControlPlaneAccessMode.System)
            throw new ResourceScopeAccessDeniedException(ResourceScopeRef.Instance);
        await EnsureEnrollmentModeEnabledAsync(AepEnrollmentMethod.SharedKeyFile, cancellationToken);
        var stored = await GetAsync(requestId, cancellationToken);
        var definition = stored.Value.Definition;
        if (definition.EnrollmentMode != AepEnrollmentMode.SharedKeyFile) return;
        var newCandidate = definition.State == AepEnrollmentState.Pending && definition.TargetScopeRef is null;
        var retry = definition.AutomaticEnrollmentPolicy is not null
            && definition.TargetScopeRef == target.ScopeRef
            && (definition.State == AepEnrollmentState.VerificationFailed
                || (definition.State == AepEnrollmentState.Verifying
                    && definition.AutomaticEnrollmentLeaseExpiresAt <= timeProvider.GetUtcNow()));
        if (!newCandidate && !retry) return;
        // Claim the exact request before making external calls. The expiring lease permits
        // recovery after process termination while ETag fencing excludes competing assigners.
        stored = await UpdateAsync(stored, definition with
        {
            TargetScopeRef = target.ScopeRef,
            TargetTenantId = target.TenantId,
            AutomaticEnrollmentPolicy = target.PolicyName,
            AutomaticEnrollmentLeaseExpiresAt = timeProvider.GetUtcNow().AddMinutes(5),
            State = AepEnrollmentState.Verifying
        }, cancellationToken);
        try
        {
            await AssignCoreAsync(stored, target.ScopeRef, target.TenantId, true, DefaultProvisioningState, cancellationToken);
            await AuditAsync(SecurityAuditActions.AepEnrollmentAvailable, stored.Value, "automatic_assignment", cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // AssignCoreAsync records contribution failures itself. Other failures may
            // happen before registration creation and must remain safely retryable too.
            var failureCode = exception is AepEnrollmentException enrollmentException
                ? enrollmentException.Code : "automatic_assignment_failed";
            var current = await GetAsync(requestId, cancellationToken);
            if (current.Value.Definition.State == AepEnrollmentState.Verifying && current.ETag == stored.ETag)
                _ = await UpdateAsync(current, current.Value.Definition with
                {
                    State = AepEnrollmentState.VerificationFailed,
                    AutomaticEnrollmentLeaseExpiresAt = null,
                    Outcome = failureCode
                }, cancellationToken);
            await AuditAsync(SecurityAuditActions.AepEnrollmentFailed, stored.Value, failureCode,
                cancellationToken, SecurityAuditOutcome.Failed);
            if (exception is AepEnrollmentException) throw;
            throw new AepEnrollmentException("automatic_assignment_failed", "Automatic AEP enrollment could not complete.", 502);
        }
    }

    private AepEnrollmentProvisioningState? DefaultProvisioningState => resourceProvisioners.Any()
        ? null : AepEnrollmentProvisioningState.NotRequested;

    private async Task AssignCoreAsync(
        StoredResource<AepEnrollmentRequestResource> stored,
        ResourceScopeRef targetScopeRef,
        Guid? targetTenantId,
        bool automatic,
        AepEnrollmentProvisioningState? provisioningState,
        CancellationToken cancellationToken)
    {
        var original = stored.Value.Definition;
        var registrationName = await scopeOperations.WriteAsync(ExtensionKinds.ExtensionRegistration, targetScopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            if (original.EnrollmentMode != AepEnrollmentMode.SharedKeyFile) return null;
            if (!automatic)
            {
                stored = await UpdateAsync(stored, original with
                {
                    TargetScopeRef = targetScopeRef,
                    TargetTenantId = targetTenantId,
                    ProvisioningState = provisioningState,
                    State = AepEnrollmentState.Verifying,
                    ManualAssignmentLeaseExpiresAt = timeProvider.GetUtcNow().AddMinutes(5)
                }, token);
            }
            try { return await ProvisionAnnouncementAsync(Announcement(original), targetScopeRef, automatic, token); }
            catch
            {
                if (!automatic)
                {
                    try { _ = await UpdateAsync(stored, original, CancellationToken.None); }
                    catch (ResourceConcurrencyException) { }
                }
                throw;
            }
        }, cancellationToken);
        if (registrationName is not null && provisioningState is null)
        {
            try
            {
                await ProvisionResourcesAsync(targetScopeRef, registrationName, null, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                using var failureScope = RequestScopes().PushSystem();
                _ = await UpdateAsync(stored, stored.Value.Definition with
                {
                    TargetScopeRef = targetScopeRef,
                    TargetTenantId = targetTenantId,
                    RegistrationName = registrationName,
                    State = AepEnrollmentState.VerificationFailed,
                    AutomaticEnrollmentLeaseExpiresAt = null,
                    ManualAssignmentLeaseExpiresAt = null,
                    Outcome = "resource_provisioning_failed"
                }, cancellationToken);
                throw new AepEnrollmentException("resource_provisioning_failed", "The extension resources could not be provisioned.", 502);
            }
        }
        var definition = stored.Value.Definition with
        {
            TargetScopeRef = targetScopeRef,
            TargetTenantId = targetTenantId,
            RegistrationName = registrationName,
            State = registrationName is null ? stored.Value.Definition.State : AepEnrollmentState.Available,
            ProvisioningState = provisioningState,
            AutomaticEnrollmentLeaseExpiresAt = null,
            ManualAssignmentLeaseExpiresAt = null,
            Outcome = registrationName is null ? stored.Value.Definition.Outcome : "available"
        };
        using var systemScope = RequestScopes().PushSystem();
        _ = await UpdateAsync(stored, definition, cancellationToken);
    }

    public async Task<AepPairingCodeResult> RotateAsync(RequestContext context, Guid requestId, CancellationToken cancellationToken)
    {
        await EnsurePairingCodeEnabledAsync(cancellationToken);
        using var scopeContext = PushFallbackContext(context);
        await AuthorizeAsync(context, cancellationToken);
        var stored = await GetAssignedAsync(context, requestId, cancellationToken);
        if (stored.Value.Definition.ProvisionalStageId is { } stageId)
            _ = GetProvisionalSession(stageId, context.PrincipalId, requestId);
        if (stored.Value.Definition.State is AepEnrollmentState.Available or AepEnrollmentState.CredentialIssued
            or AepEnrollmentState.Verifying or AepEnrollmentState.ProvisionalCatalogue)
            throw new AepEnrollmentException("already_consumed", "The enrollment request has already consumed a code.", 409);
        if (stored.Value.Definition.State is AepEnrollmentState.Rejected or AepEnrollmentState.Cancelled)
            throw new AepEnrollmentException("request_closed", "The enrollment request is closed.", 409);
        var code = RandomNumberGenerator.GetInt32(100_000_000, 1_000_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var salt = RandomNumberGenerator.GetBytes(16);
        var expires = timeProvider.GetUtcNow().Add(CodeLifetime);
        var definition = stored.Value.Definition with
        {
            State = AepEnrollmentState.CodeIssued,
            CodeIssuedAt = timeProvider.GetUtcNow(),
            CodeExpiresAt = expires,
            AttemptCount = 0,
            CodeSalt = Convert.ToBase64String(salt),
            CodeDigest = Digest(code, salt),
            Outcome = null
        };
        CryptographicOperations.ZeroMemory(salt);
        _ = await UpdateAsync(stored, definition, cancellationToken);
        await AuditAsync(SecurityAuditActions.AepPairingCodeIssued, stored.Value, null, cancellationToken);
        return new(requestId, code, expires);
    }

    public async Task CloseAsync(RequestContext context, Guid requestId, AepEnrollmentState state, CancellationToken cancellationToken)
    {
        using var scopeContext = PushFallbackContext(context);
        await AuthorizeAsync(context, cancellationToken);
        if (state is not (AepEnrollmentState.Rejected or AepEnrollmentState.Cancelled))
            throw new ArgumentOutOfRangeException(nameof(state));
        var stored = await GetVisibleAsync(context, requestId, cancellationToken);
        if (stored.Value.Definition.State is AepEnrollmentState.Available or AepEnrollmentState.CredentialIssued or AepEnrollmentState.Verifying)
            throw new AepEnrollmentException("already_consumed", "The enrollment request has already consumed a code.", 409);
        _ = await UpdateAsync(stored, stored.Value.Definition with
        {
            State = state,
            CodeSalt = null,
            CodeDigest = null,
            ProvisionalStageId = null,
            ProvisionalActorId = null,
            ProvisioningState = stored.Value.Definition.ProvisionalStageId is null
                ? stored.Value.Definition.ProvisioningState : AepEnrollmentProvisioningState.NotRequested,
            Outcome = State(state)
        }, cancellationToken);
        if (stored.Value.Definition.ProvisionalStageId is { } stageId)
            RemoveProvisionalSession(stageId);
        await AuditAsync(
            state == AepEnrollmentState.Rejected ? SecurityAuditActions.AepEnrollmentRejected : SecurityAuditActions.AepEnrollmentCancelled,
            stored.Value,
            null,
            cancellationToken);
    }

    public async Task<AepEnrollmentCredential> ClaimAsync(AepEnrollmentClaim claim, CancellationToken cancellationToken)
    {
        await EnsurePairingCodeEnabledAsync(cancellationToken);
        using var scopeContext = RequestScopes().PushSystem();
        var stored = await GetPairingClaimAsync(claim, cancellationToken);
        var definition = stored.Value.Definition;
        if (definition.ProvisionalStageId is not null)
            throw new AepEnrollmentException(AepEnrollmentProtocol.CatalogueClaimRequiredCode, "This pairing code authorizes provisional catalogue access.", 409);
        await ValidatePairingCodeAsync(stored, claim.Code, cancellationToken);

        var clientId = $"agentstration:{TargetScope(definition).Value}:{claim.InstanceId:D}";
        var accessToken = GenerateToken();
        var completion = GenerateToken();
        var completionDigest = Sha256(completion);
        var consumed = definition with
        {
            State = AepEnrollmentState.CredentialIssued,
            CodeSalt = null,
            CodeDigest = null,
            CompletionDigest = completionDigest,
            Outcome = null
        };
        try { stored = await UpdateAsync(stored, consumed, cancellationToken); }
        catch (ResourceConcurrencyException) { throw new AepEnrollmentException("code_consumed", "The pairing code was already consumed.", 409); }
        try
        {
            var names = await PersistCredentialAndRegistrationAsync(stored.Value, accessToken, cancellationToken);
            _ = await UpdateAsync(stored, consumed with { CredentialSecretName = names.Secret, RegistrationName = names.Registration }, cancellationToken);
            await AuditAsync(SecurityAuditActions.AepCredentialIssued, stored.Value, null, cancellationToken);
            return new(clientId, accessToken, completion);
        }
        catch
        {
            try { _ = await UpdateAsync(stored, consumed with { State = AepEnrollmentState.VerificationFailed, Outcome = "credential_persistence_failed" }, cancellationToken); }
            catch (ResourceConcurrencyException) { }
            throw;
        }
    }

    private async Task<StoredResource<AepEnrollmentRequestResource>> GetPairingClaimAsync(AepEnrollmentClaim claim, CancellationToken cancellationToken)
    {
        if (claim.RequestId == Guid.Empty || claim.InstanceId != claim.RequestId
            || string.IsNullOrWhiteSpace(claim.Code) || claim.Code.Length > 64)
            throw new AepEnrollmentException("invalid_claim", "The enrollment claim is invalid.");
        var stored = await GetAsync(claim.RequestId, cancellationToken);
        var definition = stored.Value.Definition;
        _ = TargetScope(definition);
        if (definition.InstanceId != claim.InstanceId || definition.EnrollmentMode != AepEnrollmentMode.PairingCode)
            throw new AepEnrollmentException("request_mismatch", "The code is not bound to this extension instance.", 409);
        return stored;
    }

    private async Task ValidatePairingCodeAsync(StoredResource<AepEnrollmentRequestResource> stored, string code, CancellationToken cancellationToken)
    {
        var definition = stored.Value.Definition;
        if (definition.State != AepEnrollmentState.CodeIssued || definition.CodeExpiresAt is null
            || string.IsNullOrWhiteSpace(definition.CodeSalt) || string.IsNullOrWhiteSpace(definition.CodeDigest))
            throw new AepEnrollmentException(ClosedCode(definition.State), "The pairing code is not active.", 409);
        if (timeProvider.GetUtcNow() >= definition.CodeExpiresAt)
        {
            _ = await UpdateAsync(stored, definition with { State = AepEnrollmentState.Expired, CodeSalt = null, CodeDigest = null, Outcome = "expired" }, cancellationToken);
            throw new AepEnrollmentException("code_expired", "The pairing code has expired.", 410);
        }
        var salt = Convert.FromBase64String(definition.CodeSalt);
        var matches = FixedEquals(definition.CodeDigest, Digest(code, salt));
        CryptographicOperations.ZeroMemory(salt);
        if (matches) return;

        var attempts = checked(definition.AttemptCount + 1);
        var exhausted = attempts >= MaximumAttempts;
        _ = await UpdateAsync(stored, definition with
        {
            AttemptCount = attempts,
            State = exhausted ? AepEnrollmentState.AttemptsExceeded : definition.State,
            CodeSalt = exhausted ? null : definition.CodeSalt,
            CodeDigest = exhausted ? null : definition.CodeDigest,
            Outcome = exhausted ? "attempts_exceeded" : null
        }, cancellationToken);
        throw new AepEnrollmentException(exhausted ? "attempts_exceeded" : "code_invalid", "The pairing code is invalid.", exhausted ? 429 : 422);
    }

    public async Task<AepEnrollmentReadyResponse> ReadyAsync(AepEnrollmentReady ready, CancellationToken cancellationToken)
    {
        await EnsurePairingCodeEnabledAsync(cancellationToken);
        using var scopeContext = RequestScopes().PushSystem();
        var stored = await GetAsync(ready.RequestId, cancellationToken);
        var definition = stored.Value.Definition;
        if (definition.InstanceId != ready.InstanceId || definition.State != AepEnrollmentState.CredentialIssued
            || string.IsNullOrWhiteSpace(definition.CompletionDigest) || !FixedEquals(definition.CompletionDigest, Sha256(ready.CompletionToken)))
            throw new AepEnrollmentException("completion_invalid", "The enrollment completion proof is invalid.", 409);
        stored = await UpdateAsync(stored, definition with { State = AepEnrollmentState.Verifying }, cancellationToken);
        try
        {
            var token = await ReadTokenAsync(stored.Value, cancellationToken);
            using var http = httpClients.CreateClient("agentstration-aep");
            http.BaseAddress = definition.Endpoint;
            var manifest = await new AepClient(http, new StaticAepAccessTokenProvider(token), transportOptions, definition.ExtensionId, descriptorDiscovery)
                .GetManifestAsync(cancellationToken);
            if (definition.ProvisioningState is null && resourceProvisioners.Any())
            {
                try
                {
                    await ProvisionResourcesAsync(stored.Value, manifest, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    throw new AepEnrollmentException("resource_provisioning_failed", "The extension resources could not be provisioned.", 502);
                }
            }
            _ = await UpdateAsync(stored, definition with
            {
                State = AepEnrollmentState.Available,
                CompletionDigest = null,
                ProvisioningState = definition.ProvisioningState ?? DefaultProvisioningState,
                Outcome = "available"
            }, cancellationToken);
            await AuditAsync(SecurityAuditActions.AepEnrollmentAvailable, stored.Value, null, cancellationToken);
            return new("available");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var failureCode = exception is AepEnrollmentException enrollmentException
                ? enrollmentException.Code
                : "verification_failed";
            try { _ = await UpdateAsync(stored, definition with { State = AepEnrollmentState.VerificationFailed, CompletionDigest = null, Outcome = failureCode }, cancellationToken); }
            catch (ResourceConcurrencyException) { }
            await AuditAsync(SecurityAuditActions.AepEnrollmentFailed, stored.Value, failureCode, cancellationToken, SecurityAuditOutcome.Failed);
            if (exception is AepEnrollmentException) throw;
            throw new AepEnrollmentException("verification_failed", "The authenticated extension manifest could not be verified.", 502);
        }
    }

    public async Task<AepCredentialLifecycleResponse> RotateCredentialAsync(RequestContext context, Guid requestId, CancellationToken cancellationToken)
    {
        using var scopeContext = PushFallbackContext(context);
        await AuthorizeAsync(context, cancellationToken);
        var stored = await GetAssignedAsync(context, requestId, cancellationToken);
        if (stored.Value.Definition.State != AepEnrollmentState.Available)
            throw new AepEnrollmentException("credential_not_active", "The enrollment credential is not active.", 409);
        stored = await UpdateAsync(stored, stored.Value.Definition with { State = AepEnrollmentState.Verifying, Outcome = "rotation_pending" }, cancellationToken);
        var oldToken = await ReadTokenAsync(stored.Value, cancellationToken);
        var newToken = GenerateToken();
        try
        {
            await SendLifecycleAsync(stored.Value, AepEnrollmentProtocol.CredentialRotationPath, oldToken,
                new AepCredentialRotation(stored.Value.Definition.InstanceId,
                    $"agentstration:{TargetScope(stored.Value.Definition).Value}:{stored.Value.Definition.InstanceId:D}", newToken), cancellationToken);
            await WriteTokenAsync(stored.Value, newToken, cancellationToken);
            await VerifyAsync(stored.Value, newToken, cancellationToken);
            await SendLifecycleAsync(stored.Value, AepEnrollmentProtocol.PreviousCredentialRevocationPath, newToken, null, cancellationToken);
            _ = await UpdateAsync(stored, stored.Value.Definition with { State = AepEnrollmentState.Available, Outcome = "credential_rotated" }, cancellationToken);
            await AuditAsync(SecurityAuditActions.AepCredentialRotated, stored.Value, null, cancellationToken);
            return new("rotated");
        }
        catch (AepEnrollmentException exception)
        {
            try { _ = await UpdateAsync(stored, stored.Value.Definition with { State = AepEnrollmentState.VerificationFailed, Outcome = exception.Code }, cancellationToken); }
            catch (ResourceConcurrencyException) { }
            await AuditAsync(SecurityAuditActions.AepEnrollmentFailed, stored.Value, exception.Code, cancellationToken, SecurityAuditOutcome.Failed);
            throw;
        }
    }

    public async Task RevokeCredentialAsync(RequestContext context, Guid requestId, CancellationToken cancellationToken)
    {
        using var scopeContext = PushFallbackContext(context);
        await AuthorizeAsync(context, cancellationToken);
        var stored = await GetAssignedAsync(context, requestId, cancellationToken);
        if (stored.Value.Definition.State == AepEnrollmentState.Revoked) return;
        if (stored.Value.Definition.State is not (AepEnrollmentState.Available or AepEnrollmentState.Disabled or AepEnrollmentState.VerificationFailed))
            throw new AepEnrollmentException("credential_not_active", "The enrollment credential is not active.", 409);
        var token = await ReadTokenAsync(stored.Value, cancellationToken);
        await SendLifecycleAsync(stored.Value, AepEnrollmentProtocol.CredentialRevocationPath, token, null, cancellationToken);
        await DeleteTokenAndDisableRegistrationAsync(stored.Value, cancellationToken);
        _ = await UpdateAsync(stored, stored.Value.Definition with { State = AepEnrollmentState.Revoked, Outcome = "credential_revoked" }, cancellationToken);
        await AuditAsync(SecurityAuditActions.AepCredentialRevoked, stored.Value, null, cancellationToken);
    }

    public async Task UnenrollAsync(RequestContext context, Guid requestId, CancellationToken cancellationToken)
    {
        using var scopeContext = PushFallbackContext(context);
        await AuthorizeAsync(context, cancellationToken);
        var stored = await GetAssignedAsync(context, requestId, cancellationToken);
        if (stored.Value.Definition.State == AepEnrollmentState.Unpaired) return;
        if (stored.Value.Definition.State is not (AepEnrollmentState.Available
            or AepEnrollmentState.Disabled
            or AepEnrollmentState.VerificationFailed
            or AepEnrollmentState.Unenrolling))
            throw new AepEnrollmentException("enrollment_not_active", "The extension enrollment cannot be reset from its current state.", 409);

        if (stored.Value.Definition.State != AepEnrollmentState.Unenrolling)
        {
            stored = await UpdateAsync(stored, stored.Value.Definition with
            {
                State = AepEnrollmentState.Unenrolling,
                Outcome = "unenrollment_started"
            }, cancellationToken);
        }

        if (stored.Value.Definition.EnrollmentMode == AepEnrollmentMode.PairingCode
            && !string.Equals(stored.Value.Definition.Outcome, "extension_unenrolled", StringComparison.Ordinal))
        {
            var token = await ReadTokenAsync(stored.Value, cancellationToken);
            await SendLifecycleAsync(stored.Value, AepEnrollmentProtocol.UnenrollmentPath, token, null, cancellationToken);
            stored = await UpdateAsync(stored, stored.Value.Definition with { Outcome = "extension_unenrolled" }, cancellationToken);
        }

        if (stored.Value.Definition.EnrollmentMode == AepEnrollmentMode.PairingCode)
            await DeleteTokenAndDisableRegistrationAsync(stored.Value, cancellationToken);
        else
            await DisableRegistrationAsync(stored.Value, cancellationToken);

        _ = await UpdateAsync(stored, stored.Value.Definition with
        {
            State = AepEnrollmentState.Unpaired,
            CodeIssuedAt = null,
            CodeExpiresAt = null,
            AttemptCount = 0,
            CodeSalt = null,
            CodeDigest = null,
            CompletionDigest = null,
            ProvisioningState = null,
            Outcome = "unenrolled"
        }, cancellationToken);
        await AuditAsync(SecurityAuditActions.AepEnrollmentUnenrolled, stored.Value, null, cancellationToken);
    }

    private async Task<(string Secret, string Registration)> PersistCredentialAndRegistrationAsync(AepEnrollmentRequestResource request, string token, CancellationToken cancellationToken)
    {
        var scope = TargetScope(request.Definition);
        var provider = vaultProviders.Single(value => string.Equals(value.ProviderType, "local", StringComparison.OrdinalIgnoreCase));
        var vaultAddress = ResourceAddress.Create(ResourceNamespace.Default, SecretResourceKinds.Vault, VaultName);
        var vaultContext = new SecretVaultContext(scope, vaultAddress, new Dictionary<string, System.Text.Json.JsonElement>());
        if (provider is ISecretVaultInitializer initializer) _ = await initializer.InitializeAsync(vaultContext, cancellationToken);
        var existingVault = await store.GetExactAsync<VaultResource>(ScopedResourceAddress.Create(scope, ResourceNamespace.Default, SecretResourceKinds.Vault, VaultName), cancellationToken);
        if (existingVault is null)
        {
            _ = await store.PutExactAsync(scope, new VaultResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SecretResourceKinds.Vault,
                Metadata = new ResourceMetadata { Name = VaultName },
                ScopeRef = scope,
                Generation = 1,
                Status = Succeeded(),
                Definition = new VaultProperties { DisplayName = "AEP enrollment credentials", ProviderType = "local" }
            }, null, true, cancellationToken);
        }
        var secretName = $"aep-{request.Definition.InstanceId:N}";
        var secretAddress = ScopedResourceAddress.Create(scope, ResourceNamespace.Default, SecretResourceKinds.Secret, secretName);
        if (await store.GetExactAsync<SecretResource>(secretAddress, cancellationToken) is null)
        {
            _ = await store.PutExactAsync(scope, new SecretResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SecretResourceKinds.Secret,
                Metadata = new ResourceMetadata { Name = secretName },
                ScopeRef = scope,
                Generation = 1,
                Status = Succeeded(),
                Definition = new SecretProperties
                {
                    DisplayName = $"{request.Definition.ExtensionName} AEP credential",
                    Vault = new ResourceReference(VaultName, scope, ResourceNamespace.Default),
                    Key = secretName
                }
            }, null, true, cancellationToken);
        }
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        try
        {
            using var value = new SecretValue(tokenBytes);
            await provider.SetAsync(vaultContext, secretName, value, cancellationToken);
        }
        finally { CryptographicOperations.ZeroMemory(tokenBytes); }
        var registrationName = $"paired-{request.Definition.InstanceId:N}";
        var registrationAddress = ScopedResourceAddress.Create(scope, ResourceNamespace.Default, ExtensionKinds.ExtensionRegistration, registrationName);
        var registrationDefinition = new ExtensionRegistrationProperties
        {
            DisplayName = request.Definition.ExtensionName,
            Endpoint = request.Definition.Endpoint,
            ExpectedExtensionId = request.Definition.ExtensionId,
            Source = ExtensionRegistrationSource.Manual,
            AuthenticationMode = AepTransportAuthenticationMode.StaticBearer,
            EnrollmentMode = AepEnrollmentMode.PairingCode,
            Credential = new ResourceReference(secretName, scope, ResourceNamespace.Default)
        };
        var existingRegistration = await store.GetExactAsync<ExtensionRegistrationResource>(registrationAddress, cancellationToken);
        if (existingRegistration is null)
        {
            _ = await store.PutExactAsync(scope, new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                Metadata = new ResourceMetadata { Name = registrationName },
                ScopeRef = scope,
                Generation = 1,
                Status = Succeeded(),
                Definition = registrationDefinition
            }, null, true, cancellationToken);
        }
        else if (existingRegistration.Value.Definition != registrationDefinition)
        {
            _ = await store.PutExactAsync(scope, existingRegistration.Value with
            {
                Generation = checked(existingRegistration.Value.Generation + 1),
                Status = Succeeded(),
                Definition = registrationDefinition
            }, existingRegistration.ETag, false, cancellationToken);
        }
        return (secretName, registrationName);
    }

    private async Task<string> ReadTokenAsync(AepEnrollmentRequestResource request, CancellationToken cancellationToken)
    {
        var scope = TargetScope(request.Definition);
        var provider = vaultProviders.Single(value => string.Equals(value.ProviderType, "local", StringComparison.OrdinalIgnoreCase));
        var secretName = request.Definition.CredentialSecretName
            ?? throw new InvalidOperationException("The enrollment credential reference is unavailable.");
        using var value = await provider.GetAsync(new SecretVaultContext(
            scope,
            ResourceAddress.Create(ResourceNamespace.Default, SecretResourceKinds.Vault, VaultName),
            new Dictionary<string, System.Text.Json.JsonElement>()), secretName, cancellationToken)
            ?? throw new InvalidOperationException("The enrollment credential is unavailable.");
        return Encoding.UTF8.GetString(value.AccessValue().Span);
    }

    private async Task WriteTokenAsync(AepEnrollmentRequestResource request, string token, CancellationToken cancellationToken)
    {
        var provider = EnrollmentVaultProvider();
        var tokenBytes = Encoding.UTF8.GetBytes(token);
        try
        {
            using var value = new SecretValue(tokenBytes);
            await provider.SetAsync(EnrollmentVaultContext(request), CredentialName(request), value, cancellationToken);
        }
        finally { CryptographicOperations.ZeroMemory(tokenBytes); }
    }

    private async Task DeleteTokenAndDisableRegistrationAsync(AepEnrollmentRequestResource request, CancellationToken cancellationToken)
    {
        await EnrollmentVaultProvider().DeleteAsync(EnrollmentVaultContext(request), CredentialName(request), cancellationToken);
        await DisableRegistrationAsync(request, cancellationToken);
    }

    private async Task DisableRegistrationAsync(AepEnrollmentRequestResource request, CancellationToken cancellationToken)
    {
        var scope = TargetScope(request.Definition);
        var registrationName = request.Definition.RegistrationName
            ?? throw new InvalidOperationException("The enrollment registration reference is unavailable.");
        await scopeOperations.WriteAsync(
            ExtensionKinds.ExtensionRegistration,
            scope,
            AuthorizationPermissions.ResourcesWrite,
            async token =>
            {
                var address = ScopedResourceAddress.Create(scope, ResourceNamespace.Default, ExtensionKinds.ExtensionRegistration, registrationName);
                var registration = await store.GetExactAsync<ExtensionRegistrationResource>(address, token);
                if (registration is null || !registration.Value.Definition.Enabled) return true;
                _ = await store.PutExactAsync(scope, registration.Value with
                {
                    Generation = checked(registration.Value.Generation + 1),
                    Definition = registration.Value.Definition with { Enabled = false }
                }, registration.ETag, false, token);
                return true;
            },
            cancellationToken);
    }

    private async Task VerifyAsync(AepEnrollmentRequestResource request, string token, CancellationToken cancellationToken)
    {
        using var http = httpClients.CreateClient("agentstration-aep");
        http.BaseAddress = request.Definition.Endpoint;
        try
        {
            _ = await new AepClient(http, new StaticAepAccessTokenProvider(token), transportOptions, request.Definition.ExtensionId, descriptorDiscovery)
                .GetManifestAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new AepEnrollmentException("verification_failed", "The rotated credential could not verify the extension identity.", 502);
        }
    }

    private Task ProvisionResourcesAsync(
        AepEnrollmentRequestResource request,
        AepManifest authenticatedManifest,
        CancellationToken cancellationToken) =>
        ProvisionResourcesAsync(
            TargetScope(request.Definition),
            request.Definition.RegistrationName
                ?? throw new InvalidOperationException("The enrollment registration reference is unavailable."),
            authenticatedManifest,
            cancellationToken);

    private async Task ProvisionResourcesAsync(
        ResourceScopeRef scopeRef,
        string registrationName,
        AepManifest? authenticatedManifest,
        CancellationToken cancellationToken)
    {
        var address = ScopedResourceAddress.Create(
            scopeRef,
            ResourceNamespace.Default,
            ExtensionKinds.ExtensionRegistration,
            registrationName);
        var registration = await store.GetExactAsync<ExtensionRegistrationResource>(address, cancellationToken)
            ?? throw new InvalidOperationException("The enrollment registration is unavailable.");
        if (authenticatedManifest is null && registration.Value.Definition.EnrollmentMode == AepEnrollmentMode.SharedKeyFile
            && resourceProvisioners.Any())
        {
            // Assignment has already authorized the target scope. Resolve the existing registration credential
            // through the Secret boundary, exactly as paired enrollment verifies its authenticated manifest.
            var credential = registration.Value.Definition.Credential
                ?? throw new InvalidOperationException("The enrollment credential reference is unavailable.");
            using var system = RequestScopes().PushSystem();
            using var resolved = await (secretResolver ?? throw new InvalidOperationException("Secret resolution is unavailable."))
                .ResolveAsync(new(credential.Resolve(registration.Value.Namespace, SecretResourceKinds.Secret), credential.ScopeRef ?? scopeRef),
                    new(scopeRef, registration.Value.Address), cancellationToken)
                ?? throw new InvalidOperationException("The enrollment credential is unavailable.");
            var bearer = new UTF8Encoding(false, true).GetString(resolved.Value.AccessValue().Span);
            using var http = httpClients.CreateClient("agentstration-aep");
            http.BaseAddress = registration.Value.Definition.Endpoint;
            authenticatedManifest = await new AepClient(http, new StaticAepAccessTokenProvider(bearer), transportOptions,
                registration.Value.Definition.ExpectedExtensionId, descriptorDiscovery).GetManifestAsync(cancellationToken);
        }
        foreach (var provisioner in resourceProvisioners)
            await provisioner.ProvisionAsync(registration.Value, authenticatedManifest, cancellationToken);
    }

    private async Task SendLifecycleAsync(
        AepEnrollmentRequestResource request,
        string path,
        string token,
        object? body,
        CancellationToken cancellationToken)
    {
        using var http = httpClients.CreateClient("agentstration-aep");
        http.BaseAddress = request.Definition.Endpoint;
        using var message = new HttpRequestMessage(HttpMethod.Post, path);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) message.Content = JsonContent.Create(body, body.GetType(), options: AepProtocol.JsonOptions);
        HttpResponseMessage response;
        try { response = await http.SendAsync(message, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new AepEnrollmentException("extension_unreachable", "The extension enrollment endpoint is unreachable.", 502);
        }
        using (response)
        {
            if (response.IsSuccessStatusCode) return;
            var code = response.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized => "authentication_failed",
                System.Net.HttpStatusCode.Forbidden => "authorization_denied",
                System.Net.HttpStatusCode.NotFound => "protocol_incompatible",
                _ => "extension_unreachable"
            };
            throw new AepEnrollmentException(code, "The extension rejected the credential lifecycle operation.",
                response.StatusCode == System.Net.HttpStatusCode.NotFound ? 409 : 502);
        }
    }

    private ISecretVaultProvider EnrollmentVaultProvider() =>
        vaultProviders.Single(value => string.Equals(value.ProviderType, "local", StringComparison.OrdinalIgnoreCase));

    private static string CredentialName(AepEnrollmentRequestResource request) => request.Definition.CredentialSecretName
        ?? throw new InvalidOperationException("The enrollment credential reference is unavailable.");

    private static SecretVaultContext EnrollmentVaultContext(AepEnrollmentRequestResource request) => new(
        TargetScope(request.Definition),
        ResourceAddress.Create(ResourceNamespace.Default, SecretResourceKinds.Vault, VaultName),
        new Dictionary<string, System.Text.Json.JsonElement>());

    private Task AuditAsync(
        string action,
        AepEnrollmentRequestResource request,
        string? reasonCode,
        CancellationToken cancellationToken,
        SecurityAuditOutcome outcome = SecurityAuditOutcome.Succeeded) => audit.WriteAsync(new(
            action,
            outcome,
            TargetAccountId: request.Definition.InstanceId,
            TenantId: request.Definition.TargetTenantId,
            WorkspaceId: request.Definition.TargetScopeRef?.Kind == ResourceScopeKind.Workspace ? request.Definition.TargetScopeRef.Value.TargetId : null,
            ReasonCode: reasonCode), cancellationToken);

    private async Task AuthorizeAsync(RequestContext context, CancellationToken cancellationToken) =>
        await authorization.EnsurePermissionAsync(context, AuthorizationPermissions.ResourcesWrite, cancellationToken);

    private IRequestContextScopeFactory RequestScopes() => requestContext as IRequestContextScopeFactory
        ?? throw new InvalidOperationException("AEP enrollment requires a mutable Control Plane request context.");

    private IDisposable? PushFallbackContext(RequestContext context) =>
        requestContext.AccessMode == ControlPlaneAccessMode.Unavailable ? RequestScopes().Push(context) : null;

    private async Task EnsurePairingCodeEnabledAsync(CancellationToken cancellationToken)
    {
        if (!await enrollmentSettings.IsEnabledAsync(AepEnrollmentMode.PairingCode, cancellationToken))
            throw new AepEnrollmentException("enrollment_mode_disabled", "Pairing-code enrollment is disabled by the Agentstration enrollment policy.", 403);
    }

    private async Task<StoredResource<AepEnrollmentRequestResource>> GetAsync(Guid requestId, CancellationToken cancellationToken) =>
        await GetExactEnrollmentRequestAsync(requestId, cancellationToken)
        ?? throw new AepEnrollmentException("request_not_found", "The enrollment request was not found.", 404);

    private async Task<StoredResource<AepEnrollmentRequestResource>?> GetExactEnrollmentRequestAsync(
        Guid requestId,
        CancellationToken cancellationToken)
    {
        using var exactScope = requestContext.AccessMode is ControlPlaneAccessMode.System or ControlPlaneAccessMode.Instance
            ? null
            : RequestScopes().PushInstance(requestContext.Current);
        return await store.GetExactAsync<AepEnrollmentRequestResource>(
            Address(ResourceScopeRef.Instance, requestId.ToString("N")), cancellationToken);
    }

    private async Task<StoredResource<AepEnrollmentRequestResource>> GetVisibleAsync(RequestContext context, Guid requestId, CancellationToken cancellationToken)
    {
        var stored = await GetAsync(requestId, cancellationToken);
        var visible = stored.Value.Definition.TargetScopeRef is null
            ? await platformAuthorization.IsPlatformAdministratorAsync(context.PrincipalId, cancellationToken)
            : IsVisibleFrom(stored.Value.Definition.TargetScopeRef, context);
        if (!visible)
            throw new AepEnrollmentException("request_not_found", "The enrollment request was not found.", 404);
        return stored;
    }

    private async Task<StoredResource<AepEnrollmentRequestResource>> GetAssignedAsync(RequestContext context, Guid requestId, CancellationToken cancellationToken)
    {
        var stored = await GetVisibleAsync(context, requestId, cancellationToken);
        if (stored.Value.Definition.TargetScopeRef is not { } targetScopeRef)
            throw new AepEnrollmentException("scope_required", "Select an instance, tenant, or workspace scope before enrolling the extension.", 409);
        await scopeOperations.WriteAsync(
            ExtensionKinds.ExtensionRegistration,
            targetScopeRef,
            AuthorizationPermissions.ResourcesWrite,
            _ => Task.FromResult(true),
            cancellationToken);
        return stored;
    }

    private async Task<StoredResource<AepEnrollmentRequestResource>> UpdateAsync(
        StoredResource<AepEnrollmentRequestResource> stored,
        AepEnrollmentRequestProperties definition,
        CancellationToken cancellationToken)
    {
        using var systemScope = RequestScopes().PushSystem();
        return await store.PutExactAsync(
            ResourceScopeRef.Instance,
            stored.Value with { Definition = definition, Generation = checked(stored.Value.Generation + 1), Status = Succeeded() },
            stored.ETag,
            false,
            cancellationToken);
    }

    private void ValidateAnnouncement(AepEnrollmentAnnouncement announcement)
    {
        if (announcement.InstanceId == Guid.Empty
            || string.IsNullOrWhiteSpace(announcement.Extension.Id) || string.IsNullOrWhiteSpace(announcement.Extension.Name)
            || string.IsNullOrWhiteSpace(announcement.Extension.Version))
            throw new AepEnrollmentException("announcement_invalid", "The enrollment announcement is incomplete.");
        try { AepTransportSecurity.ValidateEndpoint(announcement.Endpoint, transportOptions); }
        catch (AepTransportSecurityException exception) { throw new AepEnrollmentException("endpoint_untrusted", exception.Message); }
        if (announcement.Method == AepEnrollmentMethod.PairingCode
            && (announcement.PairingUri is null || !announcement.PairingUri.IsAbsoluteUri || announcement.PairingUri.UserInfo.Length != 0
                || announcement.PairingUri.Query.Length != 0 || announcement.PairingUri.Fragment.Length != 0
                || !SameOrigin(announcement.Endpoint, announcement.PairingUri)))
            throw new AepEnrollmentException("pairing_origin_mismatch", "The pairing URI must use the exact announced AEP origin and contain no query or fragment.");
        if (announcement.Method == AepEnrollmentMethod.SharedKeyFile && announcement.PairingUri is not null)
            throw new AepEnrollmentException("announcement_invalid", "A SharedKeyFile announcement must not contain a pairing URI.");
    }

    private async Task ValidateAnnouncementProofAsync(
        AepEnrollmentAnnouncement announcement,
        AepEnrollmentProof? proof,
        CancellationToken cancellationToken)
    {
        var provisioner = announcementProvisioners.SingleOrDefault(value => value.Method == announcement.Method)
            ?? throw new AepEnrollmentException("enrollment_mode_unavailable", $"The '{announcement.Method}' enrollment mode is not configured.", 409);
        await provisioner.ValidateAsync(announcement, proof, cancellationToken);
    }

    private async Task<string> ProvisionAnnouncementAsync(
        AepEnrollmentAnnouncement announcement,
        ResourceScopeRef targetScopeRef,
        bool automatic,
        CancellationToken cancellationToken)
    {
        var provisioner = announcementProvisioners.SingleOrDefault(value => value.Method == announcement.Method)
            ?? throw new AepEnrollmentException("enrollment_mode_unavailable", $"The '{announcement.Method}' enrollment mode is not configured.", 409);
        return await provisioner.ProvisionAsync(announcement, targetScopeRef, automatic, cancellationToken);
    }

    private async Task EnsureEnrollmentModeEnabledAsync(AepEnrollmentMethod method, CancellationToken cancellationToken)
    {
        if (!await enrollmentSettings.IsEnabledAsync(EnrollmentMode(method), cancellationToken))
            throw new AepEnrollmentException("enrollment_mode_disabled", $"The '{method}' enrollment mode is disabled.", 403);
    }

    private static AepEnrollmentMode EnrollmentMode(AepEnrollmentMethod method) => method switch
    {
        AepEnrollmentMethod.PairingCode => AepEnrollmentMode.PairingCode,
        AepEnrollmentMethod.SharedKeyFile => AepEnrollmentMode.SharedKeyFile,
        _ => throw new AepEnrollmentException("announcement_invalid", "The enrollment method is unsupported.")
    };

    private static AepEnrollmentRequestResource Sanitize(AepEnrollmentRequestResource resource) => resource with
    {
        Definition = resource.Definition with { CodeSalt = null, CodeDigest = null, CompletionDigest = null }
    };
    private static ScopedResourceAddress Address(ResourceScopeRef scope, string name) =>
        ScopedResourceAddress.Create(scope, ResourceNamespace.Default, ExtensionKinds.AepEnrollmentRequest, name);
    private static ResourceStatus Succeeded() => new() { ProvisioningState = ProvisioningState.Succeeded };
    private static ResourceScopeRef TargetScope(AepEnrollmentRequestProperties definition) =>
        definition.TargetScopeRef
        ?? throw new AepEnrollmentException("scope_required", "The enrollment request has not been assigned to a resource scope.", 409);
    private static bool IsVisibleFrom(ResourceScopeRef? targetScopeRef, RequestContext context) => targetScopeRef switch
    {
        null => true,
        { Kind: ResourceScopeKind.Instance } => true,
        { Kind: ResourceScopeKind.Tenant, TargetId: var targetId } => targetId == context.TenantId,
        { Kind: ResourceScopeKind.Workspace, TargetId: var targetId } => targetId == context.WorkspaceId,
        _ => false
    };
    private static AepEnrollmentAnnouncement Announcement(AepEnrollmentRequestProperties definition) => new(
        definition.InstanceId,
        new AepExtensionIdentity(definition.ExtensionId, definition.ExtensionName, definition.ExtensionVersion),
        definition.Endpoint,
        definition.PairingUri,
        definition.EnrollmentMode == AepEnrollmentMode.SharedKeyFile
            ? AepEnrollmentMethod.SharedKeyFile
            : AepEnrollmentMethod.PairingCode);
    private static Uri Normalize(Uri value) => new UriBuilder(value) { Host = value.IdnHost.ToLowerInvariant() }.Uri;
    private static Uri? NormalizeOptional(Uri? value) => value is null ? null : Normalize(value);
    private static bool SameOrigin(Uri left, Uri right) =>
        string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port;
    private static string Digest(string code, byte[] salt) => Sha256($"{Convert.ToBase64String(salt)}:{code}");
    private static string Sha256(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var digest = SHA256.HashData(bytes);
        try { return Convert.ToBase64String(digest); }
        finally { CryptographicOperations.ZeroMemory(bytes); CryptographicOperations.ZeroMemory(digest); }
    }
    private static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        try { return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    private static bool FixedEquals(string left, string right)
    {
        var a = Convert.FromBase64String(left);
        var b = Convert.FromBase64String(right);
        try { return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b); }
        finally { CryptographicOperations.ZeroMemory(a); CryptographicOperations.ZeroMemory(b); }
    }
    private static string ClosedCode(AepEnrollmentState state) => state switch
    {
        AepEnrollmentState.Expired => "code_expired",
        AepEnrollmentState.AttemptsExceeded => "attempts_exceeded",
        AepEnrollmentState.Cancelled => "request_cancelled",
        AepEnrollmentState.Rejected => "request_rejected",
        _ => "code_consumed"
    };
    private static string State(AepEnrollmentState state) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(state.ToString());
}
