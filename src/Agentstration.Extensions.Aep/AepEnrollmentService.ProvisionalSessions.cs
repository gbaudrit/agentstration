using System.Net.Http.Json;
using System.Text;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Security.Contracts;

namespace Agentstration.Extensions.Aep;

public sealed record AepProvisionalCatalogueOverview(AepProvisionalInstallationPin Installation, AepDeclarativeCatalogueInventory Catalogues);

public sealed class AepProvisionalCatalogueClient
{
    private readonly AepClient client;

    internal AepProvisionalCatalogueClient(AepClient client) => this.client = client;

    public Task<AepDeclarativeCatalogueInventory?> GetInventoryAsync(CancellationToken cancellationToken) =>
        client.GetDeclarativeCataloguesAsync(cancellationToken);

    public Task<byte[]> ReadManifestFileAsync(AepDeclarativeCatalogueRelease release, AepCatalogueFilePin file, CancellationToken cancellationToken) =>
        client.ReadDeclarativeManifestFileAsync(release, file, cancellationToken);

    public Task<byte[]> ReadProfileFileAsync(AepDeclarativeCatalogueRelease release, AepCatalogueProfilePin profile,
        AepCatalogueFilePin file, CancellationToken cancellationToken) => client.ReadDeclarativeProfileFileAsync(release, profile, file, cancellationToken);
}

public sealed partial class AepEnrollmentService
{
    private const int MaximumProvisionalSessions = 128;
    private readonly Lock provisionalGate = new();
    private readonly Dictionary<Guid, ProvisionalSession> provisionalSessions = [];

    public Task<AepProvisionalEnrollmentSession> StageCatalogueAsync(RequestContext context, Guid requestId,
        ResourceScopeRef target, CancellationToken cancellationToken) => StageCatalogueCoreAsync(context, requestId, target, null, cancellationToken);

    internal Task<AepProvisionalEnrollmentSession> StagePolicyCatalogueAsync(RequestContext context,
        ExtensionDeclarativePolicyDecision decision, string enrollmentETag, CancellationToken cancellationToken) =>
        StageCatalogueCoreAsync(context, decision.Request.InstanceId, decision.Request.TargetScope, (decision, enrollmentETag), cancellationToken);

