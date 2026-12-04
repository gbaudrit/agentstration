using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Agents;
using Agentstration.ConnectedServices;
using Agentstration.DataSources;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Knowledge;
using Agentstration.Models;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task NantesGraphOrderIsIndependentOfManifestOrderWithoutDiscoveryOrPhysicalUids()
    {
        var resources = await NantesGraphResourcesAsync();
        string[]? expected = null;
        for (var seed = 0; seed < 12; seed++)
        {
            var random = new Random(seed);
            var plan = await new BootstrapResourceGraphPlanner(GraphFamilies()).PlanAsync(resources.OrderBy(_ => random.Next()).ToArray(), default);
            Assert.IsEmpty(plan.UnmodeledKinds);
            Assert.IsTrue(plan.Graph.Dependencies.IsComplete);
            Assert.HasCount(10, plan.Order);
            Assert.IsTrue(plan.Issues.Values.SelectMany(issues => issues).All(issue => issue.Code == "external-reference-unverified"));
            Assert.HasCount(2, plan.Graph.Validation.Bindings.Where(binding => binding.State == ResourceGraphBindingState.DeferredOutput));
            Assert.IsTrue(plan.Graph.Order.All(node => node.Evidence is null));
            Assert.IsFalse(plan.Graph.IsComplete); // External availability has deliberately not been checked by this pure calculation.
            var names = plan.Graph.Order.Select(node => node.Address.Kind + "/" + node.Address.Name).ToArray();
            expected ??= names;
            CollectionAssert.AreEqual(expected, names);
            Before("ConnectedService/nantes-alertes-openapi", "ConnectedServiceOperationDiscovery/nantes-operations");
            Before("ConnectedServiceOperationDiscovery/nantes-operations", "DataSource/nantes-alertes");
            Before("Storage/nantes-alertes-content", "DataSource/nantes-alertes");
            Before("DataSource/nantes-alertes", "KnowledgeSource/nantes-alertes");
            Before("DataSource/nantes-actualites", "KnowledgeSource/nantes-alertes");
            Assert.IsFalse(plan.Graph.Validation.Bindings.Any(binding => binding.Source.Kind == "DataSource" && binding.TargetId.EndsWith(":Storage:nantes-alertes-jsonb", StringComparison.Ordinal)));
            void Before(string first, string second) => Assert.IsTrue(Array.IndexOf(names, first) < Array.IndexOf(names, second));
        }
    }

    [TestMethod]
    public async Task MissingDiscoveryProducerAndUnknownOutputRetainNamedRequirementDescriptions()
    {
        var resources = await NantesGraphResourcesAsync();
        var producer = resources.Single(item => item.Resource.Kind == "ConnectedServiceOperationDiscovery" && item.Resource.Metadata.Name == "nantes-operations");
        var missing = await new BootstrapResourceGraphPlanner(GraphFamilies()).PlanAsync(resources.Except([producer]).ToArray(), default);
        var issue = missing.Issues.Values.SelectMany(value => value).Single(value => value.Code == "output-producer-missing");
        Assert.AreEqual("operation", issue.Requirement);
        Assert.AreEqual("ConnectedServiceOperation", issue.ExpectedKind);
        Assert.IsFalse(string.IsNullOrWhiteSpace(issue.Description));
        Assert.IsFalse(missing.Graph.IsComplete);
        var changed = JsonNode.Parse(producer.Resource.Definition.GetRawText())!;
        changed["operations"]![0]!["name"] = "other";
        var unknown = resources.Select(item => item == producer ? item with { Resource = item.Resource with { Definition = JsonSerializer.SerializeToElement(changed) } } : item).ToArray();
        var invalid = await new BootstrapResourceGraphPlanner(GraphFamilies()).PlanAsync(unknown, default);
        Assert.IsTrue(invalid.Issues.Values.SelectMany(value => value).Any(value => value.Code == "output-not-declared"));
    }

    [TestMethod]
    public async Task ExistingBootstrapPreviewAndExecuteUseTheSameComputedOrderAndDigestChecks()
    {
        using var root = new TemporaryDirectory();
        var path = Path.Combine(root.Path, "graph");
        Directory.CreateDirectory(path);
        EnsureInstanceProfileDescriptor(path);
        await File.WriteAllTextAsync(Path.Combine(path, "10-agent.yaml"), """
            apiVersion: agentstration.io/v1
            kind: Agent
            metadata:
              name: agent
            definition:
              modelProfile:
                name: model
            """);
        await File.WriteAllTextAsync(Path.Combine(path, "90-model.yaml"), """
            apiVersion: agentstration.io/v1
            kind: ModelProfile
            metadata:
              name: model
            definition:
              provider:
                name: existing-provider
            """);
        var applied = new List<string>();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Agentstration:Bootstrap:Path"] = root.Path }).Build();
        var service = new DeclarativeBootstrapService(configuration, new BootstrapProfileCatalog(configuration, new TestHostEnvironment(root.Path)),
            [new GraphRecordingHandler("Agent", applied), new GraphRecordingHandler("ModelProfile", applied)], NullLogger<DeclarativeBootstrapService>.Instance,
            graphPlanner: new BootstrapResourceGraphPlanner(GraphFamilies()));
        var selection = new BootstrapProfileSelection(["graph"]);
        var preview = await service.PreviewAsync(selection, default);
        Assert.IsTrue(preview.CanApply);
        CollectionAssert.AreEqual(new[] { "ModelProfile", "Agent" }, preview.Resources.Select(item => item.Kind).ToArray());
        var stale = await service.ExecuteAsync(selection, default, expectedDigest: "stale");
        Assert.IsNotNull(stale.Error);
        Assert.IsEmpty(applied);
        var result = await service.ExecuteAsync(selection, default, expectedDigest: preview.Digest);
        Assert.IsNull(result.Error, result.Error);
        CollectionAssert.AreEqual(new[] { "ModelProfile", "Agent" }, applied);
        var replay = await service.ExecuteAsync(selection, default, expectedDigest: preview.Digest);
        Assert.IsNull(replay.Error, replay.Error);
        Assert.HasCount(2, applied); // The existing handler's idempotence contract is preserved.
    }

    [TestMethod]
    public async Task NativeDataSourceCanBindANamedDiscoveryOutputThroughTheFluentApi()
    {
        var graph = new Agentstration.ResourceGraph.ResourceGraph(GraphFamilies());
        var discovery = graph.Add(new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default, "ConnectedServiceOperationDiscovery", "discover"),
            new { connectedService = new { resourceRef = new { name = "service" } }, operations = new[] { new { name = "records" } } });
        var source = graph.Add(new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default, "DataSource", "source"),
            new { dataset = new { acquisition = new { } } });
        var missing = await graph.ValidateAsync();
        Assert.IsTrue(missing.Issues.Any(issue => issue.Resource.Kind == "DataSource" && issue.Requirement == "operation" && issue.Code == "required-binding-missing"));
        source.Uses("operation", discovery.Output("records"));
        var native = source.NativeDefinition.GetProperty("dataset").GetProperty("acquisition").GetProperty("operation").GetProperty("resourceRef");
        Assert.AreEqual("discover", native.GetProperty("name").GetString());
        Assert.AreEqual("records", native.GetProperty("output").GetString());
        Assert.IsFalse(native.TryGetProperty("resourceUid", out _));
        var plan = await graph.GetApplicationPlanAsync();
        Assert.IsTrue(plan.Validation.Bindings.Any(binding => binding.Source.Kind == "DataSource" && binding.State == ResourceGraphBindingState.DeferredOutput));
        CollectionAssert.AreEqual(new[] { "discover", "source" }, plan.Order.Select(node => node.Address.Name).ToArray());
    }

    private static IResourceGraphFamily[] GraphFamilies() => [new AgentResourceGraphFamily(), new ModelProfileResourceGraphFamily(),
        new ModelProviderResourceGraphFamily(), new StorageResourceGraphFamily(), new ConnectedServiceResourceGraphFamily(),
        new DataSourceResourceGraphFamily(), new KnowledgeSourceResourceGraphFamily(), new SchemaResourceGraphFamily(), new DiscoveryResourceGraphFamily()];

    private static async Task<BootstrapGraphResource[]> NantesGraphResourcesAsync()
    {
        var root = FindRepositoryRoot();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Agentstration:Bootstrap:Path"] = Path.Combine(root, "deploy", "bootstrap", "profiles") }).Build();
        var loaded = (await new BootstrapProfileCatalog(configuration, new TestHostEnvironment(root)).LoadAsync(["nantes-alertes"], default)).Single();
        return loaded.Resources.Select(source =>
        {
            var resource = source.Resource;
            if (resource.Kind == "Storage" && resource.Metadata.Name == "nantes-alertes-jsonb")
            {
                // Supply the selected external profile binding; its availability remains unverified here.
                var definition = JsonNode.Parse(resource.Definition.GetRawText())!;
                definition["connectedService"] = new JsonObject { ["name"] = "documents-database", ["scopeRef"] = "/instance" };
                resource = resource with { Definition = JsonSerializer.SerializeToElement(definition) };
            }
            return new BootstrapGraphResource(source.Location, resource, ResourceScopeRef.Instance);
        }).ToArray();
    }

    private sealed class GraphRecordingHandler(string kind, List<string> applied) : IBootstrapResourceHandler
    {
        public string Kind => kind;
        public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
        public Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken cancellationToken)
        {
            if (kind == "Agent" && !planning.Contains("ModelProfile", "model", "default")) throw new InvalidOperationException("model must be planned first");
            return Task.FromResult(new BootstrapResourcePlanResult(applied.Contains(kind, StringComparer.Ordinal) ? BootstrapResourceDisposition.Skip : BootstrapResourceDisposition.Create));
        }
        public Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
        {
            if (applied.Contains(kind, StringComparer.Ordinal)) return Task.FromResult(BootstrapResourceApplyResult.Skipped);
            if (kind == "Agent" && !applied.Contains("ModelProfile", StringComparer.Ordinal)) throw new InvalidOperationException("model must be applied first");
            applied.Add(kind);
            return Task.FromResult(BootstrapResourceApplyResult.Created);
        }
    }
}
