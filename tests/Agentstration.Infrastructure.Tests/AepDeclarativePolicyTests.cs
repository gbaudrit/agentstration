using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Security.Contracts;
using Agentstration.Web.Hosting;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class AepDeclarativePolicyTests
{
    [TestMethod]
    public async Task ExplicitBootstrapProfileRequiresItsExactAdministratorPolicyAndPinsItsRevision()
    {
        var fixture = new Fixture();
        var profile = Fixture.Profile;
        var request = fixture.Request;
        var enrollment = new AepEnrollmentRequestResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.AepEnrollmentRequest,
            Metadata = new() { Name = request.InstanceId.ToString("N") },
            ScopeRef = request.TargetScope,
            Uid = Guid.NewGuid(),
            Generation = 3,
            Definition = new()
            {
                InstanceId = request.InstanceId,
                ExtensionId = request.ExtensionId,
                ExtensionName = "Fixture",
                ExtensionVersion = request.ExtensionVersion,
                Endpoint = request.Endpoint,
                TargetScopeRef = request.TargetScope,
                State = AepEnrollmentState.Available
            }
        };
        fixture.Store.Add(enrollment);
        var installed = new BootstrapAepInstallationPin(request.ExtensionId, request.ExtensionVersion, request.InstanceId,
            new(Guid.NewGuid(), 1, "registration-etag"), new(enrollment.Uid, enrollment.Generation, "etag"));
        var origin = new BootstrapAepCataloguePin(installed, request.Catalogue.Namespace, request.Catalogue.Version, request.Catalogue.Digest);
        var selected = new BootstrapAepProfilePin(origin, profile.Name, profile.Version, profile.Locale, profile.Digest);
        var evidence = new BootstrapProfileRevisionEvidence(selected.Name, selected.Version, selected.Digest, "native", null, [])
        { Aep = new(selected, []) };
        var actor = fixture.Administrator.PrincipalId;
        var plan = BootstrapDeclarativePlanBuilder.Build(actor, new(BootstrapDeclarativeSelectionMode.Explicit, 2),
            new(BootstrapProfileScope.Instance, request.TargetScope, null), null, [evidence], [], [], default);
        var management = new BootstrapProfileManagementService(null!, null!, null!, Mock.Of<IIdentityStore>(), Mock.Of<IPlatformAuthorizationService>(),
            fixture.Current, fixture.Store, Mock.Of<ISecurityAuditWriter>(), TimeProvider.System, new(), aepPolicies: fixture.Policies);
        var initial = await fixture.SaveAsync();
        var refusal = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => management.AuthorizeExplicitAepPlanAsync(plan, request.PolicyName, default));
        Assert.AreEqual("enrollment_policy_denied", refusal.Message);

        var definition = fixture.Definition with
        { DeclarativeProvisioning = fixture.Definition.DeclarativeProvisioning! with { ExplicitProfiles = [profile] } };
        var allowed = await fixture.SaveAsync(definition, initial.ETag);
        var approved = await management.AuthorizeExplicitAepPlanAsync(plan, request.PolicyName, default);
        Assert.AreEqual(allowed.Value.Generation, approved.ExplicitAep?.Decisions.Single().Policy.Generation);
        Assert.AreEqual(profile, approved.ExplicitAep?.Decisions.Single().Request.Profile);
        Assert.AreEqual(approved.Fingerprint, (await management.AuthorizeExplicitAepPlanAsync(plan, request.PolicyName, default)).Fingerprint);
        var updated = await fixture.SaveAsync(definition, allowed.ETag);
        var next = await management.AuthorizeExplicitAepPlanAsync(plan, request.PolicyName, default);
        Assert.AreEqual(updated.Value.Generation, next.ExplicitAep?.Decisions.Single().Policy.Generation);
        Assert.AreNotEqual(approved.Fingerprint, next.Fingerprint);
    }

    [TestMethod]
    [DataRow("installation")]
    [DataRow("extension")]
    [DataRow("version")]
    [DataRow("endpoint")]
    [DataRow("origin")]
    [DataRow("target")]
    [DataRow("dependency")]
    [DataRow("budget")]
    public async Task RequiredDependencyAuthorityRefusesDriftInEveryPinnedDimension(string drift)
    {
        var fixture = new Fixture();
        var policy = await fixture.SaveAsync();
        using var system = fixture.Current.PushSystem();
        var exact = fixture.Request with { Operation = ExtensionDeclarativeOperation.RequiredDependency, Dependency = Fixture.Dependency };
        var granted = await fixture.Policies.AuthorizeDeclarativeAsync(exact, default);
        Assert.AreEqual(policy.Value.Uid, granted.Policy.Uid);
        Assert.AreEqual(policy.ETag, granted.Policy.ETag);
        Assert.AreEqual(2, granted.MaximumEffects);
        Assert.AreEqual(60, granted.TimeoutSeconds);

        var changed = drift switch
        {
            "installation" => exact with { InstanceId = Guid.NewGuid() },
            "extension" => exact with { ExtensionId = "extension.third-party" },
            "version" => exact with { ExtensionVersion = "2.0.0" },
            "endpoint" => exact with { Endpoint = new("https://other.example/") },
            "origin" => exact with { Catalogue = exact.Catalogue with { Digest = "sha256:" + new string('b', 64) } },
            "target" => exact with { TargetScope = ResourceScopeRef.Workspace(Guid.NewGuid()) },
            "dependency" => exact with { Dependency = Fixture.Dependency with { Name = "unrelated" } },
            "budget" => exact with { EffectCount = 3 },
            _ => throw new ArgumentOutOfRangeException(nameof(drift))
        };
        var refusal = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => fixture.Policies.AuthorizeDeclarativeAsync(changed, default));
        Assert.AreEqual("enrollment_policy_denied", refusal.Code);
    }

    [TestMethod]
    public async Task ExactDeclarativePolicyLeavesLegacyAssignmentsSeparateAndDoesNotAuthorizeProfilesByDefault()
    {
        var fixture = new Fixture();
        _ = await fixture.SaveAsync();
        using var system = fixture.Current.PushSystem();
        Assert.IsNull(await fixture.Policies.SelectAsync(fixture.Request.ExtensionId, fixture.Request.InstanceId, default));
        Assert.AreEqual("configuration", (await fixture.Policies.SelectAsync(fixture.Request.ExtensionId, Guid.NewGuid(), default))!.PolicyName);
        _ = await fixture.Policies.AuthorizeDeclarativeAsync(fixture.Request, default);

        var profile = fixture.Request with { Operation = ExtensionDeclarativeOperation.ExplicitProfile, Profile = Fixture.Profile };
        var refusal = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => fixture.Policies.AuthorizeDeclarativeAsync(profile, default));
        Assert.AreEqual("enrollment_policy_denied", refusal.Code);
    }

    [TestMethod]
    public async Task StartupResolvesOnlyTheDeclarativePoliciesItsPlansActuallySelect()
    {
        var fixture = new Fixture();
        fixture.Store.Add(new ExtensionEnrollmentPolicyResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.ExtensionEnrollmentPolicy,
            Metadata = new() { Name = fixture.Request.PolicyName },
            ScopeRef = ResourceScopeRef.Instance,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = fixture.Definition with
            {
                DeclarativeProvisioning = fixture.Definition.DeclarativeProvisioning! with { TargetLevel = "/tenants/absent/workspaces/later" }
            }
        });
        using var system = fixture.Current.PushSystem();

        await fixture.Policies.ValidateTargetsAsync(default);
        Assert.IsNull(await fixture.Policies.SelectAsync(fixture.Request.ExtensionId, fixture.Request.InstanceId, default));
        var blocked = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => fixture.Policies.AuthorizeDeclarativeAsync(fixture.Request, default));
        Assert.AreEqual("enrollment_target_missing", blocked.Code);
    }

    [TestMethod]
    public async Task AdministratorCanSelectOneExactOptionalProfileAndReplacementInvalidatesThePriorDecision()
    {
        var fixture = new Fixture();
        var initial = await fixture.SaveAsync();
        ExtensionDeclarativePolicyDecision approval;
        using (fixture.Current.PushSystem())
            approval = await fixture.Policies.AuthorizeDeclarativeAsync(fixture.Request, default);
        var replacement = fixture.Definition with
        {
            DeclarativeProvisioning = fixture.Definition.DeclarativeProvisioning! with { ExplicitProfiles = [Fixture.Profile] }
        };
        var changed = await fixture.SaveAsync(replacement, initial.ETag);
        Assert.AreEqual(initial.Value.Uid, changed.Value.Uid);
        Assert.IsGreaterThan(initial.Value.Generation, changed.Value.Generation);
        using var system = fixture.Current.PushSystem();
        var stale = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => fixture.Policies.RevalidateDeclarativeAsync(approval, default));
        Assert.AreEqual("enrollment_policy_changed", stale.Code);
        var chosen = fixture.Request with { Operation = ExtensionDeclarativeOperation.ExplicitProfile, Profile = Fixture.Profile };
        _ = await fixture.Policies.AuthorizeDeclarativeAsync(chosen, default);
        var unselected = chosen with { Profile = Fixture.Profile with { Name = "unselected" } };
        _ = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => fixture.Policies.AuthorizeDeclarativeAsync(unselected, default));
    }

    [TestMethod]
    public async Task CreatingDeclarativeAuthorityRequiresTheAdministratorOrTrustedStartupPath()
    {
        var fixture = new Fixture();
        using (fixture.Current.PushSystem())
        {
            var resource = new ExtensionEnrollmentPolicyResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionEnrollmentPolicy,
                Metadata = new() { Name = fixture.Request.PolicyName },
                Definition = fixture.Definition
            };
            var denied = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() => fixture.Policies.CreateAsync(resource, default));
            Assert.AreEqual("enrollment_policy_authority_required", denied.Code);
            Assert.IsNull(await fixture.Policies.GetAsync(fixture.Request.PolicyName, default));
            await fixture.Policies.CreateConfiguredDeclarativeAsync(resource, default);
        }

        var ordinary = fixture.Administrator with { PrincipalId = Guid.NewGuid() };
        using (fixture.Current.Push(ordinary))
            _ = await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
                fixture.Policies.SaveAdministratorDeclarativeAsync(ordinary, fixture.Request.PolicyName, fixture.Definition, null, default));

        using var caller = fixture.Current.Push(fixture.Administrator);
        var saved = await fixture.Policies.GetAdministratorDeclarativeAsync(fixture.Administrator, fixture.Request.PolicyName, default);
        Assert.AreEqual(ResourceScopeRef.Instance, saved.Value.ScopeRef);
        var required = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() =>
            fixture.Policies.SaveAdministratorDeclarativeAsync(fixture.Administrator, fixture.Request.PolicyName, fixture.Definition, null, default));
        Assert.AreEqual("enrollment_policy_revision_required", required.Code);
        _ = await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            fixture.Policies.SaveAdministratorDeclarativeAsync(fixture.Administrator, fixture.Request.PolicyName, fixture.Definition, "obsolete", default));
    }

    private sealed class Fixture
    {
        private static readonly ExtensionDeclarativeCatalogueOrigin Catalogue = new("released", "1.0.0", "sha256:" + new string('a', 64));
        public static ResourceAddress Dependency { get; } = new(ResourceNamespace.Default, "Parameter", "required");
        public static ExtensionDeclarativeProfileIdentity Profile { get; } = new("chosen", "1.0.0+build", "neutral", "sha256:" + new string('c', 64));
        public RequestContext Administrator { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        public CurrentRequestContext Current { get; } = new();
        public MemoryResourceStore Store { get; }
        public ExtensionEnrollmentPolicyService Policies { get; }
        public ExtensionDeclarativePolicyRequest Request { get; } = new("planned", "extension.planned", Guid.NewGuid(), "1.2.3",
            new("https://exact.example/"), ResourceScopeRef.Instance, Catalogue, ExtensionDeclarativeOperation.Enroll, 1);
        public ExtensionEnrollmentPolicyProperties Definition => new()
        {
            ExtensionId = Request.ExtensionId,
            InstanceId = Request.InstanceId,
            DeclarativeProvisioning = new()
            {
                TargetLevel = "/instance",
                ExtensionVersion = Request.ExtensionVersion,
                Endpoint = Request.Endpoint,
                Catalogue = Request.Catalogue,
                AllowAutomaticEnrollment = true,
                RequiredDependencies = [Dependency],
                MaximumEffects = 2,
                TimeoutSeconds = 60
            }
        };

        public Fixture()
        {
            var platform = new Mock<IPlatformAuthorizationService>();
            platform.Setup(value => value.IsPlatformAdministratorAsync(Administrator.PrincipalId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            Store = new(Current);
            Policies = new(Store, Mock.Of<IIdentityStore>(), Current, new() { AutoEnrollmentLevel = "/instance" }, platform.Object);
        }

        public async Task<StoredResource<ExtensionEnrollmentPolicyResource>> SaveAsync(ExtensionEnrollmentPolicyProperties? definition = null,
            string? expectedETag = null)
        {
            using var caller = Current.Push(Administrator);
            return await Policies.SaveAdministratorDeclarativeAsync(Administrator, Request.PolicyName, definition ?? Definition, expectedETag, default);
        }
    }
}
