using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapCompositionDependencyTests
{
    private static readonly Guid Tenant = Guid.Parse("d53c96d9-09cb-4608-952c-e0b734e3a8b7");
    private static readonly Guid Workspace = Guid.Parse("b0bd3721-a911-4987-8184-24c7bd1b338a");
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Workspace);
    private static readonly Guid TypeUid = Guid.Parse("016e2b61-43f3-4870-8d15-c4f069206e17");
    private static readonly Guid Installation = Guid.Parse("efd32388-1729-4c03-9f63-7c37524a1760");
    private static readonly Guid SourceUid = Guid.Parse("e3abc046-f2a8-4001-a344-12a35235994d");
    private static readonly Guid VersionUid = Guid.Parse("6c4acdef-8028-4a05-aa8d-4c2b838fa2d5");
    private static readonly Guid SnapshotUid = Guid.Parse("bc58a9ae-ce8b-43c0-829f-11b04c390844");
    private static readonly string SnapshotDigest = new('1', 64);
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    [TestMethod]
    public async Task RootDiscoversOneExactSourceUnitAndBorrowsTheAuthorizedNativeType()
    {
        var reader = new ResourceManifestCatalogReader([new ParameterManifestDefinitionValidator(), new ConnectedServiceManifestDefinitionValidator()]);
        var parameter = new ResourceManifestBindingReference(Scope, ResourceNamespace.Default, ParameterResourceKinds.Parameter, "endpoint");
        var serviceType = new ConnectedServiceTypeReference
        {
            Type = new("http", Scope),
            TypeUid = TypeUid,
            Version = "2.0.0",
            SchemaDigest = "test-contract"
        };
        var root = Pin(reader, ConnectedServiceResourceKinds.ConnectedService, "nantes", new
        {
            displayName = "Nantes",
            type = serviceType,
            options = new { },
            bindings = new[] { new { inputId = "endpoint", kind = "parameter", parameter = new { binding = "endpoint" } } }
        }, [new() { Name = "endpoint", Kind = ResourceManifestBindingKind.Resource, TargetKind = ParameterResourceKinds.Parameter }]);
        var required = Pin(reader, ParameterResourceKinds.Parameter, parameter.Name,
            new { displayName = "Endpoint", valueType = "string", value = "https://example.test/" }, source: true);
        var unrelated = Pin(reader, ParameterResourceKinds.Parameter, "unrelated",
            new { displayName = "Unused", valueType = "string", value = "unchanged" }, source: true);
        var published = new[] { root, required, unrelated }.ToDictionary(unit => unit.Pin, unit => unit.Unit);
        var requests = new List<BootstrapCatalogUnitPin>();
        var scopes = new Mock<IResourceScopeResolver>(MockBehavior.Strict);
        scopes.Setup(value => value.ResolveAsync(Scope, It.IsAny<CancellationToken>())).ReturnsAsync(new ResolvedResourceScope(
            new(3, Scope, ResourceScopeKind.Workspace, Workspace.ToString("D"), null), []));
        var store = new Mock<IResourceStore>(MockBehavior.Strict);
        var nativeType = new ConnectedServiceTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedServiceType,
            Uid = TypeUid,
            Generation = 1,
            ScopeRef = Scope,
            Metadata = new() { Name = "http" },
            Definition = new()
            {
                DisplayName = "HTTP",
                PreferredVersion = "2.0.0",
                Versions = [new("2.0.0", "test-contract", JsonSerializer.SerializeToElement(new { }), [], [])]
            }
        };
        var typeAddress = new ScopedResourceAddress(Scope, ResourceNamespace.Default, nativeType.Kind, nativeType.Name);
        store.Setup(value => value.GetExactAsync<ConnectedServiceTypeResource>(typeAddress, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredResource<ConnectedServiceTypeResource>(nativeType, "type-etag", DateTimeOffset.UnixEpoch));
        var access = new Mock<IResourceAccessPolicyService>(MockBehavior.Strict);
        var typeIdentity = new ResourceAccessIdentity(TypeUid, Scope, ResourceNamespace.Default, nativeType.Kind, 1);
        access.Setup(value => value.EvaluateReadOnlyAsync(typeIdentity, Scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourceAccessDecision(true, "allowed"));
        var references = new Mock<IResourceManifestBindingReferenceResolver>(MockBehavior.Strict);
        references.Setup(value => value.ResolveAsync(It.Is<ScopedResourceAddress>(consumer => consumer.ScopeRef == Scope), parameter,
            It.IsAny<CancellationToken>())).ReturnsAsync((ResourceIdentitySnapshot?)null);
        var existing = new BootstrapExistingDependencyResolver(store.Object, access.Object, new(scopes.Object), references.Object,
            Mock.Of<IAgentResourceQueries>());
        var planner = new BootstrapCompositionDependencyPlanner(scopes.Object, existing);
        var configuration = new ConfigurationBuilder().Build();
        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(host => host.ContentRootPath).Returns(Path.GetTempPath());
        var loader = new BootstrapCompositionLoader(new(configuration, environment.Object),
            (_, _, _) => throw new InvalidOperationException("The selected roots are all units."),
            (pin, target, _) =>
            {
                Assert.AreEqual(Scope, target);
                requests.Add(pin);
                return Task.FromResult(published[pin]);
            }, new(reader, references.Object), dependencies: planner);
        var selection = new BootstrapVersionedComposition(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, [], [root.Pin],
            [new(root.Pin, [new("endpoint", new(Reference: parameter))])])
        { DependencyCandidates = [unrelated.Pin, required.Pin] };
        var target = new BootstrapApplicationTarget(Tenant, Workspace);

        await using var loaded = await loader.LoadAsync(selection, target, default);
        await using var reordered = await loader.LoadAsync(selection with { DependencyCandidates = [required.Pin, unrelated.Pin] }, target, default);
        var offers = new List<ScopedResourceAddress>();
        await using var discovered = await loader.LoadAsync(selection with { DependencyCandidates = [] }, target, default,
            findPolicyUnit: (address, _, _) =>
            {
                offers.Add(address);
                return Task.FromResult<BootstrapCatalogUnitPin?>(address == parameter.Address ? required.Pin : null);
            });
        var dependency = loaded.Composition!.Dependencies!;

        Assert.IsTrue(dependency.IsComplete, string.Join(',', dependency.Issues.Select(issue => issue.Code)));
        CollectionAssert.AreEqual(new[] { "endpoint", "nantes" }, dependency.Order.Select(address => address.Name).ToArray());
        Assert.AreEqual(required.Pin, dependency.Discovered.Single().Catalog);
        Assert.AreEqual(SnapshotUid, dependency.Discovered.Single().Source?.SnapshotUid);
        Assert.Contains(edge => edge.Requirement == "type" && edge.State == "Persisted", dependency.Edges);
        Assert.Contains(edge => edge.Requirement == "parameters" && edge.State == "Declared", dependency.Edges);
        CollectionAssert.AreEqual(new[] { root.Pin, required.Pin, root.Pin, required.Pin, root.Pin, required.Pin }, requests.ToArray());
        CollectionAssert.AreEqual(new[] { parameter.Address }, offers.Distinct().ToArray());
        Assert.AreEqual(loaded.Composition.Digest, reordered.Composition!.Digest);
        Assert.AreEqual(loaded.Composition.Digest, discovered.Composition!.Digest);
        store.Verify(value => value.GetExactAsync<ConnectedServiceTypeResource>(typeAddress, It.IsAny<CancellationToken>()), Times.Exactly(3));
        store.VerifyNoOtherCalls();
    }

    private static (BootstrapCatalogUnitPin Pin, BootstrapLoadedUnit Unit) Pin(ResourceManifestCatalogReader reader, string kind, string name,
        object definition, IReadOnlyList<ResourceManifestBindingSlot>? bindings = null, bool source = false)
    {
        var envelope = new Dictionary<string, object>
        {
            ["apiVersion"] = ResourceApiVersions.CoreV1,
            ["kind"] = kind,
            ["metadata"] = new { name },
            ["definition"] = definition
        };
        if (bindings is not null) envelope.Add("bindings", bindings);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, Json);
        using var document = JsonDocument.Parse(bytes);
        var reference = new ResourceCatalogReference(new(source ? "source.example.units" : "local", "units"),
            new(kind, ResourceNamespace.Default, name, "1.0.0"));
        var pin = new BootstrapCatalogUnitPin(reference, ResourceManifestCatalogReader.Digest("test index"u8),
            ResourceManifestCatalogReader.Digest(bytes), ResourceManifestCatalogReader.CanonicalDigest(document.RootElement),
            source ? null : Installation, source ? new(new(Scope, "example", "units", VersionUid, "stable", SnapshotUid,
                SourceCatalogKinds.ResourceManifest, "units"), SourceUid, SnapshotDigest) : null);
        var unit = reader.ReadManifest(new(reference.Catalog, pin.IndexDigest), new()
        {
            Identity = reference.Manifest,
            Path = $"{name}.json",
            ContentDigest = pin.ContentDigest,
            CanonicalDigest = pin.CanonicalDigest
        }, bytes);
        return (pin, new(unit, source ? new(SourceUid, VersionUid, "1.0.0", "stable", SnapshotUid,
            SnapshotDigest, SourceCatalogKinds.ResourceManifest, "units", "catalog.yaml") : null));
    }
}
