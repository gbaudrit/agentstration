using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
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

    [TestMethod]
    [DataRow("authorized")]
    [DataRow("unauthorized")]
    [DataRow("unlisted-publication")]
    [DataRow("unlisted-flow")]
    [DataRow("wrong-owner")]
    [DataRow("missing-etag")]
    [DataRow("implicit-scope")]
    [DataRow("implicit-version")]
    [DataRow("active-version")]
    public async Task FlowDependencyBorrowsOnlyAnExactAuthorizedListedPublication(string scenario)
    {
        const string version = "1.0.0";
        const string publicationETag = "publication-etag";
        var id = new FlowId("artifact-storage-filesystem-write-builtin");
        var owner = ResourceScopeRef.Instance;
        var address = new ScopedResourceAddress(owner, id.Namespace, FlowResourceKinds.Flow, id.Value);
        var definition = new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input)], [], []);
        var instant = DateTimeOffset.UnixEpoch;
        var flow = new FlowResource(owner, id, id.Value, null, "2.0.0", true, "2.0.0", definition,
            new Dictionary<string, string>(), instant, instant);
        var publication = new FlowVersion(owner, id, version, null, definition, flow.Metadata, instant)
        { ResourceUid = scenario == "wrong-owner" ? Guid.NewGuid() : flow.Uid };
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        repository.Setup(value => value.GetExactAsync(owner, id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredFlow(flow, "definition-etag", instant));
        repository.Setup(value => value.GetVersionExactAsync(owner, id, version, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredFlowVersion(publication, scenario == "missing-etag" ? "" : publicationETag, instant));
        var flowCatalogue = new Mock<IFlowDiscoveryPolicy>(MockBehavior.Strict);
        flowCatalogue.Setup(policy => policy.FindUnlistedFlowsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == flow.Uid),
            It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid>(scenario == "unlisted-flow" ? [flow.Uid] : []));
        var candidate = FlowPublicationCandidate.Create(flow, version);
        flowCatalogue.Setup(policy => policy.FindUnlistedPublicationsAsync(It.Is<IReadOnlyCollection<FlowPublicationCandidate>>(values => values.Single() == candidate),
            It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<FlowPublicationCandidate>(scenario == "unlisted-publication" ? [candidate] : []));
        var access = new Mock<IResourceAccessPolicyService>(MockBehavior.Strict);
        access.Setup(policy => policy.EvaluateReadOnlyAsync(new(flow.Uid, owner, id.Namespace, address.Kind), Scope,
            ResourceAccessAction.Use, It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceAccessDecision(scenario != "unauthorized", "fixture"));
        var scopes = new Mock<IResourceScopeResolver>(MockBehavior.Strict);
        scopes.Setup(value => value.ResolveAsync(Scope, It.IsAny<CancellationToken>())).ReturnsAsync(new ResolvedResourceScope(
            new(3, Scope, ResourceScopeKind.Workspace, Workspace.ToString("D"), null),
            [new(1, owner, ResourceScopeKind.Instance, "instance", null)]));
        var resolver = new BootstrapExistingDependencyResolver(Mock.Of<IResourceStore>(MockBehavior.Strict), access.Object,
            new(scopes.Object), Mock.Of<IResourceManifestBindingReferenceResolver>(), Mock.Of<IAgentResourceQueries>(),
            flows: new FlowService(repository.Object, TimeProvider.System, [], null!), flowCatalogue: flowCatalogue.Object);

        var call = new
        {
            resourceId = id.Value,
            scopeRef = scenario == "implicit-scope" ? null : owner.Value,
            versionStrategy = scenario == "active-version" ? "active" : "exact",
            version = scenario == "implicit-version" ? null : version
        };
        var caller = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = FlowResourceKinds.Flow,
            Metadata = new() { Name = "crawl4ai-acquisition" },
            Definition = JsonSerializer.SerializeToElement(new { graph = new { steps = new[] { new { flow = call } } } })
        };
        var profile = new LoadedBootstrapProfile(new("crawl4ai", "Crawl4AI", null, BootstrapProfileScope.Workspace, 1, 1, "test", []),
            "", [new(caller, "flow.yaml")]);
        var candidates = new BootstrapPinnedDependencyCatalog(Scope, [],
            new Dictionary<BootstrapCatalogUnitPin, IReadOnlyList<ResourceManifestBindingSelection>>(),
            new HashSet<ScopedResourceAddress> { new(Scope, caller.Metadata.Namespace, caller.Kind, caller.Metadata.Name) },
            (_, _, _) => throw new InvalidOperationException("The Flow must resolve from its existing publication."),
            new(new ResourceManifestCatalogReader()), _ => { });

        var dependency = await new BootstrapCompositionDependencyPlanner(scopes.Object, resolver).ResolveAsync(Scope, [profile], candidates, default);

        if (scenario == "authorized")
        {
            Assert.IsTrue(dependency.IsComplete, string.Join(',', dependency.Issues.Select(issue => issue.Code)));
            var edge = dependency.Edges.Single();
            Assert.AreEqual("Persisted", edge.State);
            Assert.AreEqual(address, edge.TargetAddress);
            Assert.AreEqual(new BootstrapCompositionDependencyRevision(flow.Uid, null, publicationETag, version), edge.Revision);
        }
        else
        {
            Assert.IsFalse(dependency.IsComplete);
            Assert.AreEqual("reference-unavailable", dependency.Issues.Single().Code);
            Assert.DoesNotContain(edge => edge.State == "Persisted", dependency.Edges);
            if (scenario == "unlisted-publication")
                Assert.AreEqual(publication, (await repository.Object.GetVersionExactAsync(owner, id, version, default))?.Value);
        }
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
