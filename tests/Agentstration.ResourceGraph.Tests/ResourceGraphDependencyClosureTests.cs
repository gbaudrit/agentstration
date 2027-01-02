using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Models;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceGraph.Tests;

[TestClass]
public sealed class ResourceGraphDependencyClosureTests
{
    private static readonly ResourceScopeRef Workspace = ResourceScopeRef.Workspace(Guid.Parse("9d5501f1-444a-4a14-8f3e-683bd5b11d13"));
    private static readonly ResourceScopeRef OtherWorkspace = ResourceScopeRef.Workspace(Guid.Parse("f6211025-307f-427c-8e10-fd176fa7966b"));

    [TestMethod]
    public async Task ExpandsOnlyRequiredNativeDefinitionsAndKeepsBothReasonsForASharedEffect()
    {
        var root = Json("""{"modelProfile":{"name":"shared"}}""");
        foreach (var names in new[] { new[] { "agent-a", "agent-b" }, ["agent-b", "agent-a"] })
        {
            var existing = new ProviderRegistration();
            var graph = Graph(existing);
            foreach (var name in names) graph.Add(Address("Agent", name), root);
            var catalogue = new Catalogue(ResolveModel);

            var plan = await graph.ResolveDependencyClosureAsync(catalogue);

            Assert.IsTrue(plan.IsComplete, string.Join(',', plan.Validation.Issues.Select(issue => issue.Code)));
            CollectionAssert.AreEqual(new[] { "provider", "shared", "agent-a", "agent-b" }, plan.Order.Select(node => node.Address.Name).ToArray());
            Assert.HasCount(2, plan.Validation.Bindings.Where(binding => binding.TargetId == ResourceGraph.Id(Address("ModelProfile", "shared"))).ToArray());
            Assert.HasCount(2, catalogue.Requests.Where(lookup => lookup.TargetKind == "ModelProfile").ToArray());
            Assert.HasCount(1, catalogue.Requests.Where(lookup => lookup.TargetKind == "ModelProvider").ToArray());
            Assert.AreEqual("revision:shared", plan.Order.Single(node => node.Address.Name == "shared").CatalogPublicationFingerprint);
            Assert.IsNull(plan.Order.Single(node => node.Address.Name == "shared").Evidence);
            Assert.Contains(binding => binding.State == ResourceGraphBindingState.Persisted, plan.Validation.Bindings);
            Assert.AreEqual(1, existing.RegistrationReads);
            Assert.HasCount(2, graph.Nodes);
        }
    }

    [TestMethod]
    public async Task PriorDiscoveryDoesNotAuthorizeASecondConsumerOrAcceptDifferentPinnedContent()
    {
        foreach (var denySecond in new[] { true, false })
        {
            var graph = Graph(new ProviderRegistration());
            graph.Add(Address("Agent", "agent-a"), Json("""{"modelProfile":{"name":"shared"}}"""));
            graph.Add(Address("Agent", "agent-b"), Json("""{"modelProfile":{"name":"shared"}}"""));
            var catalogue = new Catalogue(lookup => lookup.Consumer.Name == "agent-b"
                ? denySecond
                    ? new(ResourceGraphCatalogState.Unavailable)
                    : Declared("ModelProfile", "shared", """{"provider":{"name":"other"}}""", "other-pin")
                : ResolveModel(lookup));

            var plan = await graph.ResolveDependencyClosureAsync(catalogue);

            Assert.IsFalse(plan.IsComplete);
            var issue = plan.Validation.Issues.Single();
            Assert.AreEqual(Address("Agent", "agent-b"), issue.Resource);
            Assert.AreEqual(denySecond ? "reference-unavailable" : "catalog-reference-incompatible", issue.Code);
        }
    }

    [TestMethod]
    [DataRow(ResourceGraphCatalogState.Ambiguous, "catalog-reference-ambiguous", ResourceGraphBindingState.Invalid)]
    [DataRow(ResourceGraphCatalogState.Incompatible, "catalog-reference-incompatible", ResourceGraphBindingState.Invalid)]
    [DataRow(ResourceGraphCatalogState.Promised, "catalog-reference-promised", ResourceGraphBindingState.UnverifiedExternal)]
    [DataRow(ResourceGraphCatalogState.Unavailable, "reference-unavailable", ResourceGraphBindingState.Unavailable)]
    public async Task UnavailableCataloguesRemainExplicitBlockers(ResourceGraphCatalogState state, string code, ResourceGraphBindingState bindingState)
    {
        var graph = Graph();
        graph.Add(Address("ModelProfile", "model"), Json("""{"provider":{"name":"provider"}}"""));
        var catalogue = new Catalogue(_ => new(state));

        var plan = await graph.ResolveDependencyClosureAsync(catalogue);

        Assert.IsFalse(plan.IsComplete);
        Assert.AreEqual(code, plan.Validation.Issues.Single().Code);
        Assert.AreEqual(bindingState, plan.Validation.Bindings.Single().State);
        Assert.HasCount(1, catalogue.Requests);
    }

