using Agentstration.Extensions.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapExtensionInstallationTests
{
    private const string ExtensionId = "extension.fixture";
    private static readonly Guid InstanceId = Guid.Parse("36fdb288-bb27-4c36-ab33-6e9fde4d633b");
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Guid.Parse("a52a86b5-c157-49d4-b978-4d774c9f8c7c"));
    private static readonly ResourceReference NativeContribution = new("lookup", Scope, new("extension.fixture"));

    [TestMethod]
    [DataRow(AepEnrollmentMode.PairingCode)]
    [DataRow(AepEnrollmentMode.SharedKeyFile)]
    public async Task ExplicitRegistrationAndContributionPinTheSameInstallation(AepEnrollmentMode mode)
    {
        var (registration, enrollment) = CreateInstallation(mode);
        var otherInstallation = registration with
        {
            Value = registration.Value with
            {
                Uid = Guid.Parse("fdbccc92-34d8-4cb7-bd51-08296d36040a"),
                Metadata = new() { Name = "other-installation" }
            }
        };
        var preparation = CreatePreparation(registration, [enrollment], otherInstallation);

        var resolvedRegistration = await preparation.ResolveAsync(Selector("ExtensionRegistration", InstanceId), Scope, default);
        var resolvedContribution = await preparation.ResolveAsync(Selector("Tool", InstanceId), Scope, default);

        var installationFingerprint = $"{registration.Value.Uid:D}:3:registration-revision:{enrollment.Value.Uid:D}:7:enrollment-revision";
        Assert.AreEqual(new ResourceReference(registration.Value.Name, Scope, ResourceNamespace.Default), resolvedRegistration.Reference);
        Assert.AreEqual(installationFingerprint, resolvedRegistration.Fingerprint);
        Assert.AreEqual(NativeContribution, resolvedContribution.Reference);
        Assert.AreEqual($"{installationFingerprint}:contribution-revision", resolvedContribution.Fingerprint);
    }

    [TestMethod]
    [DataRow("registration namespace")]
    [DataRow("registration name")]
    [DataRow("enrollment namespace")]
    [DataRow("enrollment name")]
    [DataRow("installation ID")]
    [DataRow("extension ID")]
    [DataRow("target scope")]
    [DataRow("state")]
    [DataRow("mode")]
    [DataRow("endpoint")]
    public async Task ExplicitSelectionRequiresMatchingPersistedIdentity(string mismatch)
    {
        var (registration, enrollment) = CreateInstallation(AepEnrollmentMode.SharedKeyFile);
        var metadata = enrollment.Value.Metadata;
        var definition = enrollment.Value.Definition;
        enrollment = enrollment with
        {
            Value = enrollment.Value with
            {
                Metadata = mismatch switch
                {
                    "enrollment name" => metadata with { Name = "other-enrollment" },
                    "enrollment namespace" => metadata with { Namespace = new("other") },
                    _ => metadata
                },
                Definition = mismatch switch
                {
                    "registration name" => definition with { RegistrationName = "other-registration" },
                    "installation ID" => definition with { InstanceId = Guid.Parse("a93bca9a-29c5-467f-aeec-8cc94e702542") },
                    "extension ID" => definition with { ExtensionId = "extension.other" },
                    "target scope" => definition with { TargetScopeRef = ResourceScopeRef.Instance },
                    "state" => definition with { State = AepEnrollmentState.Disabled },
                    "mode" => definition with { EnrollmentMode = AepEnrollmentMode.PairingCode },
                    "endpoint" => definition with { Endpoint = new("http://localhost/Other/") },
                    _ => definition
                }
            }
        };
        if (mismatch == "registration namespace")
            registration = registration with
            {
                Value = registration.Value with
                {
                    Metadata = registration.Value.Metadata with { Namespace = new("other") }
                }
            };
        var preparation = CreatePreparation(registration, [enrollment]);

        var registrationError = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() =>
            preparation.ResolveAsync(Selector("ExtensionRegistration", InstanceId), Scope, default));
        var contributionError = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() =>
            preparation.ResolveAsync(Selector("Tool", InstanceId), Scope, default));

        Assert.AreEqual("extension_unavailable", registrationError.Code);
        Assert.AreEqual("extension_unavailable", contributionError.Code);
    }

    [TestMethod]
    public async Task UnqualifiedLegacyRegistrationRetainsItsAddressAndFingerprints()
    {
        var (registration, _) = CreateInstallation(AepEnrollmentMode.Disabled);
        registration = registration with
        {
            Value = registration.Value with
            {
                Metadata = registration.Value.Metadata with { Namespace = new("legacy") }
            }
        };
        var preparation = CreatePreparation(registration, []);

        var resolvedRegistration = await preparation.ResolveAsync(Selector("ExtensionRegistration"), Scope, default);
        var resolvedContribution = await preparation.ResolveAsync(Selector("Tool"), Scope, default);

        Assert.AreEqual(new ResourceReference(registration.Value.Name, Scope, new("legacy")), resolvedRegistration.Reference);
        Assert.AreEqual($"{registration.Value.Uid:D}:3:registration-revision", resolvedRegistration.Fingerprint);
        Assert.AreEqual($"{registration.Value.Uid:D}:registration-revision:contribution-revision", resolvedContribution.Fingerprint);
    }

    private static BootstrapContributionSelector Selector(string kind, Guid? instanceId = null) =>
        new() { Kind = kind, ExtensionId = ExtensionId, InstanceId = instanceId, ContributionId = "lookup" };

    private static (StoredResource<ExtensionRegistrationResource> Registration, StoredResource<AepEnrollmentRequestResource> Enrollment)
        CreateInstallation(AepEnrollmentMode mode)
    {
        var name = mode == AepEnrollmentMode.PairingCode ? $"paired-{InstanceId:N}" : "configured-name";
        return (new(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.ExtensionRegistration,
            Metadata = new() { Name = name },
            Uid = Guid.Parse("a004c648-fefe-4d0d-9cd6-cf5321d69595"),
            ScopeRef = Scope,
            Generation = 3,
            Definition = new()
            {
                DisplayName = "Fixture",
                ExpectedExtensionId = ExtensionId,
                Endpoint = new("http://localhost/aep/"),
                EnrollmentMode = mode
            }
        }, "registration-revision", DateTimeOffset.UnixEpoch), new(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.AepEnrollmentRequest,
            Metadata = new() { Name = InstanceId.ToString("N") },
            Uid = Guid.Parse("61e6d4e0-fd1f-403a-a01d-d368bd0fba90"),
            ScopeRef = ResourceScopeRef.Instance,
            Generation = 7,
            Definition = new()
            {
                InstanceId = InstanceId,
                ExtensionId = ExtensionId,
                ExtensionName = "Fixture",
                ExtensionVersion = "1.0.0",
                Endpoint = new("http://LOCALHOST/aep"),
                RegistrationName = name,
                TargetScopeRef = Scope,
                EnrollmentMode = mode,
                State = AepEnrollmentState.Available
            }
        }, "enrollment-revision", DateTimeOffset.UnixEpoch));
    }

    private static BootstrapExtensionReferencePreparation CreatePreparation(
        StoredResource<ExtensionRegistrationResource> registration, IReadOnlyList<StoredResource<AepEnrollmentRequestResource>> enrollments,
        params StoredResource<ExtensionRegistrationResource>[] otherInstallations)
    {
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        store.Setup(value => value.ListVisibleAsync<ExtensionRegistrationResource>(Scope,
                ExtensionKinds.ExtensionRegistration, 0, 1000, It.IsAny<CancellationToken>()))
            .ReturnsAsync([registration, .. otherInstallations]);
        store.Setup(value => value.ListExactAsync<AepEnrollmentRequestResource>(ResourceScopeRef.Instance,
                ExtensionKinds.AepEnrollmentRequest, 0, 1000, It.IsAny<CancellationToken>()))
            .ReturnsAsync(enrollments);
        var contribution = new Mock<IBootstrapContributionResourceResolver>(MockBehavior.Strict);
        contribution.SetupGet(value => value.Kind).Returns("Tool");
        contribution.Setup(value => value.ResolveAsync(registration.Value, It.IsAny<BootstrapContributionSelector>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BootstrapResolvedReference(NativeContribution, "contribution-revision"));
        return new(new BootstrapExtensionReferenceResolver(store.Object, [contribution.Object]));
    }
}
