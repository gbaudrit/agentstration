using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Functions;
using Agentstration.Functions.Contracts;
using Agentstration.Identity;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Triggers;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class SystemGraphFunctionAndTriggerTests
{
    [TestMethod]
    public async Task TransformationRetainsTheRecordedKindAndDistinctPublicationDigests()
    {
        var scope = ResourceScopeRef.Instance;
        var store = new MemoryResourceStore(new CurrentRequestContext());
        var original = new FunctionKindVersion("1.0.0", "native", NativeFunctionKindContract.DefinitionSchema);
        var successor = original with { Version = "2.0.0" };
        var kind = new FunctionKindResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = FunctionResourceKinds.FunctionKind,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 2,
            Metadata = new() { Name = "native" },
            Governance = ResourceGovernance.Core("functions.native", successor.Version),
            Definition = new("Native", [original, successor])
        };
        var version = new TransformationFunctionVersion("3.0.0",
            new(kind.Name, original.Version, scope, kind.Namespace, kind.Uid, FunctionDigests.Compute(original)),
            JsonSerializer.SerializeToElement(new { implementation = new { id = "private-engine", version = "1.0.0" } }));
        var function = new TransformationFunctionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = FunctionResourceKinds.TransformationFunction,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Metadata = new() { Name = "convert" },
            Definition = new("Convert", [version])
        };
        store.Add(kind);
        store.Add(function);
        var identities = Catalog(new(kind.Uid, scope, kind.Namespace, kind.Kind, kind.Name, kind.Generation, successor.Version, "kind-etag"));
        var graph = await new FunctionSystemGraphContributor(store, identities).ReadAsync(scope, default).ToArrayAsync();
        var relations = graph.SelectMany(item => item.Relations).ToArray();

        var originalId = AssertPublication(kind, original.Version, FunctionDigests.Compute(original), ResourceOriginKind.BuiltIn);
        AssertPublication(kind, successor.Version, FunctionDigests.Compute(successor), ResourceOriginKind.BuiltIn);
        var functionId = AssertPublication(function, version.Version, FunctionDigests.Compute(version), ResourceOriginKind.User);
        Assert.AreEqual(new SystemGraphRelation(functionId, originalId, "exact-dependency", "versions.functionKind", "recorded-pin")
        { SelectedPublication = original.Version }, relations.Single(edge => edge.Kind == "exact-dependency"));
        Assert.DoesNotContain("private-engine", JsonSerializer.Serialize(graph), StringComparison.Ordinal);

        string AssertPublication(Resource owner, string publication, string digest, ResourceOriginKind origin)
        {
            var id = SystemGraphIds.Publication(owner.Uid, publication);
            var node = graph.SelectMany(item => item.Nodes).Single(item => item.Id == id);
            Assert.AreEqual(new SystemGraphIdentity(owner.Uid, scope, owner.Namespace, owner.Kind, owner.Name), node.Identity);
            Assert.AreEqual(new SystemGraphEvidence(Publication: publication, Hash: digest, OriginKind: origin.ToString()), node.Evidence);
            Assert.AreEqual(new SystemGraphRelation(SystemGraphIds.Definition(owner.Uid), id, "publication"),
                relations.Single(edge => edge.Kind == "publication" && edge.Target == id));
            return id;
        }
    }

    [TestMethod]
    public async Task TriggerKeepsTheRecordedFlowPublicationAndDoesNotInferMissingPins()
    {
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var now = DateTimeOffset.UnixEpoch;
        var function = new FunctionReference("convert", "3.0.0", ResourceScopeRef.Instance, ResourceNamespace.Default, Guid.NewGuid());
        var graph = new FlowGraphDefinition
        {
            EntryStep = "convert",
            Steps = [new TransformFlowStepDefinition { Name = "convert", Mode = "Content", Function = function }]
        };
        var latestGraph = graph with
        {
            Steps = [new TransformFlowStepDefinition { Name = "convert", Mode = "Content", Function = function with { Version = "4.0.0" } }]
        };
        var flow = new FlowResource(scope, new("daily"), "daily", null, "2.0.0", true, "2.0.0",
            new DirectFlowDefinition(new(FlowTargetKind.Agent, "unused")), new Dictionary<string, string>(), now, now, Graph: latestGraph);
        var pinned = new FlowVersion(scope, flow.Id, "1.0.0", null, flow.Definition, flow.Metadata,
            now, graph, FlowDefinitionHash.Compute(graph))
        { ResourceUid = flow.Uid };
        var current = pinned with
        {
            Version = flow.Version,
            PublishedAt = now.AddDays(1),
            Graph = latestGraph,
            DefinitionHash = FlowDefinitionHash.Compute(latestGraph)
        };
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        repository.Setup(port => port.ListExactAsync(scope, 0, It.IsAny<int>(), default))
            .ReturnsAsync(new FlowPage([new(flow, "flow-etag", now)], false));
        repository.Setup(port => port.ListVersionsPageExactAsync(scope, flow.Id, 0, It.IsAny<int>(), default))
            .ReturnsAsync(new FlowVersionPage([new(current, "current-etag", current.PublishedAt), new(pinned, "pinned-etag", now)], false));
        var publications = await new FlowSystemGraphContributor(repository.Object).ReadAsync(scope, default).ToArrayAsync();
        var id = SystemGraphIds.Publication(flow.Uid, pinned.Version);
        var publication = publications.Single(item => item.BindingOwnerNodeId == id);
        Assert.AreEqual(new SystemGraphEvidence(ETag: "pinned-etag", Publication: pinned.Version,
            Hash: pinned.DefinitionHash, OriginKind: nameof(ResourceOriginKind.User))
        { PublishedAt = now },
            publication.Nodes.Single(node => node.Id == id).Evidence);
        Assert.AreEqual(new SystemGraphRelation(id, SystemGraphIds.Publication(function.Uid!.Value, function.Version),
            "exact-dependency", "graph.steps[convert].function", "recorded-pin"),
            publication.Relations.Single(edge => edge.Kind == "exact-dependency"));

        var store = new MemoryResourceStore(new CurrentRequestContext());
        var target = new TriggerFlowTarget
        {
            Name = flow.Id.Value,
            ScopeRef = scope,
            Namespace = flow.Id.Namespace,
            Uid = flow.Uid,
            Version = pinned.Version,
            DefinitionHash = pinned.DefinitionHash
        };
        var trigger = new TriggerResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = TriggerResourceKinds.Trigger,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 3,
            Metadata = new() { Name = "schedule" },
            Definition = new()
            {
                DisplayName = "Schedule",
                Target = new() { Flow = target },
                Source = new() { Schedule = new() { Type = TriggerScheduleType.Once, At = now.AddDays(2) } },
                Input = JsonSerializer.SerializeToElement(new { value = "private-input" })
            }
        };
        var identities = Catalog(new(flow.Uid, scope, flow.Id.Namespace, FlowResourceKinds.Flow, flow.Id.Value, 2, current.Version, "flow-etag"));
        var contributor = new TriggerSystemGraphContributor(store, identities);
        var contribution = await ReadAsync(target);
        var source = SystemGraphIds.Definition(trigger.Uid);
        Assert.AreEqual(trigger.Generation, contribution.Nodes.Single(node => node.Id == source).Evidence!.Generation);
        Assert.AreEqual(new SystemGraphRelation(source, id, "exact-dependency", "definition.target.flow", "recorded-pin")
        { SelectedPublication = pinned.Version }, contribution.Relations.Single());
        Assert.DoesNotContain("private-input", JsonSerializer.Serialize(contribution), StringComparison.Ordinal);
        Assert.IsEmpty((await ReadAsync(target with { Uid = null })).Relations);
        Assert.IsEmpty((await ReadAsync(target with { Version = null })).Relations);

        async Task<SystemGraphContribution> ReadAsync(TriggerFlowTarget reference)
        {
            store.Add(trigger with { Definition = trigger.Definition with { Target = new() { Flow = reference } } });
            return (await contributor.ReadAsync(scope, default).ToArrayAsync()).Single();
        }
    }

    private static IResourceIdentityCatalog Catalog(ResourceIdentitySnapshot current)
    {
        var catalog = new Mock<IResourceIdentityCatalog>(MockBehavior.Strict);
        catalog.Setup(port => port.GetIdentityByUidAsync(current.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(current);
        return catalog.Object;
    }
}
