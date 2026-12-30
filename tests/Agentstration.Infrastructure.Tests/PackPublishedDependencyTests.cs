using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Application.Work;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class PackPublishedDependencyTests
{
    [TestMethod]
    [DataRow("agent")]
    [DataRow("agent-suffixed")]
    [DataRow("selection-order")]
    [DataRow("version-conflict")]
    [DataRow("portable-selection")]
    [DataRow("portable-conflict")]
    [DataRow("portable-stale-publication")]
    [DataRow("portable-administrative-scope")]
    public async Task PackReviewsPublishedDependenciesBeforeExport(string scenario)
    {
        const bool useActive = true;
        var context = new CurrentRequestContext();
        var workspace = Guid.NewGuid();
        using var request = context.Push(new(Guid.NewGuid(), Guid.NewGuid(), workspace));
        var owner = ResourceScopeRef.Workspace(workspace);
        var sources = new MemoryResourceStore(context);
        var docs = new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = owner,
            Kind = DataSourceResourceKinds.DataSource,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Metadata = new() { Name = "docs" }
        };
        sources.Add(docs);
        var metadata = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = KnowledgeFlowContracts.Projection };
        var spec = new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input)], []);
        var childGraph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new OutputFlowStepDefinition { Name = "success", OutputMapping = JsonSerializer.SerializeToElement(new { flowRunArtifactId = "fixture-durable" }) }
            ],
            Transitions = [new("input-output", "input", "completed", "success")]
        };
        var child = new FlowVersion(owner, new("child"), "1.0.0", "Published child", spec,
            new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, childGraph, FlowDefinitionHash.Compute(childGraph));
        var childDraft = new FlowResource(owner, child.FlowId, "child", "Published child", child.Version, true,
            child.Version, spec, child.Metadata, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, Graph: childGraph);
        var agentId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var agentDependency = scenario is "agent" or "agent-suffixed";
        var revisionHash = "generation-one";
        const string historicalInstructions = "Instructions from the published generation.";
        if (agentDependency)
        {
            var analyst = new AgentResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = owner,
                Kind = AgentResourceKinds.Agent,
                Uid = agentId,
                Generation = 2,
                Metadata = new() { Name = "analyst" },
                Definition = new()
                {
                    DisplayName = "Analyst",
                    Instructions = "New instructions for generation two.",
                    ModelProfile = new("test-model"),
                    RuntimeProfile = new("test-runtime")
                }
            };
            sources.Add(analyst);
            if (scenario == "agent-suffixed")
            {
                var historical = new AgentDefinitionCompiler().Compile(analyst with
                {
                    Generation = 1,
                    Definition = analyst.Definition with { Instructions = historicalInstructions }
                }, new() { Environment = "test", HostingMode = AgentHostingMode.InProcess, RuntimeProfileName = "test-runtime" });
                revisionHash = historical.DefinitionHash;
                sources.Add(new AgentRevision
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = AgentResourceKinds.AgentRevision,
                    ScopeRef = owner,
                    Uid = revisionId,
                    Generation = 1,
                    Metadata = new() { Name = AgentRevision.NameFor(analyst.Name, 1, analyst.Uid) },
                    AgentUid = analyst.Uid,
                    AgentName = analyst.Name,
                    AgentVersion = 1,
                    Definition = historical,
                    DefinitionHash = revisionHash,
                    CreatedAt = DateTimeOffset.UnixEpoch,
                    ProvisioningState = ProvisioningState.Succeeded
                });
            }
            sources.Add(new ModelProfileResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = owner,
                Kind = ModelResourceKinds.ModelProfile,
                Uid = Guid.NewGuid(),
                Generation = 1,
                Metadata = new() { Name = "test-model" },
                Definition = new() { DisplayName = "Test model", Model = new() { Name = "synthetic" }, Provider = new("local") }
            });
            sources.Add(new RuntimeProfileResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = owner,
                Kind = RuntimeProfileResourceKinds.RuntimeProfile,
                Uid = Guid.NewGuid(),
                Generation = 1,
                Metadata = new() { Name = "test-runtime" },
                Definition = new() { DisplayName = "Test runtime", RuntimeType = "maf" }
            });
        }
        var output = new OutputFlowStepDefinition
        {
            Name = "output",
            OutputMapping = JsonSerializer.SerializeToElement(new { artifacts = Array.Empty<string>() })
        };
        FlowStepDefinition middle = agentDependency
            ? new AgentFlowStepDefinition
            {
                Name = "analyze",
                Agent = new("analyst", Version: 1, Namespace: ResourceNamespace.Default,
                ScopeRef: owner, ResourceUid: agentId, RevisionUid: revisionId, DefinitionHash: revisionHash)
            }
            : new FlowCallStepDefinition { Name = "analyze", Flow = new("child", FlowCallVersionStrategy.Exact, child.Version, ScopeRef: owner) };
        static JsonElement Schema(params string[] fields) => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = fields.ToDictionary(field => field, _ => new { }),
            required = fields
        });
        var parentGraph = new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = Schema("knowledgeSourceId", "knowledgeSourceUid", "knowledgeSourceGeneration", "inputs", "artifacts",
                "parameters", "caller", "correlationId", "projectionId"),
            OutputSchema = Schema("artifacts"),
            Steps = [new InputFlowStepDefinition { Name = "input" }, middle, output],
            Transitions = agentDependency
                    ? [new("input-analyze", "input", "completed", "analyze"), new("analyze-output", "analyze", "success", "output"),
                        new("analyze-error", "analyze", "error", "output")]
                    : [new("input-analyze", "input", "completed", "analyze"), new("analyze-output", "analyze", "success", "output")]
        };
        var validator = new FlowGraphValidator(Mock.Of<IFlowResourceReferenceResolver>());
        foreach (var inspected in new[] { parentGraph, childGraph })
        {
            var validation = await validator.ValidateAsync(inspected, new(ResolveResources: false), default);
            Assert.IsTrue(validation.IsValid, string.Join(", ", validation.Issues.Select(issue => issue.Code)));
        }
        var published = new FlowVersion(owner, new("format"), "1.0.0", "Published projection",
            spec, metadata, DateTimeOffset.UnixEpoch, parentGraph, FlowDefinitionHash.Compute(parentGraph));
        await new Agentstration.Infrastructure.Flows.KnowledgeFlowActivationGuard()
            .ValidateActivationAsync(new WorkspaceId(workspace), published, default);
        var draft = new FlowResource(owner, published.FlowId, "format", "Published projection", published.Version, true,
            published.Version, spec, metadata, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, Graph: parentGraph);
        var key = new PackCompositionResourceKey(ProjectionKinds.Projection, "all");
        sources.Add(new ProjectionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = owner,
            Kind = key.Kind,
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = key.Name },
            Generation = 1,
            Digest = "digest",
            Definition = new ProjectionDefinition
            {
                DisplayName = "All",
                ProjectionFlow = new() { Name = draft.Name, ScopeRef = owner, UseActiveVersion = useActive, Version = useActive ? null : published.Version },
                DataSources = [new KnowledgeDataSourceBinding { Name = "source", DataSource = new(docs.Name, owner) }]
            },
            Composition = new()
            {
                DependencyHash = "composition",
                ProjectionFlow = new(draft.Name, ResourceNamespace.Default, published.Version, useActive, parentGraph.InputSchema, parentGraph.OutputSchema,
                    KnowledgeFlowContracts.Projection, DefinitionHash: published.DefinitionHash)
                { ScopeRef = owner },
                DataSources = [new()
                {
                    BindingName = "source", DataSourceScopeRef = owner, DataSourceNamespace = ResourceNamespace.Default,
                    DataSourceName = docs.Name, DataSourceUid = docs.Uid, DataSourceGeneration = docs.Generation
                }]
            }
        });
        var repository = new Mock<IFlowRepository>();
        var user = new Mock<IWorkplaceContext>();
        user.SetupGet(ctx => ctx.WorkspaceId).Returns(new WorkspaceId(workspace));
        foreach (var flow in new[] { draft, childDraft })
            repository.Setup(repo => repo.GetAsync(new WorkspaceId(workspace), flow.Id, default))
                .ReturnsAsync(new StoredFlow(flow, "etag", DateTimeOffset.UnixEpoch));
        foreach (var flow in new[] { published, child })
            repository.Setup(repo => repo.GetVersionExactAsync(owner, flow.FlowId, flow.Version, default))
                .ReturnsAsync(new StoredFlowVersion(flow, "etag-v1", DateTimeOffset.UnixEpoch));
        var alternateKey = new PackCompositionResourceKey(FlowResourceKinds.Flow, "format-alternate");
        if (scenario is "version-conflict" or "portable-conflict")
        {
            var alternate = draft with
            {
                Id = new(alternateKey.Name),
                Graph = parentGraph with
                {
                    Steps = [parentGraph.Steps[0], new FlowCallStepDefinition
                    {
                        Name = "analyze", Flow = new(child.FlowId.Value, FlowCallVersionStrategy.Exact, "2.0.0", ScopeRef: owner)
                    }, parentGraph.Steps[2]]
                }
            };
            repository.Setup(repo => repo.GetAsync(new WorkspaceId(workspace), alternate.Id, default))
                .ReturnsAsync(new StoredFlow(alternate, "alternate", DateTimeOffset.UnixEpoch));
            repository.Setup(repo => repo.GetVersionExactAsync(owner, child.FlowId, "2.0.0", default))
                .ReturnsAsync(new StoredFlowVersion(child with { Version = "2.0.0" }, "etag-v2", DateTimeOffset.UnixEpoch));
        }
        var catalog = new WorkspacePackResourceCatalog(sources, new FlowService(repository.Object, TimeProvider.System, [], null!), null!, user.Object, context);
        var projects = new Mock<IResourceStore>();
        projects.Setup(store => store.ListAllAsync<PackProjectResource>(PackAuthoringKinds.PackProject, default)).ReturnsAsync([]);
        projects.Setup(store => store.PutAsync(It.IsAny<PackProjectResource>(), null, true, default))
            .ReturnsAsync((PackProjectResource project, string? _, bool _, CancellationToken _) => Stored(project));
        var artifacts = new Mock<IPackArtifactStore>();
        ReadOnlyMemory<byte> archived = default;
        artifacts.Setup(store => store.SaveAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<string>(), default))
            .ReturnsAsync((ReadOnlyMemory<byte> bytes, string name, CancellationToken _) =>
            {
                archived = bytes;
                return new PackArtifactReference("source", "digest", bytes.Length, name);
            });
        var reader = new ZipPackArchiveReader();
        var composer = new PackCompositionService(projects.Object, artifacts.Object, reader, catalog, TimeProvider.System);
        var parentKey = new PackCompositionResourceKey(FlowResourceKinds.Flow, draft.Name);
        var childKey = new PackCompositionResourceKey(FlowResourceKinds.Flow, childDraft.Name);
        if (scenario == "portable-administrative-scope")
        {
            using var admin = context.PushInstance(context.Current);
            var reviewed = await composer.PreviewAsync(new([parentKey, childKey]) { PortableProfile = true }, default);
            Assert.IsFalse(reviewed.CanCreate);
            Assert.AreEqual("pack_portable_workspace_required", reviewed.Issues.Single().Code);
            Assert.IsTrue(archived.IsEmpty);
            return;
        }
        if (scenario is "selection-order" or "portable-selection")
        {
            foreach (var selection in new[] { new[] { parentKey, childKey }, [childKey, parentKey] })
            {
                var reviewed = await composer.PreviewAsync(new(selection) { PortableProfile = scenario == "portable-selection" }, default);
                Assert.IsTrue(reviewed.CanCreate, string.Join(", ", reviewed.Issues.Select(issue => issue.Code)));
                var exact = reviewed.Resources.Single(value => value.Resource.Address == childKey.Address);
                Assert.IsTrue(exact.ExplicitlySelected);
                Assert.AreEqual(child.Version, exact.Resource.PublishedFlowVersion);
                Assert.AreEqual(child.DefinitionHash, exact.Resource.PublishedFlowHash);
            }
            if (scenario == "portable-selection")
            {
                await composer.CreateProjectAsync(new() { Publisher = "tests", Name = "flows", Version = "1.0.0", PortableProfile = true, Resources = [parentKey, childKey] }, default);
                await using var portableZip = new MemoryStream(archived.ToArray());
                var portableArchive = await reader.ReadAsync(portableZip, "flows.pack.zip", default);
                var profile = portableArchive.ProfileContents.Single();
                CollectionAssert.AreEqual(new[] { childKey.Name, parentKey.Name },
                    profile.Pin.Resources.Select(pin => pin.Identity.Name).ToArray());
                var call = profile.Resources[1].Manifest.GetProperty("definition").GetProperty("graph").GetProperty("steps")[1].GetProperty("flow");
                Assert.AreEqual(child.Version, call.GetProperty("version").GetString());
                Assert.IsFalse(call.TryGetProperty("scopeRef", out _));
                Assert.IsFalse(call.TryGetProperty("definitionHash", out _));
            }
            return;
        }
        if (scenario is "version-conflict" or "portable-conflict")
        {
            foreach (var selection in new[] { new[] { parentKey, alternateKey, childKey }, [childKey, alternateKey, parentKey] })
            {
                var reviewed = await composer.PreviewAsync(new(selection) { PortableProfile = scenario == "portable-conflict" }, default);
                Assert.IsFalse(reviewed.CanCreate);
                Assert.IsTrue(reviewed.Issues.Any(issue => issue.Code == "pack_composition_flow_version_conflict"));
            }
            return;
        }
        if (scenario == "portable-stale-publication")
        {
            repository.SetupSequence(repo => repo.GetVersionExactAsync(owner, child.FlowId, child.Version, default))
                .ReturnsAsync(new StoredFlowVersion(child, "etag-v1", DateTimeOffset.UnixEpoch))
                .ReturnsAsync(new StoredFlowVersion(child, "etag-v1", DateTimeOffset.UnixEpoch))
                .ReturnsAsync(new StoredFlowVersion(child with { DefinitionHash = "changed" }, "etag-v2", DateTimeOffset.UnixEpoch));
            var reviewed = await composer.PreviewAsync(new([parentKey, childKey]) { PortableProfile = true }, default);
            Assert.IsFalse(reviewed.CanCreate);
            Assert.IsTrue(reviewed.Issues.Any(issue => issue.Resource?.Address == childKey.Address));
            Assert.IsTrue(archived.IsEmpty);
            return;
        }
        var preview = await composer.PreviewAsync(new([key]), default);
        var command = new CreatePackProjectFromWorkspaceCommand
        {
            Publisher = "tests",
            Name = "projection",
            Version = "1.0.0",
            Resources = [key]
        };
        if (scenario == "agent")
        {
            Assert.IsFalse(preview.CanCreate);
            StringAssert.Contains(preview.Issues.Single(issue => issue.Resource?.Kind == AgentResourceKinds.Agent).Message,
                "The exact published revision is unavailable");
            await Assert.ThrowsExactlyAsync<PackValidationException>(() => composer.CreateProjectAsync(command, default));
            Assert.IsTrue(archived.IsEmpty);
            return;
        }

        Assert.IsTrue(preview.CanCreate, string.Join(", ", preview.Issues.Select(issue => issue.Message)));
        await composer.CreateProjectAsync(command, default);
        await using var zip = new MemoryStream(archived.ToArray());
        var archive = await reader.ReadAsync(zip, "projection.zip", default);
        var saved = archive.Resources.Single(item => item.Kind == AgentResourceKinds.Agent);
        Assert.AreEqual(historicalInstructions, saved.Manifest.GetProperty("definition").GetProperty("instructions").GetString());
    }

    private static StoredResource<T> Stored<T>(T value) where T : Resource => new(value, "revision", DateTimeOffset.UnixEpoch);
}