    [TestMethod]
    public async Task RefusesOutOfScopeAndPhysicalReferencesWithoutSearchingTheCatalogue()
    {
        var graph = Graph();
        var physical = Guid.Parse("dca8b662-1c47-4e31-b340-d7cd78776507");
        graph.Add(Address("ModelProfile", "outside"), JsonSerializer.SerializeToElement(new
        {
            provider = new { name = "shared", scopeRef = OtherWorkspace.Value }
        }));
        graph.Add(Address("ModelProfile", "physical"), JsonSerializer.SerializeToElement(new
        {
            provider = new { name = "provider", resourceUid = physical }
        }));
        var catalogue = new Catalogue(ResolveModel);

        var plan = await graph.ResolveDependencyClosureAsync(catalogue);

        Assert.IsFalse(plan.IsComplete);
        Assert.Contains(issue => issue.Code == "reference-outside-scope", plan.Validation.Issues);
        Assert.Contains(issue => issue.Code == "external-reference-unverified", plan.Validation.Issues);
        Assert.IsEmpty(catalogue.Requests);
    }

    [TestMethod]
    public async Task RejectsAWrongNativePublicationBeforeLookingUpItsDependencies()
    {
        var graph = Graph();
        graph.Add(Address("ModelProfile", "model"), Json("""{"provider":{"name":"provider","version":"2.0.0"}}"""));
        var catalogue = new Catalogue(ResolveModel);

        var plan = await graph.ResolveDependencyClosureAsync(catalogue);

        Assert.IsFalse(plan.IsComplete);
        Assert.AreEqual("publication-not-declared", plan.Validation.Issues.Single().Code);
        Assert.AreEqual("ModelProvider", catalogue.Requests.Single().TargetKind);
    }

    [TestMethod]
    public async Task ReportsCycleThroughAnExpandedResourceWithNoPhysicalUid()
    {
        var graph = new ResourceGraph([new PeerFamily()]);
        graph.Add(Address("Peer", "first"), Json("""{"next":{"name":"second"}}"""));
        var catalogue = new Catalogue(_ => Declared("Peer", "second", """{"next":{"name":"first"}}"""));

        var plan = await graph.ResolveDependencyClosureAsync(catalogue);

        Assert.IsFalse(plan.IsComplete);
        CollectionAssert.IsSubsetOf(new[] { ResourceGraph.Id(Address("Peer", "first")), ResourceGraph.Id(Address("Peer", "second")) },
            plan.Dependencies.Cycles.Single().ToArray());
        Assert.HasCount(2, plan.Validation.Issues.Where(issue => issue.Code == "dependency-cycle").ToArray());
        Assert.HasCount(1, catalogue.Requests);
    }

    private static ResourceGraph Graph(IResourceGraphExternalResolver? external = null) => new(
        [new AgentResourceGraphFamily(), new ModelProfileResourceGraphFamily(), new ModelProviderResourceGraphFamily()], external: external);

    private static ScopedResourceAddress Address(string kind, string name) => new(Workspace, ResourceNamespace.Default, kind, name);
    private static JsonElement Json(string source) => JsonSerializer.Deserialize<JsonElement>(source);
    private static ResourceGraphCatalogResolution Declared(string kind, string name, string definition, string? pin = null) =>
        new(ResourceGraphCatalogState.Declared, new(Address(kind, name), Json(definition), pin ?? $"revision:{name}"));

    private static ResourceGraphCatalogResolution ResolveModel(ResourceGraphLookup lookup) => lookup.TargetKind switch
    {
        "ModelProfile" => Declared("ModelProfile", "shared", """{"provider":{"name":"provider"}}"""),
        "ModelProvider" => Declared("ModelProvider", "provider", """{"extension":{"name":"registration"}}"""),
        _ => new(ResourceGraphCatalogState.Unavailable)
    };

    private sealed class Catalogue(Func<ResourceGraphLookup, ResourceGraphCatalogResolution> resolve) : IResourceGraphDependencyCatalog
    {
        public List<ResourceGraphLookup> Requests { get; } = [];

        public Task<ResourceGraphCatalogResolution> ResolveAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(lookup);
            return Task.FromResult(resolve(lookup));
        }
    }

    private sealed class ProviderRegistration : IResourceGraphExternalResolver
    {
        public int RegistrationReads { get; private set; }

        public Task<ResourceGraphExternalTarget?> ResolveAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (lookup.TargetKind == "ExtensionRegistration") RegistrationReads++;
            else if (lookup.TargetKind != "RuntimeProfile") return Task.FromResult<ResourceGraphExternalTarget?>(null);
            return Task.FromResult<ResourceGraphExternalTarget?>(new(Address(lookup.TargetKind, lookup.Reference.Resource.Name),
                new(Guid.Parse("2bf0a794-ce78-439a-bcce-00879c668839"), 1), []));
        }
    }

    private sealed class PeerFamily : IResourceGraphFamily
    {
        public string Kind => "Peer";
        public ResourceGraphDescription Describe(JsonElement definition) => new([
            ResourceGraphNativeReference.Requirement("next", "Next peer", Kind, "next", definition.GetProperty("next"))]);
        public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) =>
            throw new NotSupportedException();
    }
}
