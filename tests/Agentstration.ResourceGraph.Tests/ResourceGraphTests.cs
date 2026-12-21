using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Models;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.Resources;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Agentstration.ResourceGraph.Tests;

[TestClass]
public sealed class ResourceGraphTests
{
    [TestMethod]
    public async Task NamedRequirementsExplainMissingBindingsAndUsesWritesTheNativeDefinition()
    {
        var graph = Graph();
        var agent = graph.Add(Address("Agent", "a"), Json("{}"));
        var initial = await graph.ValidateAsync();
        var issue = initial.Issues.Single(error => error.Requirement == "model");
        Assert.AreEqual("required-binding-missing", issue.Code);
        Assert.AreEqual("ModelProfile", issue.ExpectedKind);
        Assert.AreEqual("definition.modelProfile", issue.SourceField);
        Assert.IsFalse(string.IsNullOrWhiteSpace(issue.Description));
        var model = graph.Add(Address("ModelProfile", "m"), Json("{\"provider\":{\"name\":\"p\"}}"));
        agent.Uses("model", model);
        Assert.AreEqual("m", agent.NativeDefinition.GetProperty("modelProfile").GetProperty("name").GetString());
        Assert.IsFalse((await graph.ValidateAsync()).Issues.Any(error => error.Requirement == "model"));
        Assert.IsNull(agent.Evidence);
        Assert.IsNull(model.Evidence);
    }

    [TestMethod]
    public async Task DeclarationOrderDoesNotChangeTheApplicationPlanAndExternalChecksAreExplicit()
    {
        foreach (var reverse in new[] { false, true })
        {
            var graph = Graph(new VerifiedResolver());
            (string Kind, string Name, string Definition)[] declarations = [
                ("Agent", "a", "{\"modelProfile\":{\"name\":\"m\"}}"),
                ("ModelProfile", "m", "{\"provider\":{\"name\":\"p\"}}"),
                ("ModelProvider", "p", "{\"extension\":{\"name\":\"ext\"}}")];
            foreach (var declaration in reverse ? declarations.Reverse() : declarations)
                graph.Add(Address(declaration.Kind, declaration.Name), Json(declaration.Definition));
            var plan = await graph.GetApplicationPlanAsync();
            Assert.IsTrue(plan.IsComplete, string.Join(',', plan.Validation.Issues.Select(error => error.Code)));
            CollectionAssert.AreEqual(new[] { "p", "m", "a" }, plan.Order.Select(node => node.Address.Name).ToArray());
            Assert.IsTrue(plan.Validation.Bindings.Any(binding => binding.State == ResourceGraphBindingState.Declared));
            Assert.IsTrue(plan.Validation.Bindings.Any(binding => binding.State == ResourceGraphBindingState.Persisted));
        }
        var uncheckedGraph = Graph();
        uncheckedGraph.Add(Address("ModelProvider", "p"), Json("{\"extension\":{\"name\":\"ext\"}}"));
        var uncheckedPlan = await uncheckedGraph.GetApplicationPlanAsync();
        Assert.IsFalse(uncheckedPlan.IsComplete);
        Assert.AreEqual("external-reference-unverified", uncheckedPlan.Validation.Issues.Single().Code);
    }

    [TestMethod]
    public async Task UnknownIncompatibleConflictingAndCrossGraphBindingsAreDiagnosed()
    {
        var graph = Graph();
        var agent = graph.Add(Address("Agent", "a"), Json("{\"modelProfile\":{\"name\":\"original\"}}"));
        var model = graph.Add(Address("ModelProfile", "new"), Json("{}"));
        agent.Uses("unknown", model).Uses("model", model).Uses("runtime", model);
        var errors = (await graph.ValidateAsync()).Issues.Select(error => error.Code).ToArray();
        CollectionAssert.IsSubsetOf(new[] { "unknown-requirement", "conflicting-native-reference", "target-kind-mismatch" }, errors);
        Assert.AreEqual("original", agent.NativeDefinition.GetProperty("modelProfile").GetProperty("name").GetString());
        var other = Graph().Add(Address("ModelProfile", "outside"), Json("{}"));
        var empty = graph.Add(Address("Agent", "b"), Json("{}"));
        empty.Uses("model", other);
        Assert.IsTrue((await graph.ValidateAsync()).Issues.Any(error => error.Code == "target-outside-graph"));
    }

