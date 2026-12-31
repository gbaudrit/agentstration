using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Asc.Abstractions;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Hosting;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class StoreAllocationTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Instance;
    private static readonly ResourceNamespace Namespace = ResourceNamespace.Default;
    private static readonly StoreOperationRequirement[] Operations =
    [
        new(AscStoreLifecycle.Ensure, AscStoreLifecycle.Profile, "1.0.0"),
        new(AscStoreLifecycle.Inspect, AscStoreLifecycle.Profile, "1.0.0")
    ];

    [TestMethod]
    public async Task ReorderedOptionsPreserveTheAllocationDigestAcrossExplicitAdoption()
    {
        var fixture = new Fixture();
        var original = await fixture.PublishAsync("1.0.0", """{"z":[{"b":2,"a":1},3],"a":"value"}""");
        var ready = await fixture.ProvisionAsync(original);
        var reordered = await fixture.PublishAsync("1.1.0", """{"a":"value","z":[{"a":1,"b":2},3]}""");
        var adopted = await fixture.Stores.AdoptProfileAsync(Scope, Namespace, ready.Value.Name,
            StoreProfileManagementService.Reference(reordered), ready.ETag, default);
        Assert.AreEqual(ready.Value.Uid, adopted.Value.Uid);
        Assert.AreEqual(ready.Value.Provisioning!.ExpectedConfigurationDigest, AscStoreLifecycle.ConfigurationDigest(reordered.Snapshot.Options));
        Assert.AreEqual(ready.Value.Provisioning.ExpectedConfigurationDigest, adopted.Value.Provisioning!.ExpectedConfigurationDigest);

        var changed = await fixture.PublishAsync("2.0.0", """{"a":"value","z":[3,{"a":1,"b":2}]}""");
        var conflict = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            fixture.Stores.AdoptProfileAsync(Scope, Namespace, ready.Value.Name,
                StoreProfileManagementService.Reference(changed), adopted.ETag, default));
        Assert.AreEqual("store_profile_adoption_incompatible", conflict.Code);
    }

    [TestMethod]
    public async Task BorrowPreviewAndResolutionPreserveTheOwnerWithoutEnsuringOrWriting()
    {
        var fixture = new Fixture();
        var bindings = fixture.Bindings();
        var profile = StoreProfileManagementService.Reference(await fixture.PublishAsync("1.0.0", "{}"));
        var provision = new ManualStoreBindingRequest(Guid.NewGuid(), "Shared notes", Profile: profile, ScopeRef: Scope);
        var before = fixture.Writes;
        var proposed = await bindings.PreviewManualAsync(provision, default);
        Assert.IsFalse(proposed.Borrows);
        Assert.IsNull(proposed.StoreUid);
        Assert.AreEqual(before, fixture.Writes);
        fixture.Allocation.Verify(value => value.EnsureAsync(It.IsAny<InstallationUid>(), It.IsAny<StoreResource>(),
            It.IsAny<StoreProfileSnapshot>(), It.IsAny<CancellationToken>()), Times.Never);

        var ready = await bindings.ResolveManualAsync(provision, default);
        Assert.AreEqual(ProvisioningState.Succeeded, ready.Status.ProvisioningState);
        var borrow = new ManualStoreBindingRequest(Guid.NewGuid(), "Borrower", new(proposed.Target, ready.Uid), ScopeRef: Scope);
        var after = fixture.Writes;
        var preview = await bindings.PreviewManualAsync(borrow, default);
        Assert.IsTrue(preview.Borrows);
        Assert.AreEqual(ready.Uid, preview.StoreUid);
        Assert.AreEqual(proposed.Target, preview.Target);
        Assert.AreEqual(profile, preview.Profile);
        var borrowed = await bindings.ResolveManualAsync(borrow, default);
        Assert.AreEqual(ready.Uid, borrowed.Uid);
        Assert.AreEqual(provision.BindingUid, borrowed.Provisioning!.ResolutionKey!.BindingUid);
        Assert.AreEqual(ready.Provisioning, borrowed.Provisioning);
        Assert.AreEqual(after, fixture.Writes);
        fixture.Allocation.Verify(value => value.EnsureAsync(It.IsAny<InstallationUid>(), It.IsAny<StoreResource>(),
            It.IsAny<StoreProfileSnapshot>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task IncompatiblePublicationCannotChangeAnExistingReservation()
    {
        var fixture = new Fixture();
        var bindings = fixture.Bindings();
        var initial = await fixture.PublishAsync("1.0.0", "{}");
        var request = new ManualStoreBindingRequest(Guid.NewGuid(), "Notes",
            Profile: StoreProfileManagementService.Reference(initial), ScopeRef: Scope);
        var ready = await bindings.ResolveManualAsync(request, default);
        var changed = StoreProfileManagementService.Reference(await fixture.PublishAsync("2.0.0", """{"changed":true}"""));
        var before = fixture.Writes;
        var conflict = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            bindings.ResolveManualAsync(request with { Profile = changed }, default));
        Assert.AreEqual("store_binding_conflict", conflict.Code);
        Assert.AreEqual(before, fixture.Writes);
        Assert.AreEqual(ready, (await fixture.Stores.GetAsync(Scope, Namespace, ready.Name, default)).Value);
        fixture.Allocation.Verify(value => value.EnsureAsync(It.IsAny<InstallationUid>(), It.IsAny<StoreResource>(),
            It.IsAny<StoreProfileSnapshot>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    [DataRow(StoreAllocationObservation.Uncertain, StoreAllocationObservation.Ready, ProvisioningState.Succeeded, "ready")]
    [DataRow(StoreAllocationObservation.Unavailable, StoreAllocationObservation.Missing, ProvisioningState.Failed, "previous-allocation-unavailable")]
    [DataRow(StoreAllocationObservation.Uncertain, StoreAllocationObservation.Conflict, ProvisioningState.Failed, "configuration-conflict")]
    public async Task UncertainInspectionResumesWithInspectOnly(StoreAllocationObservation first, StoreAllocationObservation second,
        ProvisioningState expected, string reason)
    {
        var fixture = new Fixture();
        var ready = await fixture.ProvisionAsync(await fixture.PublishAsync("1.0.0", "{}"));
        fixture.Allocation.SetupSequence(value => value.InspectAsync(It.IsAny<InstallationUid>(),
            It.Is<StoreResource>(store => store.Uid == ready.Value.Uid), It.IsAny<StoreProfileSnapshot>(), default))
            .ReturnsAsync(first).ReturnsAsync(second);
        var initial = await fixture.Bindings().ReconcileManualAsync(ready, default);
        Assert.AreEqual(ProvisioningState.Accepted, initial.Value.Status.ProvisioningState);
        var pending = await fixture.Stores.GetAsync(Scope, Namespace, ready.Value.Name, default);
        Assert.AreEqual("inspection-uncertain", pending.Value.Provisioning!.Observation);
        var resumed = await fixture.Bindings().ReconcileManualAsync(pending, default);
        Assert.AreEqual(expected, resumed.Value.Status.ProvisioningState);
        var observed = await fixture.Stores.GetAsync(Scope, Namespace, ready.Value.Name, default);
        Assert.AreEqual(reason, observed.Value.Provisioning!.Observation);
        Assert.AreEqual(ready.Value.Uid, observed.Value.Uid);
        if (expected == ProvisioningState.Failed)
            Assert.AreEqual(observed, await fixture.Bindings().ReconcileManualAsync(observed, default));
        fixture.Allocation.Verify(value => value.EnsureAsync(It.IsAny<InstallationUid>(), It.IsAny<StoreResource>(),
            It.IsAny<StoreProfileSnapshot>(), default), Times.Once);
    }

    [TestMethod]
    [DataRow("list", "list")]
    [DataRow("stat", "stat")]
    [DataRow("read_text", "read")]
    [DataRow("read_text", "list")]
    [DataRow("read_blob", "read")]
    [DataRow("write_blob", "write")]
    [DataRow("write_text", "write")]
    public void LocalProfileRequiresProvisioningAndEffectiveContentPermissions(string operation, string capability)
    {
        var request = new StoreOperationRequirement(operation, "asc.content/1", "1.0.0");
        var permitted = JsonSerializer.SerializeToElement(new { write = true });
        var denied = JsonSerializer.SerializeToElement(new Dictionary<string, bool> { [capability] = false });
        var options = JsonSerializer.SerializeToElement(new { });
        void Validate(IReadOnlyList<StoreOperationRequirement> operations, JsonElement envelope) =>
            StoreProfileImplementationResolver.ValidatePlannedLocal("local-content", "1.1.0", options, operations,
                StoreDeletionGuarantee.None, envelope);
        Validate([.. Operations, request], permitted);
        Assert.ThrowsExactly<StoreException>(() => Validate([request], permitted));
        Assert.ThrowsExactly<StoreException>(() => Validate([.. Operations, request], denied));
    }

    [TestMethod]
    public async Task BootstrapRequiresTheExactAuthorizedPrivateStorePublicationBeforeAnyWrite()
    {
        var fixture = new Fixture();
        var workspace = ResourceScopeRef.Workspace(Guid.NewGuid());
        var consumerNamespace = ResourceNamespace.Parse("agent-planning");
        fixture.ConfigureAgentPrerequisites(workspace, consumerNamespace);
        var token = TestContext.CancellationToken;
        var initialWrites = fixture.Writes;
        const string field = "definition.privateStoreRequirements[0].profile";
        var unavailable = await fixture.PreviewAgentStoreAsync(workspace, consumerNamespace, "hindsight-memory", "1.0.0", token);
        Assert.IsFalse(unavailable.IsComplete);
        Assert.IsTrue(unavailable.Issues.Any(issue => issue.SourceField == field && issue.Code == "reference-unavailable"));
        Assert.AreEqual(initialWrites, fixture.Writes);

        // The real Store publication operation supplies the independent positive case.
        var version = await fixture.PublishAsync("1.0.0", "{}");
        fixture.SetProfileUse(workspace, allowed: true);
        var native = await fixture.ReadProfileVersionAsync(version);
        var writesBeforePreview = fixture.Writes;
        var wrongVersion = await fixture.PreviewAgentStoreAsync(workspace, consumerNamespace, version.Definition.Name, "2.0.0", token);
        Assert.IsFalse(wrongVersion.IsComplete);
        Assert.IsTrue(wrongVersion.Issues.Any(issue => issue.SourceField == field && issue.Code == "reference-unavailable"));
        var exact = await fixture.PreviewAgentStoreAsync(workspace, consumerNamespace, version.Definition.Name, version.Version, token);
        Assert.IsTrue(exact.IsComplete, string.Join(',', exact.Issues.Select(issue => $"{issue.SourceField}={issue.Code}")));
        var edge = exact.Edges.Single(item => item.Requirement == field);
        var nativeAddress = StoreProfileManagementService.Reference(version).Address;
        Assert.AreEqual(nativeAddress, edge.TargetAddress);
        Assert.AreEqual("Persisted", edge.State);
        Assert.AreEqual(new BootstrapCompositionDependencyRevision(native.Value.Uid, native.Value.Generation, native.ETag, version.Version), edge.Revision);
        var reopened = await fixture.DependencyReader().ResolveAsync(new(edge.Consumer, nativeAddress.Kind,
            new(new(nativeAddress.Name, nativeAddress.ScopeRef, nativeAddress.Namespace), version.Version), [Scope]), token);
        Assert.IsNotNull(reopened);
        Assert.AreEqual(nativeAddress, reopened.Address);
        Assert.AreEqual(edge.Revision!.ETag, reopened.Evidence.ETag);

        fixture.SetProfileUse(workspace, allowed: false);
        var denied = await fixture.PreviewAgentStoreAsync(workspace, consumerNamespace, version.Definition.Name, version.Version, token);
        Assert.IsFalse(denied.IsComplete);
        Assert.IsTrue(denied.Issues.Any(issue => issue.SourceField == field && issue.Code == "reference-unavailable"));
        Assert.AreEqual(writesBeforePreview, fixture.Writes);
    }

    public TestContext TestContext { get; set; } = null!;

    private sealed class Fixture
    {
        private readonly MemoryResourceStore resources = new(new CurrentRequestContext());
        private readonly Mock<IResourceScopeOperations> scopes = new();
        private readonly Mock<IResourceAccessPolicyService> access = new();
        private readonly Mock<IInstallationIdentity> installation = new();
        private readonly StoreProfileManagementService profiles;
        private readonly Guid definitionUid = Guid.NewGuid();
        private readonly StorageRevisionReference storage = new(new(Scope, Namespace, "Storage", "content"), Guid.NewGuid(), 1, "sha256:binding");
        public Mock<IStoreAllocation> Allocation { get; } = new(MockBehavior.Strict);
        public StoreService Stores { get; }
        public int Writes => resources.Writes;

        public Fixture()
        {
            AllowWrite<StoreProfileVersionResource>();
            AllowWrite<StoreResource>();
            access.Setup(policy => policy.EvaluateAsync(It.IsAny<ResourceAccessIdentity>(), Scope, ResourceAccessAction.Use, default))
                .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
            installation.Setup(value => value.ReadAsync(default)).ReturnsAsync(new InstallationUid(Guid.NewGuid()));
            var resolver = new Mock<IStorageResolver>();
            var implementation = new Mock<IStoreProfileImplementationResolver>();
            implementation.Setup(value => value.ValidateAsync(It.IsAny<ProtectedStorageContext>(), It.IsAny<StoreTypeVersionReference>(),
                It.IsAny<JsonElement>(), It.IsAny<IReadOnlyList<StoreOperationRequirement>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StoreProfileImplementation(null!, null, "sha256:schema", Operations));
            profiles = new(resources, scopes.Object, access.Object, resolver.Object, null!, implementation.Object, TimeProvider.System);
            Stores = new(resources, scopes.Object, null!, resolver.Object, access.Object, null!, [], TimeProvider.System, profiles: profiles);
            Allocation.Setup(value => value.EnsureAsync(It.IsAny<InstallationUid>(), It.IsAny<StoreResource>(),
                It.IsAny<StoreProfileSnapshot>(), default)).ReturnsAsync(StoreAllocationObservation.Ready);
        }

        private readonly Mock<IResourceScopeResolver> dependencyScopes = new(MockBehavior.Strict);

        public BootstrapExistingDependencyResolver DependencyReader() => new(resources, access.Object, new(dependencyScopes.Object),
            Mock.Of<IResourceManifestBindingReferenceResolver>(), Mock.Of<IAgentResourceQueries>(), profiles);

        public void SetProfileUse(ResourceScopeRef owner, bool allowed) =>
            access.Setup(policy => policy.EvaluateAsync(It.Is<ResourceAccessIdentity>(identity => identity.Kind == StoreProfileKinds.Definition),
                owner, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceAccessDecision(allowed, allowed ? "allowed" : "denied"));

        public Task<StoredResource<StoreProfileVersionResource>> ReadProfileVersionAsync(StoreProfileVersionResource version) =>
            profiles.GetVersionAsync(Scope, Namespace, version.Definition.Name, version.Version, default);

        public void ConfigureAgentPrerequisites(ResourceScopeRef owner, ResourceNamespace ns)
        {
            dependencyScopes.Setup(value => value.ResolveAsync(owner, It.IsAny<CancellationToken>())).ReturnsAsync(new ResolvedResourceScope(
                new(2, owner, ResourceScopeKind.Workspace, owner.Value, null), [new(1, Scope, ResourceScopeKind.Instance, "Instance", null)]));
            access.Setup(policy => policy.EvaluateReadOnlyAsync(It.IsAny<ResourceAccessIdentity>(), owner,
                ResourceAccessAction.Use, It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceAccessDecision(true, "allowed"));
            resources.Add(new ModelProfileResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ModelResourceKinds.ModelProfile,
                Metadata = new() { Name = "model", Namespace = ns },
                ScopeRef = owner,
                Generation = 1,
                Uid = Guid.NewGuid()
            });
            resources.Add(new RuntimeProfileResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = RuntimeProfileResourceKinds.RuntimeProfile,
                Metadata = new() { Name = "runtime", Namespace = ns },
                ScopeRef = owner,
                Generation = 1,
                Uid = Guid.NewGuid()
            });
        }

        public Task<BootstrapCompositionDependencyEvidence> PreviewAgentStoreAsync(ResourceScopeRef owner, ResourceNamespace ns,
            string name, string version, CancellationToken token)
        {
            var document = new BootstrapResourceDocument
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = AgentResourceKinds.Agent,
                Metadata = new() { Name = "nantes-agent", Namespace = ns },
                Definition = JsonSerializer.SerializeToElement(new
                {
                    modelProfile = new { name = "model" },
                    runtimeProfile = new { name = "runtime" },
                    privateStoreRequirements = new[] { new { key = "memory", profile = new { name, scopeRef = Scope, @namespace = Namespace }, version } }
                })
            };
            var profile = new LoadedBootstrapProfile(new("agent", "Agent", null, BootstrapProfileScope.Workspace, 0, 1, "fixture", []),
                string.Empty, [new(document, "agent.yaml")]);
            var catalog = new BootstrapPinnedDependencyCatalog(owner, [],
                new Dictionary<BootstrapCatalogUnitPin, IReadOnlyList<ResourceManifestBindingSelection>>(),
                new HashSet<ScopedResourceAddress> { new(owner, ns, document.Kind, document.Metadata.Name) },
                (_, _, _) => throw new AssertFailedException("The focused plan has no catalogue declarations."),
                new(new ResourceManifestCatalogReader([])), _ => { });
            return new BootstrapCompositionDependencyPlanner(dependencyScopes.Object, DependencyReader()).ResolveAsync(owner, [profile], catalog, token);
        }

        public StoreBindingService Bindings() =>
            new(installation.Object, Stores, profiles, resources, scopes.Object, access.Object, Allocation.Object, TimeProvider.System);

        public async Task<StoreProfileVersionResource> PublishAsync(string version, string options)
        {
            var definition = new StoreProfileDefinitionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StoreProfileKinds.Definition,
                Metadata = new() { Name = "notes", Namespace = Namespace },
                ScopeRef = Scope,
                Uid = definitionUid,
                Generation = 1,
                Definition = new("Notes", storage, new("fixture", "1.0.0", "sha256:type"),
                    JsonSerializer.Deserialize<JsonElement>(options), Operations)
            };
            resources.Add(definition);
            var saved = await profiles.GetAsync(Scope, Namespace, definition.Name, default);
            return (await profiles.PublishAsync(Scope, Namespace, definition.Name, version, saved.ETag, default)).Value;
        }

        public async Task<StoredResource<StoreResource>> ProvisionAsync(StoreProfileVersionResource version)
        {
            var reservation = await Stores.CreateAsync(new("notes", "Notes", Scope,
                ProfileVersion: StoreProfileManagementService.Reference(version)), default);
            return await Bindings().ReconcileManualAsync(reservation, default);
        }

        private void AllowWrite<T>() where T : Resource =>
            scopes.Setup(value => value.WriteAsync(It.IsAny<Resource>(), Scope, AuthorizationPermissions.ResourcesWrite,
                    It.IsAny<Func<CancellationToken, Task<StoredResource<T>>>>(), default))
                .Returns((Resource _, ResourceScopeRef _, string _, Func<CancellationToken, Task<StoredResource<T>>> write,
                    CancellationToken ct) => write(ct));
    }
}
