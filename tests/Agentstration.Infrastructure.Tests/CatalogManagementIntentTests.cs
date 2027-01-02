using Agentstration.Extensions.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class CatalogManagementIntentTests
{
    private const ResourceManifestManagementIntent Managed = ResourceManifestManagementIntent.ExtensionManaged;

    [TestMethod]
    public void EditableCatalogueCannotAcquireAnAmbientManagerOrSupplyItsOwn()
    {
        CatalogManagementIntent.RequireEditable(ResourceManifestManagementIntent.Editable, null);
        AssertIssue("catalog_management_authority_unavailable", () => CatalogManagementIntent.RequireEditable(
            ResourceManifestManagementIntent.Editable, ResourceGovernance.Core("fixture")));
        AssertIssue("catalog_management_authority_unavailable", () => CatalogManagementIntent.RequireEditable(Managed, null));
        AssertIssue("catalog_management_authority_unavailable", () => CatalogManagementIntent.PrepareExtension(
            Managed, null, ResourceScopeRef.Instance, ResourceGovernance.Extension("fixture", "extension.public", null)));
    }

    [TestMethod]
    public async Task VerifiedOwnerKeepsOriginalApplicationProvenanceAcrossReplay()
    {
        var fixture = new Fixture();
        var installation = await fixture.ResolveAsync();
        var originalApplication = fixture.Application("first-profile");
        var laterApplication = fixture.Application("later-profile");
        var original = CatalogManagementIntent.PrepareExtension(Managed, installation, fixture.Target, null, originalApplication);

        Assert.AreEqual(fixture.Selector.InstanceId, installation.InstanceId);
        Assert.AreEqual($"{fixture.Target.Value}/{ExtensionKinds.ExtensionRegistration}/default/{fixture.Registration.Name}",
            original.ManagedBy?.Reference);
        Assert.AreEqual(ResourceManagementAuthorityKind.ExtensionInstallation, original.ManagedBy?.Kind);
        Assert.AreEqual(fixture.Selector.Id, original.Origin.Reference);
        Assert.IsNull(original.Origin.Version);
        Assert.IsNull(original.ManagedBy?.Version);
        Assert.AreEqual(originalApplication, original.AppliedBy);

        var recorded = ResourceGovernance.Extension(original.ManagedBy!.Reference, fixture.Selector.Id, "1.2.0") with
        {
            AppliedBy = originalApplication
        };
        var replay = CatalogManagementIntent.PrepareExtension(Managed, installation, fixture.Target, recorded, laterApplication,
            (recorded, installation.Fingerprint));

        Assert.AreEqual(recorded, replay);
    }

    [TestMethod]
    public async Task ExtensionPreparationRefusesCompetingAndUnmanagedOwners()
    {
        var fixture = new Fixture();
        var installation = await fixture.ResolveAsync();
        var competing = ResourceGovernance.Extension("other-registration", fixture.Selector.Id, null);

        AssertIssue("catalog_management_authority_mismatch", () => CatalogManagementIntent.PrepareExtension(
            Managed, installation, fixture.Target, competing));
        AssertIssue("catalog_management_authority_mismatch", () => CatalogManagementIntent.PrepareExtension(
            Managed, installation, fixture.Target, null, existing: (competing, installation.Fingerprint)));
        AssertIssue("catalog_management_authority_mismatch", () => CatalogManagementIntent.PrepareExtension(
            Managed, installation, fixture.Target, null, existing: (ResourceGovernance.User, installation.Fingerprint)));
        AssertIssue("catalog_management_authority_unavailable", () => CatalogManagementIntent.PrepareExtension(
            ResourceManifestManagementIntent.Editable, installation, fixture.Target, null));
    }

    [TestMethod]
    public async Task ReplacementAtTheSameRegistrationAddressCannotReuseTheRecordedOwner()
    {
        var fixture = new Fixture();
        var first = await fixture.ResolveAsync();
        var recorded = CatalogManagementIntent.PrepareExtension(Managed, first, fixture.Target, null);
        fixture.Registration = fixture.Registration with { Uid = new Guid("488eb4c3-5650-458a-918b-b4b0fb8d85bd") };
        var replacement = await fixture.ResolveAsync();

        Assert.AreEqual(first.Authority, replacement.Authority);
        Assert.AreNotEqual(first.Fingerprint, replacement.Fingerprint);
        AssertIssue("catalog_management_authority_mismatch", () => CatalogManagementIntent.PrepareExtension(
            Managed, replacement, fixture.Target, null, existing: (recorded, first.Fingerprint)));
    }

    [TestMethod]
    public async Task CatalogueOwnerRequiresAnAvailableExplicitEnrollmentAtTheExactApprovedTarget()
    {
        var fixture = new Fixture();
        var other = ResourceScopeRef.Workspace(new Guid("64a27a82-d705-4df1-95c8-1bc4f668e929"));
        var verified = await fixture.ResolveAsync();

        var omitted = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() => fixture.ResolveAsync(
            fixture.Selector with { InstanceId = null }));
        Assert.AreEqual("extension_selector_invalid", omitted.Code);
        var wrongTarget = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() => fixture.ResolveAsync(target: other));
        Assert.AreEqual("extension_unavailable", wrongTarget.Code);
        AssertIssue("catalog_management_authority_mismatch", () => CatalogManagementIntent.PrepareExtension(
            Managed, verified, other, null));
        AssertIssue("catalog_management_authority_mismatch", () => CatalogManagementIntent.PrepareExtension(
            Managed, verified, fixture.Target, null, fixture.Application("profile") with { TargetScope = other }));

        fixture.Enrollment = fixture.Enrollment with { Definition = fixture.Enrollment.Definition with { State = AepEnrollmentState.Revoked } };
        var unavailable = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() => fixture.ResolveAsync());
        Assert.AreEqual("extension_unavailable", unavailable.Code);
    }

    private static void AssertIssue(string code, Action operation)
    {
        var error = Assert.ThrowsExactly<ResourceValidationException>(operation);
        Assert.AreEqual(code, error.Issues.Single().Code);
    }

    private sealed class Fixture
    {
        private readonly BootstrapExtensionReferenceResolver resolver;
        internal ResourceScopeRef Target { get; } = ResourceScopeRef.Workspace(new Guid("a7884c76-fe84-4b54-aa35-81059566c98d"));
        internal BootstrapExtensionSelector Selector { get; } = new()
        {
            Id = "extension.public",
            InstanceId = new Guid("67defcf3-1a30-44d8-ba7a-eb2870103d20")
        };
        internal ExtensionRegistrationResource Registration { get; set; }
        internal AepEnrollmentRequestResource Enrollment { get; set; }

        internal Fixture()
        {
            var endpoint = new Uri("https://fixture.example/");
            Registration = new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                Metadata = new() { Name = "catalog-provider" },
                Uid = new Guid("6c0489e2-7007-4e79-a9a8-65620248980e"),
                Generation = 1,
                ScopeRef = Target,
                Definition = new() { DisplayName = "Provider", ExpectedExtensionId = Selector.Id, Endpoint = endpoint, EnrollmentMode = AepEnrollmentMode.PairingCode }
            };
            Enrollment = new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.AepEnrollmentRequest,
                Metadata = new() { Name = Selector.InstanceId!.Value.ToString("N") },
                Uid = new Guid("3b5358cd-3512-4c92-8f83-563cf95dd047"),
                Generation = 1,
                ScopeRef = ResourceScopeRef.Instance,
                Definition = new()
                {
                    InstanceId = Selector.InstanceId.Value,
                    TargetScopeRef = Target,
                    RegistrationName = Registration.Name,
                    State = AepEnrollmentState.Available,
                    Endpoint = endpoint,
                    ExtensionId = Selector.Id,
                    ExtensionName = "Provider",
                    ExtensionVersion = "9.9.9"
                }
            };
            var store = new Mock<IResourceStore>(MockBehavior.Strict);
            store.Setup(value => value.ListVisibleAsync<ExtensionRegistrationResource>(It.IsAny<ResourceScopeRef>(),
                    ExtensionKinds.ExtensionRegistration, 0, 1000, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => [new(Registration, "registration-etag", DateTimeOffset.UnixEpoch)]);
            store.Setup(value => value.ListExactAsync<AepEnrollmentRequestResource>(ResourceScopeRef.Instance,
                    ExtensionKinds.AepEnrollmentRequest, 0, 1000, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => [new(Enrollment, "enrollment-etag", DateTimeOffset.UnixEpoch)]);
            resolver = new(store.Object, []);
        }

        internal Task<BootstrapExtensionReferenceResolver.VerifiedCatalogInstallation> ResolveAsync(
            BootstrapExtensionSelector? selector = null, ResourceScopeRef? target = null) =>
            BootstrapExtensionReferenceResolver.VerifiedCatalogInstallation.ResolveAsync(resolver, selector ?? Selector, target ?? Target, default);

        internal ResourceBootstrapApplication Application(string profile) => new(
            profile, profile, "1.0.0", Guid.NewGuid(), Target, "resource.yaml");
    }
}