    [TestMethod]
    public async Task ScopeAmbiguityAndHistoricalUidNeverFallBackToAReplacementName()
    {
        var tenant = ResourceScopeRef.Tenant(Guid.NewGuid());
        var graph = new ResourceGraph([new ModelProfileResourceGraphFamily(), new ModelProviderResourceGraphFamily()], scope => [scope, ResourceScopeRef.Instance]);
        graph.Add(Address("ModelProvider", "p"), Json("{}"));
        graph.Add(Address("ModelProvider", "p", tenant), Json("{}"));
        var profile = graph.Add(Address("ModelProfile", "m", tenant), Json("{\"provider\":{\"name\":\"p\"}}"));
        Assert.IsTrue((await graph.ValidateAsync()).Issues.Any(error => error.Resource == profile.Address && error.Code == "reference-ambiguous"));
        var exact = Graph();
        var uid = Guid.NewGuid();
        exact.Add(Address("ModelProvider", "p"), Json("{}"), new(uid, 1));
        exact.Add(Address("ModelProfile", "m"), JsonSerializer.SerializeToElement(new { provider = new { name = "p", resourceUid = Guid.NewGuid(), generation = 1 } }));
        Assert.IsTrue((await exact.ValidateAsync()).Issues.Any(error => error.Code == "reference-pin-mismatch"));
        var forbidden = ResourceScopeRef.Workspace(Guid.NewGuid());
        exact.Add(Address("ModelProfile", "foreign"), JsonSerializer.SerializeToElement(new { provider = new { name = "p", scopeRef = forbidden.Value } }));
        Assert.IsTrue((await exact.ValidateAsync()).Issues.Any(error => error.Code == "reference-outside-scope"));
    }

    [TestMethod]
    public async Task DuplicateIdentitiesAndMissingPublicationsPreventACompletePlan()
    {
        var graph = Graph();
        graph.Add(Address("ModelProvider", "p"), Json("{}"));
        graph.Add(Address("ModelProvider", "p"), Json("{}"));
        graph.Add(Address("ModelProfile", "m"), Json("{\"provider\":{\"name\":\"p\",\"version\":\"2\"}}"));
        var plan = await graph.GetApplicationPlanAsync();
        Assert.IsFalse(plan.IsComplete);
        Assert.IsTrue(plan.Validation.Issues.Any(error => error.Code == "duplicate-resource"));
        Assert.IsTrue(plan.Validation.Issues.Any(error => error.Code == "publication-not-declared"));
    }

    [TestMethod]
    public void AlgorithmsAndResourceContractsHaveNoBackDependencyOnConsumers()
    {
        Assert.IsFalse(typeof(Agentstration.DependencyGraph.DependencyGraph<string>).Assembly.GetReferencedAssemblies()
            .Any(name => name.Name!.StartsWith("Agentstration.", StringComparison.Ordinal)));
        CollectionAssert.AreEquivalent(new[] { "Agentstration.Resources" }, typeof(IResourceGraphFamily).Assembly.GetReferencedAssemblies()
            .Where(name => name.Name!.StartsWith("Agentstration.", StringComparison.Ordinal)).Select(name => name.Name).ToArray());
        CollectionAssert.AreEquivalent(new[] { "Agentstration.Resources", "Agentstration.ResourceGraph.Contracts", "Agentstration.DependencyGraph" }, typeof(ResourceGraph).Assembly.GetReferencedAssemblies()
            .Where(name => name.Name!.StartsWith("Agentstration.", StringComparison.Ordinal)).Select(name => name.Name).ToArray());
    }