    private async Task<AepProvisionalEnrollmentSession> StageCatalogueCoreAsync(RequestContext context, Guid requestId,
        ResourceScopeRef target, (ExtensionDeclarativePolicyDecision Decision, string ETag)? automatic, CancellationToken cancellationToken)
    {
        using var contextual = PushFallbackContext(context);
        if (!await platformAuthorization.IsPlatformAdministratorAsync(context.PrincipalId, cancellationToken))
            throw new ResourceScopeAccessDeniedException(ResourceScopeRef.Instance);
        var stored = await GetAsync(requestId, cancellationToken);
        var definition = stored.Value.Definition;
        if (automatic is { } policy && (stored.ETag != policy.ETag || definition.EnrollmentMode != AepEnrollmentMode.SharedKeyFile
            || definition.ExtensionId != policy.Decision.Request.ExtensionId || definition.ExtensionVersion != policy.Decision.Request.ExtensionVersion
            || definition.Endpoint != policy.Decision.Request.Endpoint))
            throw ProvisionalUnavailable();
        if (automatic is { } existingPolicy && definition.ProvisionalStageId is { } existingStage
            && definition.TargetScopeRef == target && definition.ProvisionalActorId == context.PrincipalId
            && FindProvisionalSession(existingStage) is { Ready: true, Approved: false } staged && staged.Policy == existingPolicy.Decision.Policy)
            return staged.Stage;
        var newCandidate = definition.State == AepEnrollmentState.Pending && definition.TargetScopeRef is null;
        var expiredStage = definition.ProvisionalStageId is { } previous && definition.TargetScopeRef == target
            && definition.State is not (AepEnrollmentState.Available or AepEnrollmentState.Verifying)
            && FindProvisionalSession(previous) is null;
        if (!newCandidate && !expiredStage)
            throw new AepEnrollmentException("provisional_enrollment_conflict", "The enrollment request already has an active assignment.", 409);
        if (definition.EnrollmentMode is not (AepEnrollmentMode.PairingCode or AepEnrollmentMode.SharedKeyFile)
            || definition.EnrollmentMode == AepEnrollmentMode.PairingCode && !definition.SupportsProvisionalCatalogue
            || definition.EnrollmentMode == AepEnrollmentMode.SharedKeyFile && FindCatalogueCredentialProvider() is null)
            throw new AepEnrollmentException("provisional_catalogue_unsupported", "This extension enrollment mode does not support provisional catalogue discovery.", 409);
        await EnsureEnrollmentModeEnabledAsync(Announcement(definition).Method, cancellationToken);
        await scopeOperations.WriteAsync(ExtensionKinds.ExtensionRegistration, target, AuthorizationPermissions.ResourcesWrite,
            _ => Task.FromResult(true), cancellationToken);

        var lifetime = automatic is { } bounded ? TimeSpan.FromSeconds(bounded.Decision.TimeoutSeconds) : AepEnrollmentProtocol.MaximumCatalogueLease;
        var stage = new AepProvisionalEnrollmentSession(Guid.NewGuid(), requestId, target, definition.EnrollmentMode,
            timeProvider.GetUtcNow().Add(lifetime));
        ProvisionalSession session;
        lock (provisionalGate)
        {
            foreach (var expired in provisionalSessions.Values.Where(value => value.Stage.ExpiresAt <= timeProvider.GetUtcNow()).ToArray())
                RemoveProvisionalSession(expired.Stage.StageId);
            if (provisionalSessions.Count >= MaximumProvisionalSessions)
                throw new AepEnrollmentException("provisional_enrollment_limit", "The active provisional enrollment limit was reached.", 409);
            var expiry = timeProvider.CreateTimer(_ => RemoveProvisionalSession(stage.StageId), null,
                lifetime, Timeout.InfiniteTimeSpan);
            session = new(stage, context.PrincipalId, expiry, Policy: automatic?.Decision.Policy);
            provisionalSessions.Add(stage.StageId, session);
        }
        try
        {
            _ = await UpdateAsync(stored, definition with
            {
                TargetScopeRef = target,
                TargetTenantId = target.Kind == ResourceScopeKind.Instance ? null : context.TenantId,
                ProvisionalStageId = stage.StageId,
                ProvisionalActorId = context.PrincipalId,
                ProvisioningState = AepEnrollmentProvisioningState.PendingApproval,
                State = definition.EnrollmentMode == AepEnrollmentMode.SharedKeyFile
                    ? AepEnrollmentState.ProvisionalCatalogue : AepEnrollmentState.Pending,
                CodeIssuedAt = null,
                CodeExpiresAt = null,
                CodeSalt = null,
                CodeDigest = null,
                AttemptCount = 0,
                Outcome = "provisional_catalogue"
            }, cancellationToken);
            if (definition.EnrollmentMode == AepEnrollmentMode.SharedKeyFile)
                ReplaceProvisionalSession(session, session with { Ready = true });
            return stage;
        }
        catch
        {
            RemoveProvisionalSession(stage.StageId);
            throw;
        }
    }

    public async Task<AepProvisionalCatalogueGrant> ClaimProvisionalCatalogueAsync(AepEnrollmentClaim claim, CancellationToken cancellationToken)
    {
        await EnsurePairingCodeEnabledAsync(cancellationToken);
        using var system = RequestScopes().PushSystem();
        var stored = await GetPairingClaimAsync(claim, cancellationToken);
        if (stored.Value.Definition.ProvisionalStageId is not { } stageId) throw ProvisionalUnavailable();
        var session = GetProvisionalSession(stageId, null, claim.RequestId);
        await ValidatePairingCodeAsync(stored, claim.Code, cancellationToken);
        var grant = new AepProvisionalCatalogueGrant(stageId, $"agentstration:{session.Stage.TargetScope.Value}:{claim.InstanceId:D}",
            GenerateToken(), GenerateToken(), GenerateToken(), session.Stage.ExpiresAt);
        try
        {
            _ = await UpdateAsync(stored, stored.Value.Definition with
            {
                State = AepEnrollmentState.ProvisionalCatalogue,
                CodeSalt = null,
                CodeDigest = null
            }, cancellationToken);
        }
        catch (ResourceConcurrencyException) { throw new AepEnrollmentException("code_consumed", "The pairing code was already consumed.", 409); }
        ReplaceProvisionalSession(session, session with { Grant = grant });
        return grant;
    }

    public async Task ConfirmProvisionalCatalogueAsync(AepProvisionalCatalogueLease proof, CancellationToken cancellationToken)
    {
        await EnsurePairingCodeEnabledAsync(cancellationToken);
        using var system = RequestScopes().PushSystem();
        var session = GetProvisionalSession(proof.StageId, null, proof.InstanceId);
        if (!MatchesLeaseProof(session, proof) || session.Approved) throw ProvisionalUnavailable();
        var stored = await GetAsync(proof.InstanceId, cancellationToken);
        EnsureProvisionalBinding(stored, session);
        if (!session.Ready) ReplaceProvisionalSession(session, session with { Ready = true });
    }

