using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [TestCategory("Component")]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PreviewReusesConsumedSamplesAndAppliesRequiredPolicies(bool includeRightSample)
    {
        var fixture = new Fixture(owner: "instance");
        using var requestScope = fixture.Push();
        var owner = ResourceScopeRef.Instance;
        var ns = new ResourceNamespace("preview");
        var left = ConsumedSample(fixture, "preview-left", "leftValue", "left");
        var right = ConsumedSample(fixture, "preview-right", "rightValue", "right");
        var target = new KnowledgeFlowTarget { Name = "knowledge-projection-builtin", ScopeRef = owner };
        var definition = new KnowledgeSourceProperties
        {
            DisplayName = "Preview only",
            ProjectionFlow = target,
            DataSources =
            [
                new() { Name = "namedLeft", DataSource = new("left", owner) },
                new() { Name = "namedRight", DataSource = new("right", owner) },
                new() { Name = "optional", DataSource = new("right", owner), Required = false }
            ]
        };
        var requested = new Dictionary<string, string>(StringComparer.Ordinal) { ["namedLeft"] = left.Id };
        var samples = new Mock<ISourceAuthoringSamples>(MockBehavior.Loose);
        samples.Setup(s => s.GetAsync(left.Id, default)).ReturnsAsync(left);
        if (includeRightSample)
        {
            requested.Add("namedRight", right.Id);
            samples.Setup(s => s.GetAsync(right.Id, default)).ReturnsAsync(right);
            samples.Setup(s => s.CapturePreparedAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<JsonElement>(),
                    It.IsAny<string>(), It.IsAny<JsonElement>(), default, null))
                .ReturnsAsync((IReadOnlyDictionary<string, string> inputSamples, JsonElement value, string _,
                        JsonElement evidence, CancellationToken _, SchemaBindingSnapshot? _) =>
                    left with { Id = "composite", InputSamples = inputSamples, Value = value, ContextEvidence = evidence });
        }
        var flows = new Mock<IKnowledgeFlowResolver>(MockBehavior.Loose);
        flows.Setup(r => r.ResolveAsync(owner, ns, target, default))
            .ReturnsAsync(new ResolvedKnowledgeFlowBinding(target.Name, ResourceNamespace.Default,
                "1.0.0", false, null, KnowledgeBuiltinSchemas.ArtifactManifestOutput, KnowledgeFlowContracts.Projection)
            { ScopeRef = owner });
        var sequences = new SourceSequenceService(null!, null!, null!);
        var preview = new KnowledgePreviewService(samples.Object, sequences, flows.Object, fixture.Context, fixture.Authorization);
        var request = new PrepareKnowledgePreviewRequest(ns, definition, requested);

        if (!includeRightSample)
        {
            var error = await Assert.ThrowsExactlyAsync<KnowledgeSourceValidationException>(() => preview.PrepareAsync(request, default));

            Assert.AreEqual("knowledge_preview_required_input_unavailable", error.Code);
            samples.Verify(s => s.CapturePreparedAsync(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<JsonElement>(),
                It.IsAny<string>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>(), It.IsAny<SchemaBindingSnapshot?>()), Times.Never());
            return;
        }

        var prepared = await preview.PrepareAsync(request, default);

        Assert.IsNotNull(prepared.Sample.InputSamples);
        Assert.HasCount(2, prepared.Sample.InputSamples);
        Assert.AreEqual(left.Id, prepared.Sample.InputSamples["namedLeft"]);
        Assert.AreEqual(right.Id, prepared.Sample.InputSamples["namedRight"]);
        var manifest = prepared.Sample.Value!.Value.GetProperty("artifacts");
        Assert.AreEqual(2, manifest.GetArrayLength());
        Assert.IsTrue(JsonElement.DeepEquals(left.Value!.Value.GetProperty("artifacts")[0], manifest[0]));
        Assert.IsTrue(JsonElement.DeepEquals(right.Value!.Value.GetProperty("artifacts")[0], manifest[1]));
        var issue = prepared.Issues.Single();
        Assert.AreEqual("optional", issue.BindingName);
        Assert.AreEqual("knowledge_preview_input_missing", issue.Code);
        Assert.IsFalse(issue.Required);
        samples.Verify(s => s.GetAsync(left.Id, default), Times.Once());
        samples.Verify(s => s.GetAsync(right.Id, default), Times.Once());
    }

    private static SourceSample ConsumedSample(Fixture fixture, string id, string field, string source)
    {
        var ns = new ResourceNamespace("preview");
        var owner = ResourceScopeRef.Instance;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { new Dictionary<string, string> { [field] = id } });
        var value = JsonSerializer.SerializeToElement(new
        {
            artifacts = new[] { new { artifactId = id, contentBase64 = Convert.ToBase64String(bytes) } }
        });
        return new(id, fixture.Caller.PrincipalId, fixture.Caller.TenantId, fixture.Caller.WorkspaceId,
            owner, null!, SourceSampleState.Ready, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1), value)
        {
            IsRawOperationResponse = false,
            ConsumedInput = new(new(source, owner, ns), Guid.NewGuid(), 1, "acquired-" + source, Guid.NewGuid(), ns, "acquisition-digest")
        };
    }
}