    [TestMethod]
    public async Task PersistedDefinitionsCannotBeReboundAndExactNativeAddressesRetainTheirPins()
    {
        var graph = Graph();
        var agent = graph.Add(Address("Agent", "saved"), Json("{}"), new(Guid.NewGuid(), 2));
        var model = graph.Add(Address("ModelProfile", "m"), Json("{}"));
        agent.Uses("model", model);
        Assert.IsTrue((await graph.ValidateAsync()).Issues.Any(error => error.Code == "persisted-definition-read-only"));
        var uid = Guid.NewGuid();
        var native = JsonSerializer.SerializeToElement(new { address = new { name = "operation", scopeRef = "/instance", @namespace = "default" }, resourceUid = uid, generation = 7 });
        var reference = ResourceGraphNativeReference.Read(native)!;
        Assert.AreEqual(uid, reference.Uid);
        Assert.AreEqual(7, reference.Generation);
        Assert.AreEqual(ResourceScopeRef.Instance, reference.Resource.ScopeRef);
        var typePin = ResourceGraphNativeReference.Read(JsonSerializer.SerializeToElement(new { type = new { name = "http" }, typeUid = uid, version = "1.0.0" }))!;
        Assert.AreEqual(uid, typePin.Uid);
        Assert.AreEqual("http", typePin.Resource.Name);
        Assert.AreEqual("1.0.0", typePin.Version);
    }

    [TestMethod]
    public async Task NativeExtensionSelectorIsUnverifiedRatherThanAnAbsentBinding()
    {
        var graph = Graph();
        graph.Add(Address("ModelProvider", "p"), Json("{\"extension\":{\"id\":\"Agentstration.Extensions.Ollama\"}}"));
        var validation = await graph.ValidateAsync();
        Assert.AreEqual("external-reference-unverified", validation.Issues.Single().Code);
        Assert.AreEqual("extension", validation.Issues.Single().Requirement);
        Assert.AreEqual(ResourceGraphBindingState.UnverifiedExternal, validation.Bindings.Single().State);
        Assert.IsFalse(validation.IsValid);
    }

    [TestMethod]
    public async Task UnknownPhysicalIdentityIsNotMistakenForAKnownMismatchingPin()
    {
        var graph = Graph();
        graph.Add(Address("ModelProvider", "p"), Json("{}"));
        graph.Add(Address("ModelProfile", "m"), JsonSerializer.SerializeToElement(new { provider = new { name = "p", resourceUid = Guid.NewGuid(), generation = 1 } }));
        var plan = await graph.GetApplicationPlanAsync();
        Assert.IsFalse(plan.IsComplete);
        Assert.IsTrue(plan.Validation.Issues.Any(error => error.Code == "physical-reference-unverified"));
        Assert.IsFalse(plan.Validation.Issues.Any(error => error.Code == "reference-pin-mismatch"));
    }

    [TestMethod]
    public async Task FluentOutputBindingWritesTheNativePromiseWithoutInventingAnOperationUid()
    {
        var graph = new ResourceGraph([new InstructionFamily(), new ConsumerFamily()]);
        var consumer = graph.Add(Address("Consumer", "c"), Json("{}"));
        var instruction = graph.Add(Address("Instruction", "discovery"), Json("{}"));
        consumer.Uses("source", instruction.Output("records"));
        var reference = consumer.NativeDefinition.GetProperty("source").GetProperty("resourceRef");
        Assert.AreEqual("discovery", reference.GetProperty("name").GetString());
        Assert.AreEqual("records", reference.GetProperty("output").GetString());
        Assert.IsFalse(reference.TryGetProperty("resourceUid", out _));
        var plan = await graph.GetApplicationPlanAsync();
        Assert.IsTrue(plan.IsComplete);
        CollectionAssert.AreEqual(new[] { "discovery", "c" }, plan.Order.Select(node => node.Address.Name).ToArray());
        consumer.Uses("source", instruction.Output("missing"));
        Assert.IsTrue((await graph.ValidateAsync()).Issues.Any(error => error.Code == "output-not-declared"));
    }