    public async Task<AepProvisionalCatalogueLeaseStatus> ReadProvisionalLeaseAsync(AepProvisionalCatalogueLease proof, CancellationToken cancellationToken)
    {
        var session = FindProvisionalSession(proof.StageId);
        if (session is not { Ready: true } || !MatchesLeaseProof(session, proof)
            || !await enrollmentSettings.IsEnabledAsync(AepEnrollmentMode.PairingCode, cancellationToken))
            return new(false, false);
        using var system = RequestScopes().PushSystem();
        var stored = await GetExactEnrollmentRequestAsync(proof.InstanceId, cancellationToken);
        if (stored is null || stored.Value.Definition.ProvisionalStageId != session.Stage.StageId
            || stored.Value.Definition.TargetScopeRef != session.Stage.TargetScope
            || stored.Value.Definition.State != (session.Approved ? AepEnrollmentState.Verifying : AepEnrollmentState.ProvisionalCatalogue)
            || !ReferenceEquals(FindProvisionalSession(proof.StageId), session))
            return new(false, false);
        return new(true, session.Approved);
    }

    public Task<AepProvisionalCatalogueOverview> BrowseProvisionalAsync(RequestContext context, Guid stageId, CancellationToken cancellationToken) =>
        ReadProvisionalCatalogueAsync(context, stageId, null, async (pin, client, token) => new AepProvisionalCatalogueOverview(pin,
            await GetProvisionalInventoryAsync(pin, client, token)), cancellationToken);

    public async Task<bool> CancelProvisionalAsync(RequestContext context, AepProvisionalInstallationPin pin, CancellationToken cancellationToken)
    {
        using var contextual = PushFallbackContext(context);
        var stored = await GetAssignedAsync(context, pin.RequestId, cancellationToken);
        var definition = stored.Value.Definition;
        if (definition.State != AepEnrollmentState.ProvisionalCatalogue || definition.ProvisioningState != AepEnrollmentProvisioningState.PendingApproval
            || definition.ProvisionalStageId != pin.StageId || definition.ProvisionalActorId != context.PrincipalId
            || definition.InstanceId != pin.RequestId || definition.TargetScopeRef != pin.TargetScope || definition.EnrollmentMode != pin.Mode
            || definition.ExtensionId != pin.ExtensionId || definition.ExtensionVersion != pin.ExtensionVersion
            || stored.Value.Uid != pin.EnrollmentUid || stored.Value.Generation != pin.EnrollmentGeneration || stored.ETag != pin.EnrollmentETag)
            return false;
        try
        {
            _ = await UpdateAsync(stored, definition with
            {
                State = AepEnrollmentState.Cancelled,
                ProvisioningState = AepEnrollmentProvisioningState.NotRequested,
                ProvisionalStageId = null,
                ProvisionalActorId = null,
                CodeSalt = null,
                CodeDigest = null,
                Outcome = "cancelled"
            }, cancellationToken);
        }
        catch (ResourceConcurrencyException) { return false; }
        RemoveProvisionalSession(pin.StageId);
        await AuditAsync(SecurityAuditActions.AepEnrollmentCancelled, stored.Value, "provisional_cancelled", cancellationToken);
        return true;
    }

    public async Task<T> ReadProvisionalCatalogueAsync<T>(RequestContext context, Guid stageId, AepProvisionalInstallationPin? expected,
        Func<AepProvisionalInstallationPin, AepProvisionalCatalogueClient, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        using var contextual = PushFallbackContext(context);
        var session = GetProvisionalSession(stageId, context.PrincipalId, expected?.RequestId);
        var stored = await GetAssignedAsync(context, session.Stage.RequestId, cancellationToken);
        EnsureProvisionalBinding(stored, session);
        if (!session.Ready || session.Approved) throw ProvisionalUnavailable();
        await EnsureEnrollmentModeEnabledAsync(Announcement(stored.Value.Definition).Method, cancellationToken);
        var pin = ProvisionalPin(stored, session);
        if (expected is not null && expected != pin) throw ProvisionalUnavailable();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var remaining = session.Stage.ExpiresAt - timeProvider.GetUtcNow();
        if (remaining <= TimeSpan.Zero) throw ProvisionalUnavailable();
        deadline.CancelAfter(remaining);
        using var credential = session.Stage.Mode == AepEnrollmentMode.SharedKeyFile
            ? await (FindCatalogueCredentialProvider() ?? throw ProvisionalUnavailable())
                .ReadCatalogueCredentialAsync(Announcement(stored.Value.Definition), deadline.Token)
            : null;
        var access = credential is null ? session.Grant?.ReadToken : Encoding.UTF8.GetString(credential.AccessValue().Span);
        if (string.IsNullOrWhiteSpace(access)) throw ProvisionalUnavailable();
        using var http = httpClients.CreateClient("agentstration-aep");
        http.BaseAddress = stored.Value.Definition.Endpoint;
        var client = new AepProvisionalCatalogueClient(new AepClient(http, new StaticAepAccessTokenProvider(access), transportOptions,
            pin.ExtensionId));
        var result = await read(pin, client, deadline.Token);

        var observed = await GetAssignedAsync(context, session.Stage.RequestId, deadline.Token);
        if (!ReferenceEquals(GetProvisionalSession(stageId, context.PrincipalId, session.Stage.RequestId), session)
            || ProvisionalPin(observed, session) != pin)
            throw ProvisionalUnavailable();
        return result;
    }

