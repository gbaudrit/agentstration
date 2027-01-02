using System.Net;
using System.Net.Http.Json;
using System.Text;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Security.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class AepProvisionalEnrollmentTests
{
    [TestMethod]
    [DataRow(AepEnrollmentMode.PairingCode)]
    [DataRow(AepEnrollmentMode.SharedKeyFile)]
    public async Task AutomaticPolicyStagesOnlyTheExactPreauthenticatedCatalogue(AepEnrollmentMode mode)
    {
        var clock = new ProvisionalTestClock();
        using var handler = new ProvisionalExtensionHandler();
        var fixture = new Fixture(clock, handler);
        handler.ExpectedBearer = fixture.SharedKey;
        var instanceId = Guid.NewGuid();
        var target = ResourceScopeRef.Workspace(fixture.Context.WorkspaceId);
        var enrollment = fixture.CreateService();
        await AnnounceAsync(enrollment, fixture.SharedKey, instanceId, mode, clock.GetUtcNow());
        var release = ProvisionalExtensionHandler.Release;
        var catalogue = new ExtensionDeclarativeCatalogueOrigin(release.Namespace, release.Version,
            AepDeclarativeCatalogueProtocol.ReleaseDigest(release));
        var endpoint = new Uri("https://provisional.example/");
        var settings = fixture.CreateSettings();
        var identities = new Mock<IIdentityStore>();
        identities.Setup(store => store.GetTenantAsync(fixture.Context.TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Tenant(fixture.Context.TenantId, "tenant", "Tenant", TenantStatus.Active, clock.GetUtcNow()));
        identities.Setup(store => store.GetWorkspaceAsync(fixture.Context.TenantId, fixture.Context.WorkspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace(fixture.Context.WorkspaceId, fixture.Context.TenantId, "workspace", "Workspace", WorkspaceStatus.Active, clock.GetUtcNow()));
        var policies = new ExtensionEnrollmentPolicyService(fixture.Store, identities.Object, fixture.Current, new());
        var worker = new AepAutomaticEnrollmentService(policies, enrollment, settings, fixture.Store, fixture.Current, clock,
            NullLogger<AepAutomaticEnrollmentService>.Instance);
        var request = new ExtensionDeclarativePolicyRequest("trusted-provider", ProvisionalExtensionHandler.ExtensionId, instanceId,
            "1.0.0", endpoint, target, catalogue, ExtensionDeclarativeOperation.Enroll, 1);
        ExtensionDeclarativePolicyDecision approval;
        string etag;
        using (fixture.Current.PushSystem())
        {
            await policies.CreateConfiguredDeclarativeAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionEnrollmentPolicy,
                Metadata = new() { Name = request.PolicyName },
                Definition = new()
                {
                    ExtensionId = request.ExtensionId,
                    InstanceId = instanceId,
                    DeclarativeProvisioning = new()
                    {
                        TargetLevel = $"/tenants/{fixture.Context.TenantId:D}/workspaces/{fixture.Context.WorkspaceId:D}",
                        ExtensionVersion = request.ExtensionVersion,
                        Endpoint = endpoint,
                        Catalogue = catalogue,
                        AllowAutomaticEnrollment = true,
                        MaximumEffects = 1,
                        TimeoutSeconds = 15
                    }
                }
            }, default);
            approval = await policies.AuthorizeDeclarativeAsync(request, default);
            etag = (await fixture.Store.GetExactAsync<AepEnrollmentRequestResource>(new(ResourceScopeRef.Instance,
                ResourceNamespace.Default, ExtensionKinds.AepEnrollmentRequest, instanceId.ToString("N")), default))!.ETag;
        }
        await worker.ActivateAsync(default);
        using var actor = fixture.Current.Push(fixture.Context);
        await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => worker.StageDeclarativeAsync(fixture.Context, approval, "obsolete", default));
        if (mode == AepEnrollmentMode.PairingCode)
            await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => worker.StageDeclarativeAsync(fixture.Context, approval, etag, default));
        else
        {
            var staged = await worker.StageDeclarativeAsync(fixture.Context, approval, etag, default);
            Assert.AreEqual(clock.GetUtcNow().AddSeconds(15), staged.ExpiresAt);
            var observed = await enrollment.BrowseProvisionalAsync(fixture.Context, staged.StageId, default);
            Assert.AreEqual(instanceId, observed.Installation.RequestId);
            Assert.AreEqual(catalogue.Digest, AepDeclarativeCatalogueProtocol.ReleaseDigest(observed.Catalogues.Catalogues.Single()));
        }
        Assert.IsEmpty(await fixture.Store.ListExactAsync<ExtensionRegistrationResource>(target, ExtensionKinds.ExtensionRegistration, 0, 10, default));
        Assert.AreEqual(0, fixture.ContributionCalls);
    }

    [TestMethod]
    [DataRow(AepEnrollmentMode.PairingCode)]
    [DataRow(AepEnrollmentMode.SharedKeyFile)]
    public async Task EnrollmentOnlyUsesTechnicalTrustWithoutCallingContributionInstallers(AepEnrollmentMode mode)
    {
        var clock = new ProvisionalTestClock();
        using var handler = new ProvisionalExtensionHandler();
        var fixture = new Fixture(clock, handler);
        var instanceId = Guid.NewGuid();
        var context = fixture.Context;
        var target = ResourceScopeRef.Workspace(context.WorkspaceId);
        var service = fixture.CreateService();
        await AnnounceAsync(service, fixture.SharedKey, instanceId, mode, clock.GetUtcNow());
        using var owner = fixture.Current.Push(context);
        await service.AssignEnrollmentOnlyAsync(context, instanceId, target, default);

        if (mode == AepEnrollmentMode.PairingCode)
        {
            var code = await service.RotateAsync(context, instanceId, default);
            var credential = await service.ClaimAsync(new(instanceId, instanceId, code.Code), default);
            handler.ExpectedBearer = credential.AccessToken;
            var readiness = await service.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default);
            Assert.AreEqual("available", readiness.State);
        }

        var enrolled = (await service.ListAsync(context, default)).Single();
        Assert.AreEqual(AepEnrollmentState.Available, enrolled.Definition.State);
        Assert.AreEqual(AepEnrollmentProvisioningState.NotRequested, enrolled.Definition.ProvisioningState);
        Assert.HasCount(1, await fixture.Store.ListExactAsync<ExtensionRegistrationResource>(target, ExtensionKinds.ExtensionRegistration, 0, 10, default));
        Assert.AreEqual(0, fixture.ContributionCalls);
    }

    [TestMethod]
    public async Task CancellingAnExactPreviewPreservesANewerStageOfTheSameRequest()
    {
        var clock = new ProvisionalTestClock();
        using var handler = new ProvisionalExtensionHandler();
        var fixture = new Fixture(clock, handler);
        handler.ExpectedBearer = fixture.SharedKey;
        var service = fixture.CreateService();
        var context = fixture.Context;
        var target = ResourceScopeRef.Workspace(context.WorkspaceId);
        var instanceId = Guid.NewGuid();
        await AnnounceAsync(service, fixture.SharedKey, instanceId, AepEnrollmentMode.SharedKeyFile, clock.GetUtcNow());
        using var owner = fixture.Current.Push(context);

        var first = await service.StageCatalogueAsync(context, instanceId, target, default);
        var firstPin = (await service.BrowseProvisionalAsync(context, first.StageId, default)).Installation;
        clock.Now = first.ExpiresAt;
        var second = await service.StageCatalogueAsync(context, instanceId, target, default);
        var secondPin = (await service.BrowseProvisionalAsync(context, second.StageId, default)).Installation;

        Assert.IsFalse(await service.CancelProvisionalAsync(context, firstPin, default));
        Assert.IsFalse(await service.CancelProvisionalAsync(context, secondPin with { EnrollmentETag = "changed" }, default));
        Assert.AreEqual(secondPin, (await service.BrowseProvisionalAsync(context, second.StageId, default)).Installation);
        var restarted = fixture.CreateService();
        Assert.IsTrue(await restarted.CancelProvisionalAsync(context, secondPin, default));
        Assert.IsFalse(await service.CancelProvisionalAsync(context, secondPin, default));
        Assert.IsEmpty(await fixture.Store.ListExactAsync<ExtensionRegistrationResource>(target, ExtensionKinds.ExtensionRegistration, 0, 10, default));
    }

    [TestMethod]
    [DataRow(AepEnrollmentMode.PairingCode, "cancelled")]
    [DataRow(AepEnrollmentMode.PairingCode, "expired")]
    [DataRow(AepEnrollmentMode.PairingCode, "approved")]
    [DataRow(AepEnrollmentMode.SharedKeyFile, "cancelled")]
    [DataRow(AepEnrollmentMode.SharedKeyFile, "expired")]
    [DataRow(AepEnrollmentMode.SharedKeyFile, "approved")]
    public async Task ProvisionalEnrollmentPinsTheReadOnlyCatalogueUntilCancellationExpiryOrApproval(AepEnrollmentMode mode, string disposition)
    {
        var clock = new ProvisionalTestClock();
        using var handler = new ProvisionalExtensionHandler();
        var fixture = new Fixture(clock, handler);
        var context = fixture.Context;
        var service = fixture.CreateService();
        var target = ResourceScopeRef.Workspace(context.WorkspaceId);
        var instanceId = Guid.NewGuid();
        var shared = mode == AepEnrollmentMode.SharedKeyFile;
        await AnnounceAsync(service, fixture.SharedKey, instanceId, mode, clock.GetUtcNow());
        using var owner = fixture.Current.Push(context);
        var stage = await service.StageCatalogueAsync(context, instanceId, target, default);
        Assert.AreEqual(clock.GetUtcNow().AddMinutes(10), stage.ExpiresAt);
        AepProvisionalInstallationPin? previewed = null;
        if (shared)
            handler.ExpectedBearer = fixture.SharedKey;
        else
        {
            var code = await service.RotateAsync(context, instanceId, default);
            var claim = new AepEnrollmentClaim(instanceId, instanceId, code.Code);
            var refused = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => service.ClaimAsync(claim, default));
            Assert.AreEqual(AepEnrollmentProtocol.CatalogueClaimRequiredCode, refused.Code);
            var grant = await service.ClaimProvisionalCatalogueAsync(claim, default);
            handler.ExpectedBearer = grant.ReadToken;
            var lease = new AepProvisionalCatalogueLease(grant.StageId, instanceId, grant.LeaseProof);
            await service.ConfirmProvisionalCatalogueAsync(lease, default);
            Assert.AreEqual(new AepProvisionalCatalogueLeaseStatus(true, false), await service.ReadProvisionalLeaseAsync(lease, default));
            handler.Activate = async (activation, token) =>
            {
                Assert.AreEqual(grant.StageId, activation.StageId);
                Assert.AreEqual(instanceId, activation.InstanceId);
                Assert.IsTrue(grant.ActivationProof == activation.ActivationProof);
                Assert.AreEqual(new AepProvisionalCatalogueLeaseStatus(true, true), await service.ReadProvisionalLeaseAsync(lease, token));
                Assert.IsNotNull(previewed);
                Assert.IsFalse(await service.CancelProvisionalAsync(context, previewed, token));
                handler.ExpectedBearer = activation.AccessToken;
            };
            var restarted = fixture.CreateService();
            Assert.AreEqual(new AepProvisionalCatalogueLeaseStatus(false, false), await restarted.ReadProvisionalLeaseAsync(lease, default));
        }

        var browse = await service.BrowseProvisionalAsync(context, stage.StageId, default);
        previewed = browse.Installation;
        Assert.AreEqual(target, browse.Installation.TargetScope);
        Assert.AreEqual(instanceId, browse.Installation.RequestId);
        Assert.AreEqual("released", browse.Catalogues.Catalogues.Single().Namespace);
        handler.ExtensionVersion = "2.0.0";
        var drift = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => service.BrowseProvisionalAsync(context, stage.StageId, default));
        Assert.AreEqual("provisional_catalogue_changed", drift.Code);
        handler.ExtensionVersion = "1.0.0";
        Assert.IsEmpty(await fixture.Store.ListExactAsync<ExtensionRegistrationResource>(target, ExtensionKinds.ExtensionRegistration, 0, 10, default));

        if (disposition == "approved")
        {
            var completed = await service.FinalizeApprovedAsync(context, browse.Installation, default);
            Assert.AreEqual(instanceId, completed.InstanceId);
            Assert.AreEqual(target, completed.TargetScope);
        }
        else if (disposition == "expired")
            clock.Now = stage.ExpiresAt;
        else
            await service.CloseAsync(context, instanceId, AepEnrollmentState.Cancelled, default);

        var ended = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => service.BrowseProvisionalAsync(context, stage.StageId, default));
        Assert.AreEqual("provisional_catalogue_unavailable", ended.Code);
        var enrollment = (await service.ListAsync(context, default)).Single(value => value.Definition.InstanceId == instanceId);
        var registrations = await fixture.Store.ListExactAsync<ExtensionRegistrationResource>(target, ExtensionKinds.ExtensionRegistration, 0, 10, default);
        if (disposition == "approved")
        {
            Assert.AreEqual(AepEnrollmentState.Available, enrollment.Definition.State);
            Assert.AreEqual(AepEnrollmentProvisioningState.Approved, enrollment.Definition.ProvisioningState);
            Assert.AreEqual(browse.Installation.EnrollmentUid, enrollment.Uid);
            Assert.AreEqual(enrollment.Definition.RegistrationName, registrations.Single().Value.Name);
        }
        else
        {
            Assert.IsNull(enrollment.Definition.RegistrationName);
            Assert.IsNull(enrollment.Definition.CredentialSecretName);
            Assert.IsEmpty(registrations);
        }
        Assert.AreEqual(0, fixture.ContributionCalls);
    }

    [TestMethod]
    public async Task ProvisionalSelectionListsAnExactProfileThenReadsOnlyItsPinnedFiles()
    {
        var clock = new ProvisionalTestClock();
        using var handler = new ProvisionalExtensionHandler();
        var fixture = new Fixture(clock, handler);
        var context = fixture.Context;
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        var target = new BootstrapApplicationTarget(context.TenantId, context.WorkspaceId);
        var service = fixture.CreateService();
        var instanceId = Guid.NewGuid();
        handler.ExpectedBearer = fixture.SharedKey;
        await AnnounceAsync(service, fixture.SharedKey, instanceId, AepEnrollmentMode.SharedKeyFile, clock.GetUtcNow());
        using var owner = fixture.Current.Push(context);
        var stage = await service.StageCatalogueAsync(context, instanceId, scope, default);
        var catalogue = new AepDeclarativeCatalogueReader(new(fixture.Store, []), Mock.Of<IResourceScopeOperations>(), new HttpClients(handler),
            Mock.Of<ISecretResolver>(), new(), new(), service);
        var request = new BootstrapAepCatalogueBrowseRequest(target, ProvisionalExtensionHandler.ExtensionId, StageId: stage.StageId);
        var writesBeforePreview = fixture.Store.Writes;
        var offered = await catalogue.BrowseSelectionAsync(request, scope, context, default);
        Assert.IsEmpty(offered.Units);
        var profile = offered.Profiles.Single();
        Assert.AreEqual(target, profile.Target);
        Assert.IsNull(profile.Enrolled);
        Assert.IsNotNull(profile.Provisional);
        Assert.AreEqual(stage.StageId, profile.Provisional.Catalogue.Installation.StageId);
        Assert.AreEqual(0, handler.ProfileReads);

        var pin = profile.Provisional;
        var publication = await catalogue.ReadProvisionalProfileSnapshotAsync(context,
            new(pin.Catalogue.Installation, pin.Catalogue.Namespace, pin.Catalogue.Version, pin.Catalogue.Digest),
            new(pin.Name, pin.Version, pin.Locale, pin.Digest), 16_384, default);
        Assert.AreEqual("choice", publication.Native.Summary.Name);
        Assert.AreEqual("1.0.0", publication.Native.Summary.Version);
        Assert.AreEqual("fixture-caption", publication.Native.Resources.Single().Resource.Metadata.Name);
        Assert.AreEqual(2, handler.ProfileReads);
        Assert.AreEqual(writesBeforePreview, fixture.Store.Writes);
        Assert.IsEmpty(await fixture.Store.ListExactAsync<ExtensionRegistrationResource>(scope, ExtensionKinds.ExtensionRegistration, 0, 10, default));

        var denied = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => catalogue.BrowseSelectionAsync(request, scope,
            context with { PrincipalId = Guid.NewGuid() }, default));
        Assert.AreEqual("provisional_catalogue_unavailable", denied.Code);
        Assert.IsTrue(await service.CancelProvisionalAsync(context, pin.Catalogue.Installation, default));
        await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => catalogue.BrowseSelectionAsync(request, scope, context, default));
        Assert.AreEqual(2, handler.ProfileReads);
    }

    [TestMethod]
    public async Task ExpiredStageRejectsACompositionWithAVerifiedPackWithoutWrites()
    {
        var clock = new ProvisionalTestClock();
        using var handler = new ProvisionalExtensionHandler();
        var fixture = new Fixture(clock, handler);
        var context = fixture.Context;
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        var target = new BootstrapApplicationTarget(context.TenantId, context.WorkspaceId);
        var service = fixture.CreateService();
        var instanceId = Guid.NewGuid();
        handler.ExpectedBearer = fixture.SharedKey;
        await AnnounceAsync(service, fixture.SharedKey, instanceId, AepEnrollmentMode.SharedKeyFile, clock.GetUtcNow());
        using var owner = fixture.Current.Push(context);
        var stage = await service.StageCatalogueAsync(context, instanceId, scope, default);
        var manifests = new ResourceManifestCatalogReader([]);
        var catalogue = new AepDeclarativeCatalogueReader(new(fixture.Store, []), Mock.Of<IResourceScopeOperations>(), new HttpClients(handler),
            Mock.Of<ISecretResolver>(), new(), manifests, service);
        var catalogueReader = new BootstrapAepCompositionReader(catalogue, fixture.Current,
            new DescendantResourceUseAuthorizer(Mock.Of<IResourceScopeResolver>()));
        var request = new BootstrapAepCatalogueBrowseRequest(target, ProvisionalExtensionHandler.ExtensionId, StageId: stage.StageId);
        var provisional = (await catalogue.BrowseSelectionAsync(request, scope, context, default)).Profiles.Single().Provisional!;
        var (provisionalProfile, _, _) = await catalogueReader.ReadProfileAsync(provisional, scope, 16_384, default);

        using var pack = new BootstrapBundledPackTests.Fixture(context.TenantId, context.WorkspaceId);
        await pack.WritePackAsync("Parameter", "pack-caption");
        var wrapper = await pack.ReadProfileAsync();
        var local = new BootstrapPinnedProfile(wrapper.Summary.Version, wrapper.Summary.Digest, LocalProfile: pack.Profile);
        await using var bundled = await pack.Loader.LoadAsync(
            new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, [local], []), target, default);
        var verifiedPack = bundled.Composition!.Profiles.Single(profile => profile.Pack is not null);
        var selection = new BootstrapVersionedComposition(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace,
            [
                new(verifiedPack.Version, verifiedPack.ContentDigest) { Pack = verifiedPack.Pack },
                new(provisional.Version, provisionalProfile.Summary.Digest) { ProvisionalAep = provisional }
            ], []);
        var loader = new BootstrapCompositionLoader(pack.Catalog,
            (_, _, _) => throw new AssertFailedException("This composition has no Source."),
            (_, _, _) => throw new AssertFailedException("This composition has no unit roots."),
            new(manifests), pack.Reader.ReadAsync, aepReader: catalogueReader);

        var writesBeforePreview = fixture.Store.Writes;
        await using (var preview = await loader.LoadAsync(selection, target, default))
        {
            Assert.HasCount(2, preview.Composition!.Profiles);
            Assert.AreEqual(verifiedPack.Pack, preview.Composition.Profiles[0].Pack);
            Assert.AreEqual(provisional, preview.Composition.Profiles[1].ProvisionalAep!.Pin);
            CollectionAssert.IsSubsetOf(new[] { "pack-caption", "fixture-caption" },
                preview.Composition.Roots.Select(root => root.Target.Name).ToArray());
        }

        var readsBeforeExpiry = handler.ProfileReads;
        clock.Now = stage.ExpiresAt;
        var refused = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(
            () => loader.LoadAsync(selection, target, default));
        Assert.AreEqual("provisional_catalogue_unavailable", refused.Message);
        Assert.AreEqual(readsBeforeExpiry, handler.ProfileReads);
        Assert.AreEqual(writesBeforePreview, fixture.Store.Writes);
        Assert.AreEqual(0, fixture.ContributionCalls);
    }

    private static Task<AepEnrollmentAnnouncementResponse> AnnounceAsync(AepEnrollmentService service, string sharedKey,
        Guid instanceId, AepEnrollmentMode mode, DateTimeOffset now)
    {
        var endpoint = new Uri("https://provisional.example/");
        var extension = new AepExtensionIdentity(ProvisionalExtensionHandler.ExtensionId, "Provisional extension", "1.0.0");
        var shared = mode == AepEnrollmentMode.SharedKeyFile;
        var announcement = new AepEnrollmentAnnouncement(instanceId, extension, endpoint,
            shared ? null : new(endpoint, AepEnrollmentProtocol.PairingPath),
            shared ? AepEnrollmentMethod.SharedKeyFile : AepEnrollmentMethod.PairingCode)
        { SupportsProvisionalCatalogue = !shared };
        var timestamp = now.ToUnixTimeSeconds();
        var proof = shared ? new AepEnrollmentProof(timestamp, AepEnrollmentProofs.Sign(announcement, timestamp, sharedKey)) : null;
        return service.AnnounceAsync(announcement, proof, default);
    }

    private sealed class Fixture
    {
        private readonly IAuthorizationService authorization;
        private readonly IPlatformAuthorizationService platformAuthorization;
        private readonly ISecurityAuditWriter audit;
        private readonly ResourceScopeOperationService scopes;
        private readonly TimeProvider time;
        private readonly IHttpClientFactory clients;
        private readonly ISecretVaultProvider vault;
        private readonly IAepEnrollmentResourceProvisioner installer;

        public Fixture(TimeProvider time, HttpMessageHandler handler)
        {
            this.time = time;
            clients = new HttpClients(handler);
            Store = new(Current);
            var platform = new Mock<IPlatformAuthorizationService>();
            platform.Setup(value => value.IsPlatformAdministratorAsync(Context.PrincipalId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            platformAuthorization = platform.Object;
            var permissions = new Mock<IAuthorizationService>();
            permissions.Setup(value => value.EnsurePermissionAsync(Context, AuthorizationPermissions.ResourcesWrite, It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            authorization = permissions.Object;
            var logs = new Mock<ISecurityAuditWriter>();
            logs.Setup(value => value.WriteAsync(It.IsAny<SecurityAuditWrite>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            audit = logs.Object;
            var owner = ResourceScopeRef.Workspace(Context.WorkspaceId);
            var resolver = new Mock<IResourceScopeResolver>();
            resolver.Setup(value => value.ResolveAsync(owner, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResolvedResourceScope(new(1, owner, ResourceScopeKind.Workspace, owner.TargetKey, null), []));
            scopes = new(Current, Current, authorization, platformAuthorization, Mock.Of<IIdentityStore>(), resolver.Object);

            var credentials = new Mock<ISecretVaultProvider>();
            credentials.SetupGet(value => value.ProviderType).Returns("local");
            credentials.Setup(value => value.SetAsync(It.IsAny<SecretVaultContext>(), It.IsAny<string>(), It.IsAny<SecretValue>(), It.IsAny<CancellationToken>()))
                .Callback((SecretVaultContext _, string _, SecretValue value, CancellationToken _) => pairedToken = Encoding.UTF8.GetString(value.AccessValue().Span))
                .Returns(Task.CompletedTask);
            credentials.Setup(value => value.GetAsync(It.IsAny<SecretVaultContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => pairedToken is null ? null : new SecretValue(Encoding.UTF8.GetBytes(pairedToken)));
            vault = credentials.Object;
            var contribution = new Mock<IAepEnrollmentResourceProvisioner>();
            contribution.Setup(value => value.ProvisionAsync(It.IsAny<ExtensionRegistrationResource>(), It.IsAny<AepManifest>(), It.IsAny<CancellationToken>()))
                .Callback(() => ContributionCalls++)
                .ThrowsAsync(new InvalidOperationException("The selected path cannot run the contribution installer."));
            installer = contribution.Object;
        }

        private string? pairedToken;
        public CurrentRequestContext Current { get; } = new();
        public RequestContext Context { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        public MemoryResourceStore Store { get; }
        public string SharedKey { get; } = new('s', 43);
        public int ContributionCalls { get; private set; }

        public AepEnrollmentSettingsService CreateSettings() => new(Store, authorization, Current);

        public AepEnrollmentService CreateService() => new(Store, authorization, platformAuthorization, scopes,
            [vault], clients, new(), Current, audit, CreateSettings(), [new SharedKeyCatalogue(SharedKey, Store)], [installer], time);
    }

    private sealed class HttpClients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class SharedKeyCatalogue(string sharedKey, MemoryResourceStore store) : IAepEnrollmentAnnouncementProvisioner, IAepProvisionalCatalogueCredentialProvider
    {
        public AepEnrollmentMethod Method => AepEnrollmentMethod.SharedKeyFile;

        public Task ValidateAsync(AepEnrollmentAnnouncement announcement, AepEnrollmentProof? proof, CancellationToken cancellationToken)
        {
            Assert.IsNotNull(proof);
            Assert.IsTrue(AepEnrollmentProofs.Verify(announcement, proof, sharedKey));
            return Task.CompletedTask;
        }

        public async Task<string> ProvisionAsync(AepEnrollmentAnnouncement announcement, ResourceScopeRef targetScopeRef, bool automatic,
            CancellationToken cancellationToken)
        {
            var registration = new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                Metadata = new() { Name = "provisional-test" },
                ScopeRef = targetScopeRef,
                Definition = new()
                {
                    DisplayName = announcement.Extension.Name,
                    Endpoint = announcement.Endpoint,
                    ExpectedExtensionId = announcement.Extension.Id,
                    EnrollmentMode = AepEnrollmentMode.SharedKeyFile
                }
            };
            return (await store.PutExactAsync(targetScopeRef, registration, null, true, cancellationToken)).Value.Name;
        }

        public Task<SecretValue> ReadCatalogueCredentialAsync(AepEnrollmentAnnouncement announcement, CancellationToken cancellationToken) =>
            Task.FromResult(new SecretValue(Encoding.UTF8.GetBytes(sharedKey)));
    }

    private sealed class ProvisionalTestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ProvisionalExtensionHandler : HttpMessageHandler
    {
        public const string ExtensionId = "extension.provisional-test";
        public string ExtensionVersion { get; set; } = "1.0.0";
        public string? ExpectedBearer { get; set; }
        public Func<AepProvisionalCatalogueActivation, CancellationToken, Task>? Activate { get; set; }
        public int ProfileReads { get; private set; }

        private static readonly IReadOnlyDictionary<string, byte[]> Files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["profile.yaml"] = """
                apiVersion: agentstration.io/v1
                kind: BootstrapProfile
                metadata:
                  name: choice
                definition:
                  targetScope: workspace
                  version: 1.0.0
                """u8.ToArray(),
            ["resource.yaml"] = """
                apiVersion: agentstration.io/v1
                kind: Parameter
                metadata:
                  name: fixture-caption
                definition:
                  value: sample
                """u8.ToArray()
        };
        private static readonly IReadOnlyList<AepCatalogueFilePin> FilePins = Files.Select(file =>
            new AepCatalogueFilePin(file.Key, file.Value.Length, AepDeclarativeCatalogueProtocol.Digest(file.Value))).ToArray();
        private static readonly AepCatalogueProfilePin Profile = new("choice", "1.0.0", "neutral", "profiles/choice",
            AepDeclarativeCatalogueProtocol.ProfileDigest(FilePins), FilePins);
        public static AepDeclarativeCatalogueRelease Release { get; } = new("released", "1.0.0", null, [], [Profile]);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == AepEnrollmentProtocol.CatalogueActivationPath && Activate is { } activate)
            {
                var activation = await request.Content!.ReadFromJsonAsync<AepProvisionalCatalogueActivation>(AepProtocol.JsonOptions, cancellationToken);
                await activate(activation!, cancellationToken);
                return new(HttpStatusCode.OK);
            }
            if (request.Method != HttpMethod.Get || request.Headers.Authorization?.Parameter != ExpectedBearer || ExpectedBearer is null)
                return new(HttpStatusCode.Unauthorized);
            var identity = new AepExtensionIdentity(ExtensionId, "Provisional extension", ExtensionVersion);
            return path switch
            {
                AepProtocol.DiscoveryPath => Json(new AepManifest(AepProtocol.Version, identity,
                    new Dictionary<string, AepCapabilityDescriptor>
                    {
                        [AepDeclarativeCatalogueProtocol.Capability] = new(AepDeclarativeCatalogueProtocol.Version, AepDeclarativeCatalogueProtocol.Path)
                    }, new AepContributions([]))),
                AepDeclarativeCatalogueProtocol.Path => Json(new AepDeclarativeCatalogueInventory(identity.Id, identity.Version,
                    [Release])),
                AepDeclarativeCatalogueProtocol.ContentPath => ProfileContent(request.RequestUri),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }

        private HttpResponseMessage ProfileContent(Uri request)
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.Query);
            var match = FilePins.SingleOrDefault(file => query["path"] == $"{Profile.Root}/{file.Path}" && query["digest"] == file.Digest);
            if (match is null || query["catalogue"] != "released" || query["version"] != "1.0.0") return new(HttpStatusCode.NotFound);
            ProfileReads++;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Files[match.Path]) };
        }

        private static HttpResponseMessage Json<T>(T payload) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(payload, options: AepProtocol.JsonOptions)
        };
    }
}