    [TestMethod]
    public async Task NewFamilyAndDeferredOutputNeedNoAlgorithmChangeAndFunctionalCyclesDoNotBlock()
    {
        var graph = new ResourceGraph([new InstructionFamily(), new ConsumerFamily()]);
        var consumer = graph.Add(Address("Consumer", "c"), Json("{\"source\":{\"name\":\"discovery\",\"output\":\"records\"}}"));
        graph.Add(Address("Instruction", "discovery"), Json("{}"));
        var plan = await graph.GetApplicationPlanAsync();
        Assert.IsTrue(plan.IsComplete);
        Assert.AreEqual(ResourceGraphBindingState.DeferredOutput, plan.Validation.Bindings.Single().State);
        CollectionAssert.AreEqual(new[] { "discovery", "c" }, plan.Order.Select(node => node.Address.Name).ToArray());
        var missing = new ResourceGraph([new ConsumerFamily()]);
        missing.Add(consumer.Address, consumer.NativeDefinition);
        Assert.AreEqual("output-producer-missing", (await missing.ValidateAsync()).Issues.Single().Code);
        var cycle = new ResourceGraph([new FunctionalFamily(false)]);
        cycle.Add(Address("Functional", "a"), Json("{\"other\":{\"name\":\"b\"}}"));
        cycle.Add(Address("Functional", "b"), Json("{\"other\":{\"name\":\"a\"}}"));
        Assert.IsTrue((await cycle.GetApplicationPlanAsync()).IsComplete);
        var hardCycle = new ResourceGraph([new FunctionalFamily(true)]);
        foreach (var node in cycle.Nodes) hardCycle.Add(node.Address, node.NativeDefinition);
        Assert.IsFalse((await hardCycle.GetApplicationPlanAsync()).IsComplete);
    }

    private static ResourceGraph Graph(IResourceGraphExternalResolver? external = null) =>
        new([new AgentResourceGraphFamily(), new ModelProfileResourceGraphFamily(), new ModelProviderResourceGraphFamily()], external: external);
    private static ScopedResourceAddress Address(string kind, string name, ResourceScopeRef? scope = null) => new(scope ?? ResourceScopeRef.Instance, ResourceNamespace.Default, kind, name);
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    private sealed class VerifiedResolver : IResourceGraphExternalResolver
    {
        public Task<ResourceGraphExternalTarget?> ResolveAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken) => Task.FromResult<ResourceGraphExternalTarget?>(
            new(new(lookup.Reference.Resource.ScopeRef ?? lookup.Consumer.ScopeRef, lookup.Reference.Resource.Namespace ?? lookup.Consumer.Namespace,
                lookup.TargetKind, lookup.Reference.Resource.Name), new(Guid.NewGuid(), 1), []));
    }

    private sealed class InstructionFamily : IResourceGraphFamily
    {
        public string Kind => "Instruction";
        public ResourceGraphDescription Describe(JsonElement nativeDefinition) => new([]) { Outputs = [new("records", "Operation")] };
        public JsonElement Bind(JsonElement nativeDefinition, string requirement, ResourceGraphReference target) => throw new NotSupportedException();
    }
    private sealed class ConsumerFamily : IResourceGraphFamily
    {
        public string Kind => "Consumer";
        public ResourceGraphDescription Describe(JsonElement nativeDefinition) => new([ResourceGraphNativeReference.Requirement("source", "Operation produced by discovery.", "Operation", "source",
            ResourceGraphNativeReference.Field(nativeDefinition, "source"), producerKind: "Instruction")]);
        public JsonElement Bind(JsonElement nativeDefinition, string requirement, ResourceGraphReference target) =>
            ResourceGraphNativeReference.WriteSelector(nativeDefinition, target, "source");
    }
    private sealed class FunctionalFamily(bool orders) : IResourceGraphFamily
    {
        public string Kind => "Functional";
        public ResourceGraphDescription Describe(JsonElement nativeDefinition) => new([ResourceGraphNativeReference.Requirement("other", "Related peer.", "Functional", "other",
            nativeDefinition.GetProperty("other"), ordersApplication: orders)]);
        public JsonElement Bind(JsonElement nativeDefinition, string requirement, ResourceGraphReference target) => throw new NotSupportedException();
    }
}