    public async Task<AepFinalizedInstallation> FinalizeApprovedAsync(RequestContext context, AepProvisionalInstallationPin pin,
        CancellationToken cancellationToken)
    {
        using var contextual = PushFallbackContext(context);
        var session = GetProvisionalSession(pin.StageId, context.PrincipalId, pin.RequestId);
        var stored = await GetAssignedAsync(context, session.Stage.RequestId, cancellationToken);
        EnsureProvisionalBinding(stored, session);
        if (!session.Ready || session.Approved || ProvisionalPin(stored, session) != pin)
            throw ProvisionalUnavailable();
        var definition = stored.Value.Definition;
        var announcement = Announcement(definition);
        await EnsureEnrollmentModeEnabledAsync(announcement.Method, cancellationToken);
        stored = await UpdateAsync(stored, definition with { State = AepEnrollmentState.Verifying }, cancellationToken);
        var approved = session with { Approved = true };
        ReplaceProvisionalSession(session, approved);
        try
        {
            var target = session.Stage.TargetScope;
            var names = await scopeOperations.WriteAsync(ExtensionKinds.ExtensionRegistration, target, AuthorizationPermissions.ResourcesWrite,
                async token => session.Grant is { } grant
                    ? await ActivateProvisionalPairingAsync(stored.Value, grant, token)
                    : (Secret: (string?)null, Registration: await ProvisionAnnouncementAsync(announcement, target, false, token)),
                cancellationToken);
            _ = await UpdateAsync(stored, definition with
            {
                State = AepEnrollmentState.Available,
                RegistrationName = names.Registration,
                CredentialSecretName = names.Secret,
                ProvisioningState = AepEnrollmentProvisioningState.Approved,
                ProvisionalStageId = null,
                ProvisionalActorId = null,
                Outcome = "available"
            }, cancellationToken);
            await AuditAsync(SecurityAuditActions.AepEnrollmentAvailable, stored.Value, "approved_provisioning", cancellationToken);
            return new(pin.RequestId, target, pin.ExtensionId, pin.ExtensionVersion);
        }
        catch
        {
            try
            {
                _ = await UpdateAsync(stored, definition with
                {
                    State = AepEnrollmentState.VerificationFailed,
                    Outcome = "provisional_activation_failed"
                }, CancellationToken.None);
            }
            catch (ResourceConcurrencyException) { }
            throw;
        }
        finally { RemoveProvisionalSession(pin.StageId); }
    }

