using System.Net;
using System.Text;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Security.Contracts;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using static Agentstration.TestFixtures.SourceRegistryBehaviorFixtures;

namespace Agentstration.Sources.Tests;

[TestClass]
public sealed partial class SourceRegistryManagementBehaviorTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task EndpointAndCredentialPoliciesAreExplicitAndInstanceScoped()
    {
        using var fixture = new Fixture();
        var privateFailure = await Assert.ThrowsAsync<SourceRegistryOperationException>(() => fixture.Service.CreateAsync(
            "private-denied",
            Registration("https://127.0.0.1/v1/index.json"),
            default));
        Assert.AreEqual("source_registry_endpoint_policy_denied", privateFailure.Code);

        var httpFailure = await Assert.ThrowsAsync<SourceRegistryOperationException>(() => fixture.Service.CreateAsync(
            "http-denied",
            Registration("http://registry.internal/v1/index.json"),
            default));
        Assert.AreEqual("source_registry_index_url_invalid", httpFailure.Code);

        _ = await fixture.Store.PutExactAsync(ResourceScopeRef.Instance, new VaultResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Vault,
            Metadata = new ResourceMetadata { Name = "registry-vault" },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new VaultProperties { DisplayName = "Registry vault", ProviderType = "local" }
        }, null, true, default);
        _ = await fixture.Store.PutExactAsync(ResourceScopeRef.Instance, new SecretResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Secret,
            Metadata = new ResourceMetadata { Name = "registry-token" },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new SecretProperties
            {
                DisplayName = "Registry token",
                Key = "registry-token",
                Vault = new ResourceReference("registry-vault", ResourceScopeRef.Instance)
            }
        }, null, true, default);

        var scopeFailure = await Assert.ThrowsAsync<SourceRegistryOperationException>(() => fixture.Service.CreateAsync(
            "wrong-scope",
            Registration("https://registry.example/v1/index.json") with
            {
                AuthenticationMode = SourceRegistryAuthenticationMode.StaticBearer,
                Credential = new ResourceReference("registry-token")
            },
            default));
        Assert.AreEqual("source_registry_credential_scope_invalid", scopeFailure.Code);

        var created = await fixture.Service.CreateAsync(
            "private-registry",
            Registration("http://127.0.0.1/v1/index.json") with
            {
                EndpointPolicy = new SourceRegistryEndpointPolicy { AllowHttp = true, AllowPrivateNetwork = true },
                AuthenticationMode = SourceRegistryAuthenticationMode.StaticBearer,
                Credential = new ResourceReference("registry-token", ResourceScopeRef.Instance)
            },
            default);
        Assert.AreEqual(SourceRegistryAuthenticationMode.StaticBearer, created.Value.Definition.AuthenticationMode);
        Assert.AreEqual("registry-token", created.Value.Definition.Credential!.Name);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void AgentstrationOriginClassificationIsBoundarySafeAndInformational()
    {
        var registration = RegistrationResource("community", "https://registry.agentstration.io/v1/index.json");

        Assert.AreEqual(SourceRegistryOriginClassification.AgentstrationOwned,
            SourceRegistryTrustEvaluationService.ClassifyOrigin(registration, registration.Definition.IndexUrl));
        Assert.IsTrue(SourceRegistryTrustEvaluationService.IsAgentstrationOwnedHttpsOrigin(new("https://agentstration.io/v1/index.json")));
        Assert.IsTrue(SourceRegistryTrustEvaluationService.IsAgentstrationOwnedHttpsOrigin(new("https://a.b.agentstration.io/v1/index.json")));
        Assert.IsFalse(SourceRegistryTrustEvaluationService.IsAgentstrationOwnedHttpsOrigin(new("https://agentstration.io.example/v1/index.json")));
        Assert.IsFalse(SourceRegistryTrustEvaluationService.IsAgentstrationOwnedHttpsOrigin(new("https://notagentstration.io/v1/index.json")));
        Assert.IsFalse(SourceRegistryTrustEvaluationService.IsAgentstrationOwnedHttpsOrigin(new("https://xn--agentstratin-f7a.io/v1/index.json")));
        Assert.IsFalse(SourceRegistryTrustEvaluationService.IsAgentstrationOwnedHttpsOrigin(new("https://agentstratíon.io/v1/index.json")));
        Assert.IsTrue(SourceRegistryTrustEvaluationService.IsAgentstrationOwnedHttpsOrigin(new("https://registry.agentstration.io:443/v1/index.json")));
        Assert.IsFalse(SourceRegistryTrustEvaluationService.IsAgentstrationOwnedHttpsOrigin(new("https://registry.agentstration.io:8443/v1/index.json")));
        Assert.IsFalse(SourceRegistryTrustEvaluationService.IsAgentstrationOwnedHttpsOrigin(new("http://registry.agentstration.io/v1/index.json")));
        Assert.IsFalse(Uri.TryCreate("https://registry..agentstration.io/v1/index.json", UriKind.Absolute, out _));

        var official = registration with
        {
            Uid = Guid.NewGuid(),
            Metadata = new ResourceMetadata
            {
                Name = SourceRegistryWellKnown.OfficialName,
                Annotations = new Dictionary<string, string> { [ResourceProvenanceAnnotations.BuiltIn] = "true" }
            },
            Definition = registration.Definition with { IndexUrl = new("https://registry.example/v1/index.json") }
        };
        Assert.AreEqual(SourceRegistryOriginClassification.Official,
            SourceRegistryTrustEvaluationService.ClassifyOrigin(official, official.Definition.IndexUrl));
        Assert.AreEqual(SourceRegistryOriginClassification.External,
            SourceRegistryTrustEvaluationService.ClassifyOrigin(
                official with { Metadata = official.Metadata with { Annotations = new Dictionary<string, string>() } },
                official.Definition.IndexUrl));
        Assert.AreEqual(SourceRegistryOriginClassification.Internal,
            SourceRegistryTrustEvaluationService.ClassifyOrigin(
                RegistrationResource("private", "https://127.0.0.1/v1/index.json"),
                new("https://127.0.0.1/v1/index.json")));
        Assert.AreEqual(SourceRegistryOriginClassification.AgentstrationOwned,
            SourceRegistryTrustEvaluationService.ClassifyOrigin(
                registration with
                {
                    Definition = registration.Definition with
                    {
                        EndpointPolicy = new SourceRegistryEndpointPolicy { AllowPrivateNetwork = true }
                    }
                },
                registration.Definition.IndexUrl));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task TrustPolicyReevaluatesPublisherAndExactVersionWithoutRewritingObservationAsync()
    {
        using var fixture = new Fixture();
        var seeded = await fixture.Service.EnsureOfficialAsync(default);
        fixture.EnqueueSuccessfulRefresh("https://registry.agentstration.io/v1");
        var refreshed = await fixture.Service.RefreshOfficialAsync(default);
        var digest = RegistryManifestDigest;

        var trusted = await fixture.Trust.EvaluateSourceAsync("agentstration", "sample", "1", digest, default);

        Assert.AreEqual(SourceRegistryPublisherStatus.Official, trusted.Publisher.EffectiveStatus);
        Assert.AreEqual(SourceRegistryVerificationStatus.Verified, trusted.VersionStatus);
        Assert.HasCount(1, trusted.Evidence);
        Assert.AreEqual(refreshed.Observed.Definition.Current!.Id, trusted.Evidence[0].Evidence.ObservationId);
        var verification = new SourceVerificationService(new EmptyVerificationIndex(), [fixture.Trust]);
        var version = SourceVersion(RegistryManifestDigest);
        Assert.AreEqual(SourceVerificationStatus.Verified,
            (await verification.VerifyDefinitionAsync(version, default)).Status);
        Assert.AreEqual(SourceRegistryVerificationStatus.Unverified,
            (await fixture.Trust.EvaluateSourceAsync(
                "agentstration", "sample", "1", $"sha256:{new string('f', 64)}", default)).VersionStatus);

        _ = await fixture.Service.UpdateAsync(
            SourceRegistryWellKnown.OfficialName,
            seeded.Registration.Definition with { TrustPolicy = SourceRegistryTrustPolicy.Untrusted },
            seeded.Registration.ETag,
            default);
        var downgraded = await fixture.Trust.EvaluateSourceAsync("agentstration", "sample", "1", digest, default);

        Assert.AreEqual(SourceRegistryPublisherStatus.Declared, downgraded.Publisher.EffectiveStatus);
        Assert.AreEqual(SourceRegistryVerificationStatus.Unverified, downgraded.VersionStatus);
        Assert.AreEqual(SourceVerificationStatus.Unverified,
            (await verification.VerifyDefinitionAsync(version, default)).Status);
        Assert.AreEqual(refreshed.Observed.Definition.Current.Id, downgraded.Evidence[0].Evidence.ObservationId);
        Assert.IsNotNull(await fixture.Cache.GetAsync(refreshed.Observed.Definition.Current.Id, default));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task RevocationAndConflictingTrustedDigestsFailClosedWhileRetainingEvidenceAsync()
    {
        using var fixture = new Fixture();
        await AddAndRefreshAsync(fixture, "first", "https://first.example/v1", SourceRegistryTrustPolicy.Trusted,
            SourceRegistryPublisherStatuses.Verified, RegistryManifestDigest);
        await AddAndRefreshAsync(fixture, "second", "https://second.example/v1", SourceRegistryTrustPolicy.Trusted,
            SourceRegistryPublisherStatuses.Verified, $"sha256:{new string('a', 64)}");

        var conflict = await fixture.Trust.EvaluateSourceAsync(
            "agentstration", "sample", "1", RegistryManifestDigest, default);

        Assert.AreEqual(SourceRegistryVerificationStatus.Conflict, conflict.VersionStatus);
        Assert.HasCount(2, conflict.Evidence);
        Assert.HasCount(2, conflict.Publisher.Evidence);

        await AddAndRefreshAsync(fixture, "revocations", "https://revoked.example/v1", SourceRegistryTrustPolicy.Trusted,
            SourceRegistryPublisherStatuses.Revoked, RegistryManifestDigest);
        var revoked = await fixture.Trust.EvaluateSourceAsync(
            "agentstration", "sample", "1", RegistryManifestDigest, default);

        Assert.AreEqual(SourceRegistryPublisherStatus.Revoked, revoked.Publisher.EffectiveStatus);
        Assert.AreEqual(SourceRegistryVerificationStatus.Revoked, revoked.VersionStatus);
        Assert.HasCount(3, revoked.Evidence);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task RefreshPolicyRejectsUnboundedAttemptsAndPrematureStaleness()
    {
        using var fixture = new Fixture();
        var attempts = await Assert.ThrowsAsync<SourceRegistryOperationException>(() => fixture.Service.CreateAsync(
            "attempts",
            Registration("https://registry.example/v1/index.json") with
            {
                RefreshPolicy = new SourceRegistryRefreshPolicy { MaximumAttempts = 11 }
            },
            default));
        Assert.AreEqual("source_registry_refresh_policy_invalid", attempts.Code);

        var staleness = await Assert.ThrowsAsync<SourceRegistryOperationException>(() => fixture.Service.CreateAsync(
            "staleness",
            Registration("https://registry.example/v1/index.json") with
            {
                RefreshPolicy = new SourceRegistryRefreshPolicy
                {
                    Interval = TimeSpan.FromHours(2),
                    StaleAfter = TimeSpan.FromHours(1)
                }
            },
            default));
        Assert.AreEqual("source_registry_refresh_policy_invalid", staleness.Code);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task SharedSchedulerHonorsManualOnlyBackoffRecoveryAndStaleness()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.Parse(
            "2026-09-10T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        using var fixture = new Fixture(clock);
        var created = await fixture.Service.CreateAsync(
            "scheduled",
            Registration("https://registry.example/v1/index.json"),
            default);

        await fixture.Scheduler.RunDueRegistriesAsync(default);
        Assert.IsEmpty(fixture.Documents.Requests);

        var policy = new SourceRegistryRefreshPolicy
        {
            PeriodicEnabled = true,
            Interval = TimeSpan.FromMinutes(10),
            Timeout = TimeSpan.FromSeconds(5),
            MaximumAttempts = 3,
            InitialBackoff = TimeSpan.FromSeconds(30),
            MaximumBackoff = TimeSpan.FromMinutes(2),
            Jitter = TimeSpan.Zero,
            StaleAfter = TimeSpan.FromMinutes(20)
        };
        _ = await fixture.Service.UpdateAsync("scheduled",
            created.Value.Definition with { RefreshPolicy = policy }, created.ETag, default);
        fixture.EnqueueSuccessfulRefresh("https://registry.example/v1");

        await fixture.Scheduler.RunDueRegistriesAsync(default);
        var fresh = await fixture.Service.GetAsync("scheduled", default);
        Assert.AreEqual(SourceRegistryObservedStatus.Fresh, fresh!.Observed.Definition.Status);
        Assert.AreEqual(SourceRegistryRefreshTrigger.Scheduled, fresh.Observed.Definition.LastTrigger);
        Assert.AreEqual(0, fresh.Observed.Definition.ConsecutiveFailures);

        fixture.Documents.Failure = new SourceRetrievalException("source_registry_timeout", "The registry request timed out.");
        clock.Advance(TimeSpan.FromMinutes(10));
        await fixture.Scheduler.RunDueRegistriesAsync(default);
        var failed = await fixture.Service.GetAsync("scheduled", default);
        Assert.AreEqual(SourceRegistryObservedStatus.Stale, failed!.Observed.Definition.Status);
        Assert.AreEqual(1, failed.Observed.Definition.ConsecutiveFailures);
        var requestCount = fixture.Documents.Requests.Count;

        clock.Advance(TimeSpan.FromSeconds(29));
        await fixture.Scheduler.RunDueRegistriesAsync(default);
        Assert.AreEqual(requestCount, fixture.Documents.Requests.Count);

        fixture.Documents.Failure = null;
        fixture.Documents.Enqueue(new(
            new Uri("https://registry.example/v1/index.json"),
            new Uri("https://registry.example/v1/index.json"),
            "index.json", "\"index-v1\"", null, true, null));
        clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.Scheduler.RunDueRegistriesAsync(default);
        var recovered = await fixture.Service.GetAsync("scheduled", default);
        Assert.AreEqual(SourceRegistryObservedStatus.Recovered, recovered!.Observed.Definition.Status);
        Assert.AreEqual(0, recovered.Observed.Definition.ConsecutiveFailures);
        Assert.AreEqual(1, recovered.Observed.Definition.LastRetryCount);
        Assert.IsNotNull(recovered.Observed.Definition.LastRecoveredAt);

        clock.Advance(TimeSpan.FromMinutes(20));
        var stale = await fixture.Service.GetAsync("scheduled", default);
        Assert.AreEqual(SourceRegistryObservedStatus.Stale, stale!.Observed.Definition.Status);
        var history = await fixture.Service.ListRefreshesAsync("scheduled", 10, default);
        Assert.IsTrue(history.All(value => value.Definition.Trigger == SourceRegistryRefreshTrigger.Scheduled));
        Assert.IsTrue(history.All(value => !string.IsNullOrWhiteSpace(value.Definition.CorrelationId)));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task SuccessfulRefreshRetainsOnlyConfiguredCachedObservations()
    {
        using var fixture = new Fixture();
        _ = await fixture.Service.CreateAsync(
            "retained",
            Registration("https://registry.example/v1/index.json") with
            {
                CachePolicy = new SourceRegistryCachePolicy { RetainedObservations = 1 }
            },
            default);
        fixture.EnqueueSuccessfulRefresh("https://registry.example/v1");
        var first = await fixture.Service.RefreshAsync("retained", default);
        fixture.EnqueueSuccessfulRefresh("https://registry.example/v1", "second");
        var second = await fixture.Service.RefreshAsync("retained", default);

        Assert.IsFalse(fixture.Cache.Contains(first.Observed.Definition.Current!.Id));
        Assert.IsTrue(fixture.Cache.Contains(second.Observed.Definition.Current!.Id));
        Assert.HasCount(2, await fixture.Service.ListRefreshesAsync("retained", 10, default));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void RegistryScheduleUsesBoundedRetryWindowAndDeterministicJitter()
    {
        var attemptedAt = DateTimeOffset.Parse(
            "2026-09-10T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var policy = new SourceRegistryRefreshPolicy
        {
            Interval = TimeSpan.FromMinutes(10),
            MaximumAttempts = 3,
            InitialBackoff = TimeSpan.FromSeconds(30),
            MaximumBackoff = TimeSpan.FromMinutes(2),
            Jitter = TimeSpan.FromSeconds(15)
        };

        Assert.AreEqual(attemptedAt + TimeSpan.FromSeconds(30),
            SourceRefreshScheduler.GetNextDue(attemptedAt, 1, policy, "registry|one"));
        Assert.AreEqual(attemptedAt + TimeSpan.FromSeconds(60),
            SourceRefreshScheduler.GetNextDue(attemptedAt, 2, policy, "registry|one"));
        var exhausted = SourceRefreshScheduler.GetNextDue(attemptedAt, 3, policy, "registry|one");
        Assert.IsTrue(exhausted >= attemptedAt + policy.Interval);
        Assert.IsTrue(exhausted <= attemptedAt + policy.Interval + policy.Jitter);
        Assert.AreEqual(exhausted,
            SourceRefreshScheduler.GetNextDue(attemptedAt, 3, policy, "registry|one"));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ManualAndScheduledRefreshesCannotPublishCompetingObservations()
    {
        using var fixture = new Fixture();
        _ = await fixture.Service.CreateAsync(
            "coordinated",
            Registration("https://registry.example/v1/index.json") with
            {
                RefreshPolicy = new SourceRegistryRefreshPolicy
                {
                    PeriodicEnabled = true,
                    Interval = TimeSpan.FromMinutes(1),
                    Jitter = TimeSpan.Zero
                }
            },
            default);
        fixture.EnqueueSuccessfulRefresh("https://registry.example/v1");
        fixture.Documents.PauseNextRequest = true;

        var manual = fixture.Service.RefreshAsync("coordinated", default);
        await fixture.Documents.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var scheduled = fixture.Scheduler.RunDueRegistriesAsync(default);
        fixture.Documents.ReleaseRequest.TrySetResult(true);
        await Task.WhenAll(manual, scheduled);

        Assert.HasCount(2, fixture.Documents.Requests);
        Assert.HasCount(1, await fixture.Service.ListRefreshesAsync("coordinated", 10, default));
        var current = await fixture.Service.GetAsync("coordinated", default);
        Assert.AreEqual(SourceRegistryRefreshTrigger.Manual, current!.Observed.Definition.LastTrigger);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task CallerCancellationDoesNotPublishARefreshFailure()
    {
        using var fixture = new Fixture();
        _ = await fixture.Service.CreateAsync(
            "cancelled",
            Registration("https://registry.example/v1/index.json") with
            {
                RefreshPolicy = new SourceRegistryRefreshPolicy
                {
                    PeriodicEnabled = true,
                    Interval = TimeSpan.FromMinutes(1),
                    Timeout = TimeSpan.FromMinutes(1),
                    Jitter = TimeSpan.Zero
                }
            },
            default);
        fixture.Documents.PauseNextRequest = true;
        using var cancellation = new CancellationTokenSource();

        var scheduled = fixture.Scheduler.RunDueRegistriesAsync(cancellation.Token);
        await fixture.Documents.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => scheduled);

        var state = await fixture.Service.GetAsync("cancelled", default);
        Assert.AreEqual(SourceRegistryObservedStatus.NeverFetched, state!.Observed.Definition.Status);
        Assert.IsNull(state.Observed.Definition.LastAttemptedAt);
        Assert.IsEmpty(await fixture.Service.ListRefreshesAsync("cancelled", 10, default));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DeletingRegistrationPreservesRefreshHistoryAndCachedObservation()
    {
        using var fixture = new Fixture();
        var created = await fixture.Service.CreateAsync(
            "community-history",
            Registration("https://registry.example/v1/index.json"),
            default);
        var shard = RegistryJson("compatible");
        var digest = new SourceRegistryReader().Read(shard, "registry-compatible.json").RegistryDigest;
        fixture.Documents.Enqueue(Document("https://registry.example/v1/index.json", "index.json", IndexJson(digest)));
        fixture.Documents.Enqueue(Document("https://registry.example/v1/registry-compatible.json", "registry-compatible.json", shard));
        var refreshed = await fixture.Service.RefreshAsync("community-history", default);
        var observationId = refreshed.Observed.Definition.Current!.Id;

        await fixture.Service.DeleteAsync("community-history", created.ETag, default);

        Assert.IsNull(await fixture.Service.GetAsync("community-history", default));
        Assert.IsNotNull(await fixture.Cache.GetAsync(observationId, default));
        var history = await fixture.Store.ListExactAsync<SourceRegistryRefreshRecordResource>(
            ResourceScopeRef.Instance,
            SourceRegistryKinds.SourceRegistryRefreshRecord,
            0,
            100,
            default);
        Assert.IsTrue(history.Any(value => value.Value.Definition.RegistrationUid == created.Value.Uid));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task OfficialRegistrationIsSeededOnceAndAdministratorOverridesArePreserved()
    {
        using var fixture = new Fixture();

        var seeded = await fixture.Service.EnsureOfficialAsync(default);
        _ = await fixture.Service.UpdateOfficialAsync(
            new Uri("https://registry.example/v1/index.yaml"),
            enabled: false,
            seeded.Registration.ETag,
            default);

        var afterUpgrade = await fixture.Service.EnsureOfficialAsync(default);

        Assert.AreEqual(SourceRegistryWellKnown.OfficialName, afterUpgrade.Registration.Name);
        Assert.AreEqual("https://registry.example/v1/index.yaml", afterUpgrade.Registration.Definition.IndexUrl.AbsoluteUri);
        Assert.IsFalse(afterUpgrade.Registration.Definition.Enabled);
        Assert.AreEqual(SourceRegistryObservedStatus.Disabled, afterUpgrade.Observed.Definition.Status);
        Assert.AreEqual(2, afterUpgrade.Registration.Generation);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task RefreshSelectsEveryCompatibleShardAndDoesNotFetchOtherDocuments()
    {
        using var fixture = new Fixture();
        await fixture.Service.EnsureOfficialAsync(default);
        var compatibleJson = RegistryJson("compatible");
        var compatibleYaml = RegistryYaml("prerelease");
        var jsonDigest = new SourceRegistryReader().Read(compatibleJson, "registry-compatible.json").RegistryDigest;
        var yamlDigest = new SourceRegistryReader().Read(compatibleYaml, "registry-prerelease.yaml").RegistryDigest;
        var index = IndexYaml(jsonDigest, yamlDigest);
        fixture.Documents.Enqueue(Document(SourceRegistryWellKnown.OfficialIndexUrl, "index.yaml", index, "\"index-v1\""));
        fixture.Documents.Enqueue(Document("https://registry.agentstration.io/v1/registry-compatible.json", "registry-compatible.json", compatibleJson));
        fixture.Documents.Enqueue(Document("https://registry.agentstration.io/v1/registry-prerelease.yaml", "registry-prerelease.yaml", compatibleYaml));

        var refreshed = await fixture.Service.RefreshOfficialAsync(default);

        Assert.AreEqual(SourceRegistryObservedStatus.Fresh, refreshed.Observed.Definition.Status);
        Assert.AreEqual(SourceRegistryRefreshOutcome.Succeeded, refreshed.Observed.Definition.LastOutcome);
        Assert.AreEqual(2, refreshed.Observed.Definition.Current!.Catalogs.Count);
        CollectionAssert.AreEqual(
            new[]
            {
                SourceRegistryWellKnown.OfficialIndexUrl,
                "https://registry.agentstration.io/v1/registry-compatible.json",
                "https://registry.agentstration.io/v1/registry-prerelease.yaml"
            },
            fixture.Documents.Requests.Select(value => value.Url.AbsoluteUri).ToArray());
        var cached = await fixture.Cache.GetAsync(refreshed.Observed.Definition.Current.Id, default);
        Assert.IsNotNull(cached);
        Assert.AreEqual(2, cached.Catalogs.Count);
        Assert.AreEqual(1, (await fixture.Service.ListRefreshesAsync(SourceRegistryWellKnown.OfficialName, 10, default)).Count);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task FailedReplacementPreservesLastKnownGoodAndRecordsActionableState()
    {
        using var fixture = new Fixture();
        await fixture.Service.EnsureOfficialAsync(default);
        var shard = RegistryJson("compatible");
        var digest = new SourceRegistryReader().Read(shard, "registry-compatible.json").RegistryDigest;
        fixture.Documents.Enqueue(Document(SourceRegistryWellKnown.OfficialIndexUrl, "index.json", IndexJson(digest), "\"index-v1\""));
        fixture.Documents.Enqueue(Document("https://registry.agentstration.io/v1/registry-compatible.json", "registry-compatible.json", shard));
        var first = await fixture.Service.RefreshOfficialAsync(default);
        var observationId = first.Observed.Definition.Current!.Id;
        fixture.Documents.Failure = new SourceRetrievalException("source_registry_timeout", "The registry request timed out.");

        var failure = await Assert.ThrowsAsync<SourceRegistryOperationException>(() => fixture.Service.RefreshOfficialAsync(default));
        var afterFailure = await fixture.Service.GetAsync(SourceRegistryWellKnown.OfficialName, default);

        Assert.AreEqual("source_registry_timeout", failure.Code);
        Assert.AreEqual(SourceRegistryObservedStatus.Stale, afterFailure!.Observed.Definition.Status);
        Assert.AreEqual(SourceRegistryRefreshOutcome.Unavailable, afterFailure.Observed.Definition.LastOutcome);
        Assert.AreEqual("source_registry_timeout", afterFailure.Observed.Definition.LastErrorCode);
        Assert.AreEqual(observationId, afterFailure.Observed.Definition.Current!.Id);
        Assert.IsNotNull(await fixture.Cache.GetAsync(observationId, default));
        Assert.AreEqual(2, (await fixture.Service.ListRefreshesAsync(SourceRegistryWellKnown.OfficialName, 10, default)).Count);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task NotModifiedSendsValidatorsAndKeepsCatalogueProvenance()
    {
        using var fixture = new Fixture();
        await fixture.Service.EnsureOfficialAsync(default);
        var shard = RegistryJson("compatible");
        var digest = new SourceRegistryReader().Read(shard, "registry-compatible.json").RegistryDigest;
        var lastModified = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);
        fixture.Documents.Enqueue(Document(SourceRegistryWellKnown.OfficialIndexUrl, "index.json", IndexJson(digest), "\"index-v1\"", lastModified));
        fixture.Documents.Enqueue(Document("https://registry.agentstration.io/v1/registry-compatible.json", "registry-compatible.json", shard));
        var first = await fixture.Service.RefreshOfficialAsync(default);
        fixture.Documents.Enqueue(new(
            new Uri(SourceRegistryWellKnown.OfficialIndexUrl),
            new Uri(SourceRegistryWellKnown.OfficialIndexUrl),
            "index.json",
            "\"index-v1\"",
            lastModified,
            true,
            null));

        var second = await fixture.Service.RefreshOfficialAsync(default);
        var conditional = fixture.Documents.Requests.Last();

        Assert.AreEqual("\"index-v1\"", conditional.ETag);
        Assert.AreEqual(lastModified, conditional.LastModified);
        Assert.AreEqual(SourceRegistryRefreshOutcome.NotModified, second.Observed.Definition.LastOutcome);
        Assert.AreEqual(first.Observed.Definition.Current!.Id, second.Observed.Definition.Current!.Id);
        Assert.AreEqual(first.Observed.Definition.Current.Catalogs[0], second.Observed.Definition.Current.Catalogs[0]);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task MissingCompatibleShardHasAnExplicitState()
    {
        using var fixture = new Fixture { Version = { CurrentVersion = "2.0.0" } };
        await fixture.Service.EnsureOfficialAsync(default);
        var shard = RegistryJson("compatible");
        var digest = new SourceRegistryReader().Read(shard, "registry-compatible.json").RegistryDigest;
        fixture.Documents.Enqueue(Document(SourceRegistryWellKnown.OfficialIndexUrl, "index.json", IndexJson(digest)));

        var failure = await Assert.ThrowsAsync<SourceRegistryOperationException>(() => fixture.Service.RefreshOfficialAsync(default));
        var state = await fixture.Service.GetAsync(SourceRegistryWellKnown.OfficialName, default);

        Assert.AreEqual("no_compatible_registry_catalog", failure.Code);
        Assert.AreEqual(SourceRegistryObservedStatus.NoCompatibleCatalog, state!.Observed.Definition.Status);
        Assert.AreEqual(1, fixture.Documents.Requests.Count);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DigestMismatchCannotBecomeTheCurrentObservation()
    {
        using var fixture = new Fixture();
        await fixture.Service.EnsureOfficialAsync(default);
        var shard = RegistryJson("compatible");
        fixture.Documents.Enqueue(Document(
            SourceRegistryWellKnown.OfficialIndexUrl,
            "index.json",
            IndexJson("sha256:1111111111111111111111111111111111111111111111111111111111111111")));
        fixture.Documents.Enqueue(Document(
            "https://registry.agentstration.io/v1/registry-compatible.json",
            "registry-compatible.json",
            shard));

        var failure = await Assert.ThrowsAsync<SourceRegistryOperationException>(() => fixture.Service.RefreshOfficialAsync(default));
        var state = await fixture.Service.GetAsync(SourceRegistryWellKnown.OfficialName, default);

        Assert.AreEqual("source_registry_catalog_digest_mismatch", failure.Code);
        Assert.AreEqual(SourceRegistryObservedStatus.Invalid, state!.Observed.Definition.Status);
        Assert.IsNull(state.Observed.Definition.Current);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DisabledRegistrationDoesNotReachTheNetwork()
    {
        using var fixture = new Fixture();
        var seeded = await fixture.Service.EnsureOfficialAsync(default);
        _ = await fixture.Service.UpdateOfficialAsync(
            seeded.Registration.Definition.IndexUrl,
            enabled: false,
            seeded.Registration.ETag,
            default);

        var failure = await Assert.ThrowsAsync<SourceRegistryOperationException>(() => fixture.Service.RefreshOfficialAsync(default));
        var state = await fixture.Service.GetAsync(SourceRegistryWellKnown.OfficialName, default);

        Assert.AreEqual("source_registry_disabled", failure.Code);
        Assert.AreEqual(SourceRegistryObservedStatus.Disabled, state!.Observed.Definition.Status);
        Assert.IsEmpty(fixture.Documents.Requests);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DiscoveryMergesEqualObservationsAndReportsDigestConflicts()
    {
        using var fixture = new Fixture();
        await AddAndRefreshAsync(fixture, "trusted-a", "https://a.example/v1",
            SourceRegistryTrustPolicy.Trusted, SourceRegistryPublisherStatuses.Verified, RegistryManifestDigest);
        await AddAndRefreshAsync(fixture, "trusted-b", "https://b.example/v1",
            SourceRegistryTrustPolicy.Trusted, SourceRegistryPublisherStatuses.Verified, RegistryManifestDigest);

        var merged = await fixture.Discovery.SearchAsync(new(), default);

        Assert.AreEqual(1, merged.Total);
        Assert.AreEqual(2, merged.Value.Single().Versions.Single().Observations.Count);
        Assert.IsFalse(merged.Value.Single().Versions.Single().Conflicted);
        Assert.IsTrue(merged.Value.Single().Versions.Single().Observations.All(value => value.IsCatalogLatest));

        await AddAndRefreshAsync(fixture, "conflicting", "https://c.example/v1",
            SourceRegistryTrustPolicy.Trusted, SourceRegistryPublisherStatuses.Verified,
            "sha256:1111111111111111111111111111111111111111111111111111111111111111");
        var conflict = await fixture.Discovery.SearchAsync(new() { ConflictsOnly = true }, default);

        Assert.AreEqual(1, conflict.Total);
        Assert.IsTrue(conflict.Value.Single().Versions.Single().Conflicted);
        Assert.AreEqual(3, conflict.Value.Single().Versions.Single().Observations.Count);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ExactObservationImportIsIdempotentAndRetainsRegistryProvenance()
    {
        using var fixture = new Fixture();
        var manifest = SourceManifest();
        var digest = new SourceManifestReader().Read(manifest).Digest;
        await AddAndRefreshAsync(fixture, "trusted", "https://registry.example/v1",
            SourceRegistryTrustPolicy.Trusted, SourceRegistryPublisherStatuses.Verified, digest);
        var selection = (await fixture.Discovery.SearchAsync(new(), default)).Value
            .Single().Versions.Single().Observations.Single().Selection;
        fixture.Documents.Enqueue(Document(
            "https://registry.example/v1/sources/agentstration/sample/1/source.yaml",
            "source.yaml", manifest, "\"manifest-1\""));

        var imported = await fixture.Discovery.ImportAsync(selection, ResourceScopeRef.Instance, default);

        Assert.AreEqual(SourceImportOutcome.Created, imported.Outcome);
        Assert.AreEqual(selection, imported.Version.Definition.Origin!.Registry!.Selection);
        Assert.IsTrue(string.Equals(digest,
            imported.Version.Definition.Origin.Registry.ExpectedManifestDigest, StringComparison.Ordinal));
        Assert.AreEqual("\"manifest-1\"", imported.Version.Definition.Origin.Registry.ManifestETag);

        fixture.UnlistedRegistry = selection.RegistrationUid;
        Assert.AreEqual(0, (await fixture.Discovery.SearchAsync(new(), default)).Total);
        Assert.IsEmpty(await fixture.Discovery.ListPublishersAsync(default));
        Assert.IsNotNull((await fixture.Service.GetAsync("trusted", default))?.Observed.Definition.Current);

        fixture.Documents.Enqueue(Document(
            "https://registry.example/v1/sources/agentstration/sample/1/source.yaml",
            "source.yaml", manifest, "\"manifest-1\""));
        var repeated = await fixture.Discovery.ImportAsync(selection, ResourceScopeRef.Instance, default);

        Assert.AreEqual(SourceImportOutcome.Unchanged, repeated.Outcome);
        Assert.AreEqual(imported.Version.Uid, repeated.Version.Uid);
        Assert.AreEqual(imported.Source.Configuration.ETag, repeated.Source.Configuration.ETag);
        Assert.AreEqual(1, (await fixture.Sources.ListVersionsExactAsync(
            ResourceScopeRef.Instance, "agentstration", "sample", default)).Count);
        var refresh = await Assert.ThrowsAsync<SourceValidationException>(() => fixture.Sources.RefreshExactAsync(
            ResourceScopeRef.Instance, "agentstration", "sample", SourceRefreshTrigger.Manual, default));
        Assert.AreEqual("source_registry_origin_requires_exact_import", refresh.Code);
        Assert.AreEqual(2, fixture.Audit.Entries.Count(value =>
            value.Action == SecurityAuditActions.SourceRegistrySourceImported
            && value.Outcome == SecurityAuditOutcome.Succeeded));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ExactImportRejectsUntrustedConflictedAndEvictedSelections()
    {
        using var fixture = new Fixture();
        await AddAndRefreshAsync(fixture, "untrusted", "https://untrusted.example/v1",
            SourceRegistryTrustPolicy.Untrusted, SourceRegistryPublisherStatuses.Verified, RegistryManifestDigest);
        var untrusted = (await fixture.Discovery.SearchAsync(new(), default)).Value
            .Single().Versions.Single().Observations.Single().Selection;
        var denied = await Assert.ThrowsAsync<SourceRegistryOperationException>(() =>
            fixture.Discovery.ImportAsync(untrusted, ResourceScopeRef.Instance, default));
        Assert.AreEqual("source_registry_selection_policy_denied", denied.Code);

        using var conflictFixture = new Fixture();
        await AddAndRefreshAsync(conflictFixture, "trusted-a", "https://a.example/v1",
            SourceRegistryTrustPolicy.Trusted, SourceRegistryPublisherStatuses.Verified, RegistryManifestDigest);
        await AddAndRefreshAsync(conflictFixture, "trusted-b", "https://b.example/v1",
            SourceRegistryTrustPolicy.Trusted, SourceRegistryPublisherStatuses.Verified,
            "sha256:1111111111111111111111111111111111111111111111111111111111111111");
        var conflict = (await conflictFixture.Discovery.SearchAsync(new(), default)).Value
            .Single().Versions.Single().Observations.First().Selection;
        var rejected = await Assert.ThrowsAsync<SourceRegistryOperationException>(() =>
            conflictFixture.Discovery.ImportAsync(conflict, ResourceScopeRef.Instance, default));
        Assert.AreEqual("source_registry_selection_conflicted", rejected.Code);

        var observation = (await conflictFixture.Service.GetAsync("trusted-a", default))!.Observed.Definition.Current!;
        await conflictFixture.Cache.RemoveAsync(observation.Id, default);
        var evicted = await Assert.ThrowsAsync<SourceRegistryOperationException>(() =>
            conflictFixture.Discovery.ImportAsync(conflict, ResourceScopeRef.Instance, default));
        Assert.AreEqual("source_registry_selection_evicted", evicted.Code);
    }

    private static string SourceManifest() => """
        apiVersion: agentstration.io/v1
        kind: SourceVersion
        metadata:
          name: sample
        definition:
          version: '1'
          displayName: Sample
          publisher:
            name: agentstration
          bindings: []
          channels: []
          catalogs: []
        """;

    private static SourceRegistryRegistrationResource RegistrationResource(string name, string indexUrl) => new()
    {
        Uid = Guid.NewGuid(),
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = SourceRegistryKinds.SourceRegistryRegistration,
        Metadata = new ResourceMetadata { Name = name },
        ScopeRef = ResourceScopeRef.Instance,
        Definition = Registration(indexUrl)
    };

    private static SourceVersionResource SourceVersion(string digest) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = SourceResourceKinds.SourceVersion,
        Metadata = new ResourceMetadata { Name = "sample-1" },
        Definition = new SourceVersionProperties
        {
            SourceUid = Guid.NewGuid(),
            SourceName = "sample",
            Publisher = "agentstration",
            Version = "1",
            ManifestDigest = digest,
            RawManifest = "test",
            ImportedAt = DateTimeOffset.UnixEpoch,
            PublishedDefinition = new PublishedSourceVersionDefinition
            {
                Version = "1",
                Publisher = new SourcePublisher { Name = "agentstration" }
            }
        }
    };

    private static async Task AddAndRefreshAsync(
        Fixture fixture,
        string name,
        string baseUrl,
        SourceRegistryTrustPolicy policy,
        string publisherStatus,
        string manifestDigest)
    {
        _ = await fixture.Service.CreateAsync(name, Registration($"{baseUrl}/index.json") with { TrustPolicy = policy }, default);
        var shard = RegistryJson(name, publisherStatus, manifestDigest);
        var digest = new SourceRegistryReader().Read(shard, "registry-compatible.json").RegistryDigest;
        fixture.Documents.Enqueue(Document($"{baseUrl}/index.json", "index.json", IndexJson(digest)));
        fixture.Documents.Enqueue(Document($"{baseUrl}/registry-compatible.json", "registry-compatible.json", shard));
        _ = await fixture.Service.RefreshAsync(name, default);
    }

    private static string RegistryYaml(string name) => $$"""
        apiVersion: agentstration.io/v1
        kind: SourceRegistry
        metadata:
          name: {{name}}
        definition:
          publishers:
            - name: agentstration
              status: Official
          sources:
            - publisher: agentstration
              name: sample
              latest: '1'
              versions:
                - version: '1'
                  manifestUrl: sources/agentstration/sample/1/source.yaml
                  manifestDigest: sha256:4b2aa0694ee27bc2b53b49cd52e5c221838f9ceed304fbd15c42ae26e2273b7d
        """;

    private static string IndexYaml(string jsonDigest, string yamlDigest) => $$"""
        apiVersion: agentstration.io/v1
        kind: SourceRegistryIndex
        metadata:
          name: official
        definition:
          catalogs:
            - name: compatible
              compatibility:
                agentstration:
                  minVersion: 0.2.0
                  maxVersionExclusive: 0.3.0
              registryUrl: registry-compatible.json
              registryDigest: {{jsonDigest}}
            - name: prerelease
              compatibility:
                agentstration:
                  minVersion: 0.2.0-alpha.1
                  maxVersionExclusive: 0.3.0
              registryUrl: registry-prerelease.yaml
              registryDigest: {{yamlDigest}}
            - name: future
              compatibility:
                agentstration:
                  minVersion: 1.0.0
              registryUrl: registry-future.json
              registryDigest: {{jsonDigest}}
        """;

    [TestMethod]
    [TestCategory("Component")]
    public async Task ScheduledRefreshTimeoutIsBoundedAndRecorded()
    {
        var clock = new RefreshDeadlineClock();
        using var fixture = new Fixture(clock);
        _ = await fixture.Service.CreateAsync(
            "timeout",
            Registration("https://registry.example/v1/index.json") with
            {
                RefreshPolicy = new SourceRegistryRefreshPolicy
                {
                    PeriodicEnabled = true,
                    Interval = TimeSpan.FromMinutes(1),
                    Timeout = TimeSpan.FromSeconds(1),
                    Jitter = TimeSpan.Zero
                }
            },
            default);
        fixture.Documents.PauseNextRequest = true;

        var refresh = fixture.Scheduler.RunDueRegistriesAsync(default);
        await fixture.Documents.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.FireAfter(TimeSpan.FromSeconds(1));
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));

        var state = await fixture.Service.GetAsync("timeout", default);
        Assert.AreEqual(SourceRegistryObservedStatus.RefreshFailed, state!.Observed.Definition.Status);
        Assert.AreEqual("source_registry_refresh_timeout", state.Observed.Definition.LastErrorCode);
        Assert.AreEqual(1, state.Observed.Definition.ConsecutiveFailures);
        var history = await fixture.Service.ListRefreshesAsync("timeout", 10, default);
        Assert.HasCount(1, history);
        Assert.AreEqual(SourceRegistryRefreshTrigger.Scheduled, history[0].Definition.Trigger);
        Assert.AreEqual(1000L, history[0].Definition.DurationMilliseconds);
    }
}
