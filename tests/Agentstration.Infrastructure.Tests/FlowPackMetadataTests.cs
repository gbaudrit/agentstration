using System.Text.Json;
using Agentstration.Application.Work;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity;
using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Moq;
using static Agentstration.TestFixtures.PackArchiveFixtures;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class FlowPackMetadataTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"));
    private static readonly PackIdentity Pack = new("agentstration", "test-pack");
    private static readonly FlowId Id = new("sample-flow", Pack.Namespace);

    [TestMethod]
    public async Task BindingDiscoveryAndSubstitutionIgnoreFlowStringMapsButResolveTheGraph()
    {
        const string path = "resources/flow.yaml";
        await using var zip = CreateZip(new Dictionary<string, string>
        {
            ["pack.yaml"] = Manifest(path),
            [path] = """
                apiVersion: agentstration.io/v1
                kind: Flow
                metadata:
                  name: sample-flow
                  tags: { binding: literal }
                  annotations: { binding: local }
                definition:
                  metadata: { binding: text }
                  graph:
                    steps:
                      - modelProfileOverride: { binding: local }
                """
        });
        var archive = await new ZipPackArchiveReader().ReadAsync(zip, "test.zip", default);
        var handler = new Mock<IPackResourceHandler>();
        handler.SetupGet(value => value.Kind).Returns(FlowResourceKinds.Flow);
        PackResourceDocument? resolved = null;
        handler.Setup(value => value.ValidateAsync(It.IsAny<PackResourceDocument>(), It.IsAny<PackResourcePlan>(), default))
            .Callback((PackResourceDocument document, PackResourcePlan _, CancellationToken _) => resolved = document)
            .Returns(Task.CompletedTask);
        var packs = new PackManagementService(Mock.Of<IResourceStore>(), [handler.Object], TimeProvider.System);

        var missing = await Assert.ThrowsExactlyAsync<PackValidationException>(() => packs.PreviewAsync(archive, default));
        Assert.AreEqual("pack_binding_reference_unknown", missing.Code);
        var local = new PackBindingRequirement { Name = "local", TargetKind = PackBindingTargetKind.ModelProfile };
        PackArchive WithBindings(params PackBindingRequirement[] bindings) => archive with
        {
            Manifest = archive.Manifest with { Definition = archive.Manifest.Definition with { Bindings = bindings } }
        };
        var unused = await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            packs.PreviewAsync(WithBindings(local, local with { Name = "literal" }), default));
        Assert.AreEqual("pack_binding_unused", unused.Code);

        var preview = await packs.PreviewAsync(WithBindings(local), default);
        Assert.IsTrue(preview.RequiresConfiguration);
        Assert.AreEqual(path, preview.Bindings.Single().UsedBy.Single().Path);
        Assert.IsNotNull(resolved);
        var metadata = resolved.Manifest.GetProperty("metadata");
        Assert.AreEqual("literal", metadata.GetProperty("tags").GetProperty("binding").GetString());
        Assert.AreEqual("local", metadata.GetProperty("annotations").GetProperty("binding").GetString());
        var definition = resolved.Manifest.GetProperty("definition");
        Assert.AreEqual("text", definition.GetProperty("metadata").GetProperty("binding").GetString());
        var selector = definition.GetProperty("graph").GetProperty("steps")[0].GetProperty("modelProfileOverride");
        Assert.AreEqual("binding-local", selector.GetProperty("name").GetString());
    }

    [TestMethod]
    public async Task PackExportUsesCurrentOwnerMapsAndExactPublicationConfiguration()
    {
        var workspace = new WorkspaceId(Scope.TargetId!.Value);
        var context = new Mock<IWorkplaceContext>();
        context.SetupGet(value => value.WorkspaceId).Returns(workspace);
        var spec = new DirectFlowDefinition(new(FlowTargetKind.Agent, "assistant"));
        var owner = new FlowResource(Scope, Id, Id.Value, null, "2.0.0", true, "1.0.0", spec,
            new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "draft" },
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
        {
            ResourceMetadata = new()
            {
                Name = Id.Value,
                Namespace = Id.Namespace,
                Tags = new Dictionary<string, string> { ["team"] = "ops", ["systemManaged"] = "true" },
                Annotations = new Dictionary<string, string> { ["note"] = "current", [PackProvenanceAnnotations.Name] = "private" }
            }
        };
        var version = new FlowVersion(Scope, Id, "1.0.0", null, spec,
            new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "published", [PackProvenanceAnnotations.Name] = "private" },
            DateTimeOffset.UnixEpoch, DefinitionHash: FlowDefinitionHash.Compute(spec))
        { ResourceUid = owner.Uid };
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        repository.Setup(repo => repo.GetAsync(workspace, Id, default))
            .ReturnsAsync(new StoredFlow(owner, "config", DateTimeOffset.UnixEpoch));
        repository.Setup(repo => repo.GetVersionExactAsync(Scope, Id, version.Version, default))
            .ReturnsAsync(new StoredFlowVersion(version, "published", DateTimeOffset.UnixEpoch));
        var requestContext = new CurrentRequestContext();
        using var request = requestContext.Push(new(Guid.NewGuid(), Guid.NewGuid(), workspace.Value));
        var catalog = new WorkspacePackResourceCatalog(null!, new FlowService(repository.Object, TimeProvider.System, [], null!),
            null!, context.Object, requestContext);
        var key = new PackCompositionResourceKey(FlowResourceKinds.Flow, Id.Value, Id.Namespace)
        {
            PublishedFlowVersion = version.Version,
            PublishedFlowHash = version.DefinitionHash
        };
        Task<JsonElement> Export() => catalog.ExportAsync(key, new Dictionary<PackCompositionResourceKey, string>(), [], default);

        var manifest = await Export();
        var metadata = manifest.GetProperty("metadata");
        Assert.AreEqual(ResourceNamespace.DefaultValue, metadata.GetProperty("namespace").GetString());
        Assert.AreEqual("ops", metadata.GetProperty("tags").GetProperty("team").GetString());
        Assert.AreEqual("current", metadata.GetProperty("annotations").GetProperty("note").GetString());
        Assert.IsFalse(metadata.GetProperty("tags").TryGetProperty("systemManaged", out _));
        Assert.DoesNotContain("private", manifest.GetRawText());
        var definition = manifest.GetProperty("definition");
        Assert.AreEqual("1.0.0", definition.GetProperty("version").GetString());
        Assert.AreEqual("published", definition.GetProperty("metadata").GetProperty(FlowMetadataKeys.Contract).GetString());

        repository.Setup(repo => repo.GetVersionExactAsync(Scope, Id, version.Version, default))
            .ReturnsAsync(new StoredFlowVersion(version with { ResourceUid = Guid.NewGuid() }, "other", DateTimeOffset.UnixEpoch));
        var mismatch = await Assert.ThrowsExactlyAsync<PackValidationException>(Export);
        Assert.AreEqual("pack_composition_flow_unavailable", mismatch.Code);
    }
}