    private async Task<(string? Secret, string Registration)> ActivateProvisionalPairingAsync(AepEnrollmentRequestResource request,
        AepProvisionalCatalogueGrant grant, CancellationToken cancellationToken)
    {
        var access = GenerateToken();
        using var http = httpClients.CreateClient("agentstration-aep");
        http.BaseAddress = request.Definition.Endpoint;
        using var response = await http.PostAsJsonAsync(AepEnrollmentProtocol.CatalogueActivationPath,
            new AepProvisionalCatalogueActivation(grant.StageId, request.Definition.InstanceId, grant.ClientId, grant.ActivationProof, access),
            AepProtocol.JsonOptions, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new AepEnrollmentException("provisional_activation_failed", "The extension did not accept the approved enrollment.", 502);
        var manifest = await new AepClient(http, new StaticAepAccessTokenProvider(access), transportOptions,
            request.Definition.ExtensionId).GetManifestAsync(cancellationToken);
        if (manifest.Extension.Version != request.Definition.ExtensionVersion)
            throw new AepEnrollmentException("provisional_catalogue_changed", "The extension version changed before enrollment completed.", 409);
        using var system = RequestScopes().PushSystem();
        return await PersistCredentialAndRegistrationAsync(request, access, cancellationToken);
    }

    public static async Task<AepDeclarativeCatalogueInventory> GetProvisionalInventoryAsync(AepProvisionalInstallationPin pin,
        AepProvisionalCatalogueClient client, CancellationToken cancellationToken)
    {
        var inventory = await client.GetInventoryAsync(cancellationToken);
        if (inventory is null)
            throw new AepEnrollmentException("provisional_catalogue_unsupported", "The extension has no supported declarative catalogue.", 409);
        if (inventory.ExtensionId != pin.ExtensionId || inventory.ExtensionVersion != pin.ExtensionVersion)
            throw new AepEnrollmentException("provisional_catalogue_changed", "The extension identity has changed since it announced enrollment.", 409);
        return inventory;
    }

    private IAepProvisionalCatalogueCredentialProvider? FindCatalogueCredentialProvider() => announcementProvisioners
        .SingleOrDefault(provisioner => provisioner.Method == AepEnrollmentMethod.SharedKeyFile) as IAepProvisionalCatalogueCredentialProvider;

    private static AepProvisionalInstallationPin ProvisionalPin(StoredResource<AepEnrollmentRequestResource> stored, ProvisionalSession session) =>
        new(session.Stage.StageId, session.Stage.RequestId, stored.Value.Uid, stored.Value.Generation, stored.ETag,
            session.Stage.TargetScope, session.Stage.Mode, stored.Value.Definition.ExtensionId, stored.Value.Definition.ExtensionVersion,
            session.Stage.ExpiresAt);

    private static void EnsureProvisionalBinding(StoredResource<AepEnrollmentRequestResource> stored, ProvisionalSession session)
    {
        var current = stored.Value.Definition;
        if (stored.Value.Uid == Guid.Empty || stored.Value.Generation <= 0 || string.IsNullOrWhiteSpace(stored.ETag)
            || current.ProvisionalStageId != session.Stage.StageId || current.ProvisionalActorId != session.Owner || current.InstanceId != session.Stage.RequestId
            || current.TargetScopeRef != session.Stage.TargetScope || current.EnrollmentMode != session.Stage.Mode
            || current.State != AepEnrollmentState.ProvisionalCatalogue || current.ProvisioningState != AepEnrollmentProvisioningState.PendingApproval)
            throw ProvisionalUnavailable();
    }

    private static bool MatchesLeaseProof(ProvisionalSession session, AepProvisionalCatalogueLease proof) =>
        session.Grant is { } grant && session.Stage.RequestId == proof.InstanceId && grant.StageId == proof.StageId
        && proof.LeaseProof is { Length: >= 32 and <= 256 } && FixedEquals(Sha256(grant.LeaseProof), Sha256(proof.LeaseProof));

    private ProvisionalSession GetProvisionalSession(Guid stageId, Guid? actor, Guid? requestId)
    {
        var session = FindProvisionalSession(stageId);
        if (session is null || actor is not null && session.Owner != actor || requestId is not null && session.Stage.RequestId != requestId)
            throw ProvisionalUnavailable();
        return session;
    }

    private ProvisionalSession? FindProvisionalSession(Guid stageId)
    {
        lock (provisionalGate)
        {
            if (!provisionalSessions.TryGetValue(stageId, out var session)) return null;
            if (session.Stage.ExpiresAt > timeProvider.GetUtcNow()) return session;
            RemoveProvisionalSession(stageId);
            return null;
        }
    }

    private void ReplaceProvisionalSession(ProvisionalSession expected, ProvisionalSession replacement)
    {
        lock (provisionalGate)
        {
            if (!ReferenceEquals(FindProvisionalSession(expected.Stage.StageId), expected)) throw ProvisionalUnavailable();
            provisionalSessions[expected.Stage.StageId] = replacement;
        }
    }

    private void RemoveProvisionalSession(Guid stageId)
    {
        lock (provisionalGate)
        {
            if (provisionalSessions.Remove(stageId, out var session)) session.Expiry.Dispose();
        }
    }

    private static AepEnrollmentException ProvisionalUnavailable() =>
        new("provisional_catalogue_unavailable", "The provisional catalogue session is unavailable or has expired.", 410);

    private sealed record ProvisionalSession(AepProvisionalEnrollmentSession Stage, Guid Owner, ITimer Expiry,
        AepProvisionalCatalogueGrant? Grant = null, bool Ready = false, bool Approved = false, ExtensionDeclarativePolicyRevision? Policy = null);
}
