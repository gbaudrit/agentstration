using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.TestFixtures;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class SourceParameterProvisioningTests
{
    [TestMethod]
    public async Task VerifiedSourceMaterializesDistinctNativeParametersInAuthorizedWorkspaces()
    {
        var fixture = new Fixture();
        ResourceCatalogMaterializationReceipt first;
        using (fixture.Context.Push(fixture.FirstActor))
        {
            var created = await fixture.Service.MaterializeAsync(fixture.Selector, fixture.First, default);
            Assert.IsTrue(created.Created);
            first = created.Receipt;
            Assert.AreEqual(first.Native, await fixture.Service.VerifyNativeReferenceAsync(first.Proof.Fingerprint(), fixture.First, default));
            var replay = await fixture.Service.MaterializeAsync(fixture.Selector, fixture.First, default);
            Assert.IsFalse(replay.Created);
            Assert.AreEqual(first.Native, replay.Receipt.Native);
        }

        using (fixture.Context.Push(fixture.SecondActor))
        {
            var second = (await fixture.Service.MaterializeAsync(fixture.Selector, fixture.Second, default)).Receipt;
            Assert.AreEqual(fixture.Selector.Reference, first.Proof.Reference);
            Assert.AreEqual(first.Proof.Reference, second.Proof.Reference);
            Assert.AreEqual(first.Proof.Fingerprint(), second.Proof.Fingerprint());
            Assert.AreEqual(fixture.Selector.ContentDigest, first.Proof.ContentDigest);
            Assert.AreEqual(fixture.Selector.CanonicalDigest, first.Proof.CanonicalDigest);
            Assert.AreNotEqual(first.Proof.ContentDigest, first.Proof.CanonicalDigest);
            Assert.AreEqual(ResourceManifestCatalogContract.CanonicalFormat, first.Proof.CanonicalFormat);
            Assert.AreEqual("2.0.0", first.Proof.Reference.Manifest.Version);
            Assert.AreEqual("4.1.0", first.Proof.Origin.Details.Deserialize<SourceCatalogProvenance>(JsonSerializerOptions.Web)?.SourceVersion);
            Assert.IsNull(first.Native.Version);
            Assert.AreEqual(1L, first.Native.Generation);
            Assert.AreEqual(fixture.First, first.Native.ScopeRef);
            Assert.AreEqual(fixture.Second, second.Native.ScopeRef);
            Assert.AreNotEqual(first.Native.Uid, second.Native.Uid);
            Assert.AreEqual(second.Native, await fixture.Service.VerifyNativeReferenceAsync(second.Proof.Fingerprint(), fixture.Second, default));
            await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
                fixture.Service.VerifyNativeReferenceAsync(first.Proof.Fingerprint(), fixture.First, default));
        }

        Assert.HasCount(2, fixture.Stored);
        Assert.IsTrue(fixture.Stored.Values.All(value => value.Value.Governance == ResourceGovernance.User
            && value.Value.Definition.Value.GetString() == PinnedParameterSourceFixture.Caption));
        Assert.AreEqual(3, fixture.Source.Reads);
    }

    [TestMethod]
    public async Task UnmatchedPinsAndUnauthorizedScopesProduceNoWrites()
    {
        var fixture = new Fixture();
        var selector = fixture.Selector;
        using var actor = fixture.Context.Push(fixture.FirstActor);
        await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => fixture.Service.MaterializeAsync(selector, fixture.Second, default));
        await HasIssueAsync("catalog_target_workspace_required", () => fixture.Service.MaterializeAsync(selector,
            ResourceScopeRef.Tenant(fixture.FirstActor.TenantId), default));
        await HasIssueAsync("catalog_origin_outside_workspace", () => fixture.Service.MaterializeAsync(
            selector with { Selection = selector.Selection with { ScopeRef = fixture.Second } }, fixture.First, default));
        Assert.AreEqual(0, fixture.Source.Reads);

        await HasIssueAsync("catalog_origin_pin_mismatch", () =>
            fixture.Service.MaterializeAsync(selector with { SourceUid = Guid.NewGuid() }, fixture.First, default));
        await HasIssueAsync("catalog_origin_pin_mismatch", () =>
            fixture.Service.MaterializeAsync(selector with { SnapshotDigest = new string('b', 64) }, fixture.First, default));
        var providerError = await Assert.ThrowsExactlyAsync<SourceValidationException>(() =>
            fixture.Service.MaterializeAsync(selector with
            {
                Reference = selector.Reference with { Catalog = new("source.other.official", selector.Reference.Catalog.Name) }
            }, fixture.First, default));
        Assert.AreEqual("manifest_catalog_pin_mismatch", providerError.Code);
        var indexError = await Assert.ThrowsExactlyAsync<SourceValidationException>(() =>
            fixture.Service.MaterializeAsync(selector with { IndexDigest = selector.ContentDigest }, fixture.First, default));
        Assert.AreEqual("manifest_catalog_pin_mismatch", indexError.Code);
        await HasIssueAsync("catalog_content_pin_mismatch", () =>
            fixture.Service.MaterializeAsync(selector with { ContentDigest = selector.CanonicalDigest }, fixture.First, default));
        await HasIssueAsync("catalog_content_pin_mismatch", () =>
            fixture.Service.MaterializeAsync(selector with { CanonicalDigest = selector.ContentDigest }, fixture.First, default));
        await HasIssueAsync("manifest_version_missing", () =>
            fixture.Service.MaterializeAsync(selector with
            {
                Reference = selector.Reference with { Manifest = selector.Reference.Manifest with { Namespace = new("other") } }
            }, fixture.First, default));
        await HasIssueAsync("manifest_version_missing", () =>
            fixture.Service.MaterializeAsync(selector with
            {
                Reference = selector.Reference with { Manifest = selector.Reference.Manifest with { Locale = "en-US" } }
            }, fixture.First, default));
        Assert.IsEmpty(fixture.Stored);
    }

    [TestMethod]
    public async Task OrdinaryResourceWithTheSameNameIsNeverAdopted()
    {
        var fixture = new Fixture();
        using var actor = fixture.Context.Push(fixture.FirstActor);
        var ordinary = await fixture.Parameters.CreateAsync(new ParameterResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ParameterResourceKinds.Parameter,
            Metadata = new() { Name = fixture.Selector.Reference.Manifest.Name },
            ScopeRef = fixture.First,
            Definition = new() { DisplayName = "Ordinary Caption", ValueType = ParameterValueType.Text, Value = JsonSerializer.SerializeToElement("manual") }
        }, default);
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            fixture.Service.MaterializeAsync(fixture.Selector, fixture.First, default));
        Assert.HasCount(1, fixture.Stored);
        Assert.AreEqual(ordinary.Value.Uid, fixture.Stored.Values.Single().Value.Uid);
    }

    [TestMethod]
    public async Task NativeVerificationNeverRebindsAndNeedsNoSourceRead()
    {
        var fixture = new Fixture();
        using var actor = fixture.Context.Push(fixture.FirstActor);
        var receipt = (await fixture.Service.MaterializeAsync(fixture.Selector, fixture.First, default)).Receipt;
        var fingerprint = receipt.Proof.Fingerprint();
        fixture.Source.Available = false;
        Assert.AreEqual(receipt.Native, await fixture.Service.VerifyNativeReferenceAsync(fingerprint, fixture.First, default));
        Assert.AreEqual(1, fixture.Source.Reads);
        var unavailable = await Assert.ThrowsExactlyAsync<SourceValidationException>(() =>
            fixture.Service.MaterializeAsync(fixture.Selector, fixture.First, default));
        Assert.AreEqual("source_snapshot_missing", unavailable.Code);

        var address = new ScopedResourceAddress(fixture.First, receipt.Native.Namespace, receipt.Native.Kind, receipt.Native.Name);
        var original = fixture.Stored[address];
        fixture.Stored[address] = original with { Value = original.Value with { Generation = 2L }, ETag = "different" };
        await HasIssueAsync("catalog_native_reference_stale", () =>
            fixture.Service.VerifyNativeReferenceAsync(fingerprint, fixture.First, default));
        fixture.Stored[address] = original with { Value = original.Value with { Uid = Guid.NewGuid() } };
        await HasIssueAsync("catalog_native_reference_stale", () =>
            fixture.Service.VerifyNativeReferenceAsync(fingerprint, fixture.First, default));
        Assert.HasCount(1, fixture.Stored);
    }

    [TestMethod]
    [DataRow(ResourceManifestManagementIntent.ExtensionManaged, "0.1.0", "catalog_management_authority_unavailable")]
    [DataRow(ResourceManifestManagementIntent.Editable, "10.0.0", "catalog_compatibility_unavailable")]
    public async Task ManifestCannotSupplyAuthorityOrBypassCompatibility(
        ResourceManifestManagementIntent intent, string minimumVersion, string expectedCode)
    {
        var fixture = new Fixture(intent, minimumVersion);
        using var actor = fixture.Context.Push(fixture.FirstActor);
        await HasIssueAsync(expectedCode, () => fixture.Service.MaterializeAsync(fixture.Selector, fixture.First, default));
        Assert.IsEmpty(fixture.Stored);
    }

    [TestMethod]
    public async Task EditableManifestCannotAcquireTheAmbientAuthority()
    {
        var fixture = new Fixture();
        using var actor = fixture.Context.Push(fixture.FirstActor);
        using var authority = fixture.Governance.Push(ResourceGovernance.Extension("registration-1", "fixture", "1.0.0"));
        await HasIssueAsync("catalog_management_authority_unavailable", () =>
            fixture.Service.MaterializeAsync(fixture.Selector, fixture.First, default));
        Assert.IsEmpty(fixture.Stored);
    }

    [TestMethod]
    public async Task PersistedProofRequiresBoundedCoordinatesAndConcreteOriginMetadata()
    {
        var fixture = new Fixture();
        using var actor = fixture.Context.Push(fixture.FirstActor);
        var proof = (await fixture.Service.MaterializeAsync(fixture.Selector, fixture.First, default)).Receipt.Proof;
        var impossibleLocale = proof with
        {
            Reference = proof.Reference with { Manifest = proof.Reference.Manifest with { Locale = new string('a', 129) } }
        };
        var coordinateError = Assert.ThrowsExactly<ResourceValidationException>(() => impossibleLocale.Fingerprint());
        Assert.AreEqual("manifest_locale_invalid", coordinateError.Issues.Single().Code);

        var tooMuchOriginData = proof with
        {
            Origin = proof.Origin with { Details = JsonSerializer.SerializeToElement(new { notes = new string('a', 17 * 1024) }) }
        };
        var originError = Assert.ThrowsExactly<ResourceValidationException>(() => tooMuchOriginData.Fingerprint());
        Assert.AreEqual("catalog_materialization_origin_invalid", originError.Issues.Single().Code);
    }

    private static async Task HasIssueAsync(string code, Func<Task> operation)
    {
        var error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(operation);
        Assert.AreEqual(code, error.Issues.Single().Code);
    }

    private sealed class Fixture
    {
        public readonly CurrentRequestContext Context = new();
        public readonly ResourceGovernanceContext Governance = new();

        public readonly Dictionary<ScopedResourceAddress, StoredResource<ParameterResource>> Stored = [];
        public RequestContext FirstActor { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        public RequestContext SecondActor { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        public ResourceScopeRef First => ResourceScopeRef.Workspace(FirstActor.WorkspaceId);
        public ResourceScopeRef Second => ResourceScopeRef.Workspace(SecondActor.WorkspaceId);
        public PinnedParameterSourceFixture Source { get; }
        public SourceParameterCatalogSelector Selector => Source.Selector;
        public ParameterManagementService Parameters { get; }
        public SourceParameterProvisioning Service { get; }

        public Fixture(ResourceManifestManagementIntent intent = ResourceManifestManagementIntent.Editable,
            string minimumVersion = "1.0.0")
        {
            var instance = new ResourceScope(1, ResourceScopeRef.Instance, ResourceScopeKind.Instance, "instance", null);
            var allowedScopes = new Mock<IResourceScopeResolver>(MockBehavior.Strict);
            allowedScopes.Setup(value => value.ResolveAsync(ResourceScopeRef.Instance, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResolvedResourceScope(instance, []));
            foreach (var (owner, selected, tenantId) in new[] { (First, FirstActor, 2L), (Second, SecondActor, 4L) })
            {
                var tenant = new ResourceScope(tenantId, ResourceScopeRef.Tenant(selected.TenantId), ResourceScopeKind.Tenant,
                    selected.TenantId.ToString("D"), instance.Id);
                var scope = new ResourceScope(tenantId + 1, owner, ResourceScopeKind.Workspace, owner.TargetKey, tenant.Id);
                allowedScopes.Setup(value => value.ResolveAsync(owner, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new ResolvedResourceScope(scope, [tenant, instance]));
            }

            var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
            authorization.Setup(value => value.EnsurePermissionAsync(It.IsAny<RequestContext>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var scopeOperations = new ResourceScopeOperationService(Context, Context, authorization.Object,
                Mock.Of<IPlatformAuthorizationService>(), Mock.Of<IIdentityStore>(), allowedScopes.Object);
            var scopeAccess = new DescendantResourceUseAuthorizer(allowedScopes.Object);
            var store = new Mock<IResourceStore>(MockBehavior.Strict);
            StoredResource<ParameterResource> AddParameter(ResourceScopeRef scope, ParameterResource parameter, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var address = ScopedResourceAddress.Create(scope, parameter.Namespace, parameter.Kind, parameter.Name);
                if (Stored.ContainsKey(address)) throw new ResourceConcurrencyException("Parameter already exists.");
                var stored = new StoredResource<ParameterResource>(parameter with { Uid = Guid.NewGuid() }, "etag", DateTimeOffset.UnixEpoch);
                Stored.Add(address, stored);
                return stored;
            }
            store.Setup(value => value.PutExactAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<ParameterResource>(), null, true, It.IsAny<CancellationToken>()))
                .ReturnsAsync((ResourceScopeRef scope, ParameterResource parameter, string? _, bool _, CancellationToken token) =>
                    AddParameter(scope, parameter, token));
            store.Setup(value => value.GetIdentityByUidAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid uid, CancellationToken _) =>
                {
                    var stored = Stored.Values.SingleOrDefault(value => value.Value.Uid == uid);
                    return stored is null ? null : new ResourceIdentitySnapshot(uid, stored.Value.ScopeRef!.Value, stored.Value.Namespace,
                        stored.Value.Kind, stored.Value.Name, stored.Value.Generation, null, stored.ETag);
                });

            var receipts = new Dictionary<(ResourceScopeRef, string), ResourceCatalogMaterializationReceipt>();
            var receiptStore = new Mock<IResourceCatalogMaterializationStore>(MockBehavior.Strict);
            receiptStore.Setup(value => value.FindCatalogMaterializationAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ResourceScopeRef scope, string fingerprint, CancellationToken _) => receipts.GetValueOrDefault((scope, fingerprint)));
            receiptStore.Setup(value => value.CreateWithCatalogMaterializationAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<ParameterResource>(),
                It.IsAny<ResourceCatalogMaterializationProof>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ResourceScopeRef scope, ParameterResource parameter, ResourceCatalogMaterializationProof proof, CancellationToken token) =>
                {
                    proof.ValidateCreation(parameter, scope);
                    var stored = AddParameter(scope, parameter, token);
                    var receipt = new ResourceCatalogMaterializationReceipt(proof,
                        new(stored.Value.Uid, scope, parameter.Namespace, parameter.Kind, parameter.Name, parameter.Generation, null, stored.ETag));
                    receipts.Add((scope, proof.Fingerprint()), receipt);
                    return receipt;
                });
            Source = new(intent, minimumVersion);
            Parameters = new(store.Object, scopeOperations, scopeAccess, [], receiptStore.Object);
            var versions = Mock.Of<IAgentstrationVersionProvider>(value => value.CurrentVersion == "1.2.3");
            Service = new(Source.Catalog, scopeAccess, new(Parameters, scopeOperations,
                new ResourceIdentityCatalog(store.Object, []), receiptStore.Object, Governance, versions));
        }
    }
}
