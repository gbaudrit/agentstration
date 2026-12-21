using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ProjectionSequenceFailuresFollowTheBindingPolicy(bool afterAggregation, bool required)
    {
        const string failureCode = "fixture_sequence_failed";
        const string sequenceName = "input-sequence";
        const string compositionName = "projection-composition";
        var fixture = new Fixture(artifacts: 2);
        using var requestScope = fixture.Push();
        var original = fixture.Snapshot;
        var owner = fixture.Source.ScopeRef!.Value;
        var firstArtifact = original.Artifacts[0];
        var first = Input("first", firstArtifact.ArtifactId, owner);
        var second = Input("second", original.Artifacts[1].ArtifactId, owner);
        var firstBinding = new KnowledgeDataSourceBinding { Name = first.BindingName, DataSource = new(first.DataSourceName, owner) };
        var secondBinding = new KnowledgeDataSourceBinding { Name = second.BindingName, DataSource = new(second.DataSourceName, owner), Required = required };
        var firstDependency = Dependency(first);
        var secondDependency = Dependency(second);
        var inputSchema = JsonSerializer.SerializeToElement(new { type = "object" });
        var outputSchema = KnowledgeBuiltinSchemas.ArtifactManifestOutput;
        var projectionFlow = new ResolvedKnowledgeFlowBinding("knowledge-projection-builtin", ResourceNamespace.Default,
            "1.0.0", false, inputSchema, outputSchema, KnowledgeFlowContracts.Projection)
        { ScopeRef = owner };
        var source = fixture.Source with
        {
            Definition = fixture.Source.Definition with
            {
                DataSources = [firstBinding, secondBinding],
                ProjectionFlow = new() { Name = projectionFlow.Name, ScopeRef = owner }
            },
            Composition = new()
            {
                DataSources = [firstDependency, secondDependency],
                ProjectionFlow = projectionFlow,
                DependencyHash = "pinned",
                InputCompositions = afterAggregation ? new Dictionary<string, ResolvedFlowComposition>()
                    : new Dictionary<string, ResolvedFlowComposition>
                    {
                        [secondBinding.Name] = Plan(sequenceName, "transformations", "manifest-failure", owner, inputSchema, outputSchema)
                    },
                ProjectionComposition = afterAggregation ? Plan(compositionName, "postAggregate", "manifest-failure", owner, inputSchema, outputSchema) : null
            }
        };
        fixture.Store.Add(source);

        var inputs = new Mock<IKnowledgeProjectionInputResolver>(MockBehavior.Loose);
        inputs.Setup(r => r.ResolveForProjectionAsync(owner, source.Namespace, firstBinding, firstDependency,
            null, It.Is<string>(id => id.EndsWith(":first", StringComparison.Ordinal)), It.IsAny<string>(), null, default)).ReturnsAsync(first);
        inputs.Setup(r => r.ResolveForProjectionAsync(owner, source.Namespace, secondBinding, secondDependency,
            null, It.Is<string>(id => id.EndsWith(":second", StringComparison.Ordinal)), It.IsAny<string>(), null, default)).ReturnsAsync(second);
        inputs.Setup(r => r.ReleaseAsync(first, default)).Returns(Task.CompletedTask);
        inputs.Setup(r => r.ReleaseAsync(second, default)).Returns(Task.CompletedTask);
        var flows = new Mock<IKnowledgeFlowResolver>(MockBehavior.Loose);
        flows.Setup(r => r.ValidatePinnedAsync(projectionFlow, default)).Returns(Task.CompletedTask);
        if (!afterAggregation)
            flows.Setup(r => r.ValidatePinnedAsync(It.Is<ResolvedKnowledgeFlowBinding>(flow =>
                flow.Name == sequenceName && flow.ScopeRef == owner && flow.Version == "1.0.0" && flow.Contract == "artifact.sequence/v1"), default))
                .Returns(Task.CompletedTask);

        var gateway = new Mock<IKnowledgeProjectionFlowGateway>(MockBehavior.Strict);
        gateway.SetupGet(r => r.CoordinatesSnapshot).Returns(false);
        var failedFlow = afterAggregation ? compositionName : sequenceName;
        var failurePoint = afterAggregation ? "postAggregate" : "transformations";
        gateway.Setup(r => r.ExecuteAsync(It.Is<KnowledgeProjectionFlowRunRequest>(request =>
                request.Flow.Name == failedFlow && request.Flow.ScopeRef == owner
                && request.WorkspaceId == fixture.Caller.WorkspaceId
                && request.Compositions.ContainsKey(failurePoint)), default))
            .ReturnsAsync((KnowledgeProjectionFlowRunRequest request, CancellationToken _) =>
                new KnowledgeProjectionFlowRunResult(request.RunId, KnowledgeProjectionState.Failed, null,
                    failureCode, "The child sequence failed.", fixture.Clock.GetUtcNow()));
        var artifacts = new Mock<IKnowledgeSnapshotArtifactResolver>(MockBehavior.Loose);
        KnowledgeProjectionFlowRunRequest? aggregateRequest = null;
        if (!required)
        {
            gateway.Setup(r => r.ExecuteAsync(It.Is<KnowledgeProjectionFlowRunRequest>(request =>
                    request.Flow == projectionFlow && request.WorkspaceId == fixture.Caller.WorkspaceId), default))
                .Callback<KnowledgeProjectionFlowRunRequest, CancellationToken>((request, _) => aggregateRequest = request)
                .ReturnsAsync((KnowledgeProjectionFlowRunRequest request, CancellationToken _) =>
                    new KnowledgeProjectionFlowRunResult(request.RunId, KnowledgeProjectionState.Succeeded,
                        JsonSerializer.SerializeToElement(new
                        {
                            artifacts = new[] { new { artifactId = firstArtifact.ArtifactId, kind = "durable", disposition = "publishable" } }
                        }), null, null, fixture.Clock.GetUtcNow()));
            artifacts.Setup(r => r.ResolveAsync(fixture.Caller.WorkspaceId,
                    It.Is<IReadOnlyList<string>>(ids => ids.Count == 1 && ids[0] == firstArtifact.ArtifactId), default))
                .ReturnsAsync([new(firstArtifact.ArtifactId, firstArtifact.ProducerFlowRunId, firstArtifact.ProducerFlowStepId!,
                    firstArtifact.StorageFlowRunId, firstArtifact.MediaType, firstArtifact.Length, firstArtifact.Sha256, firstArtifact.Provenance)
                    { Content = firstArtifact.Content }]);
        }

        var scopeWrites = new Mock<IResourceScopeOperations>(MockBehavior.Loose);
        scopeWrites.Setup(r => r.WriteAsync(It.Is<KnowledgeProjectionResource>(projection => projection.KnowledgeSourceUid == source.Uid),
            owner, AuthorizationPermissions.RunsExecute, It.IsAny<Func<CancellationToken, Task<StoredResource<KnowledgeProjectionResource>>>>(), default))
            .Returns((Resource _, ResourceScopeRef _, string _, Func<CancellationToken, Task<StoredResource<KnowledgeProjectionResource>>> write,
                CancellationToken token) => write(token));
        var projections = new KnowledgeProjectionService(fixture.Store, scopeWrites.Object, fixture.Context, fixture.Context,
            fixture.Authorization, fixture.Sources, flows.Object, inputs.Object, gateway.Object, null!, artifacts.Object,
            new Audit(), fixture.Clock, null!);

        if (required)
        {
            var error = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
                projections.StartAsync(fixture.Id, new() { IdempotencyKey = "failed-sequence" }, default));

            Assert.AreEqual(failureCode, error.Code);
            var failed = (await projections.ListAsync(fixture.Id, default)).Single();
            Assert.AreEqual(KnowledgeProjectionState.Failed, failed.State);
            Assert.AreEqual(failureCode, failed.ErrorCode);
            Assert.AreEqual(afterAggregation ? KnowledgeProjectionStage.Projection : KnowledgeProjectionStage.Transformation, failed.FailureStage);
            Assert.IsNull(failed.SnapshotName);
            Assert.HasCount(1, await fixture.Snapshots.ListAsync(fixture.Id, default));
            Assert.AreEqual(original.Name, (await fixture.Snapshots.GetActiveAsync(fixture.Id, default))!.Snapshot.Name);
            artifacts.Verify(r => r.ResolveAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        }
        else
        {
            var result = (await projections.StartAsync(fixture.Id, new() { IdempotencyKey = "optional-sequence" }, default)).Value;

            Assert.AreEqual(KnowledgeProjectionState.Succeeded, result.State);
            Assert.AreEqual("first", result.Inputs.Single().BindingName);
            var issue = result.InputIssues.Single();
            Assert.AreEqual("second", issue.BindingName);
            Assert.AreEqual(failureCode, issue.Code);
            Assert.IsNotNull(aggregateRequest);
            Assert.HasCount(1, aggregateRequest.Input.GetProperty("inputs").EnumerateArray().ToArray());
            Assert.AreEqual(firstArtifact.ArtifactId, aggregateRequest.Input.GetProperty("artifacts")[0].GetProperty("artifactId").GetString());
            var active = (await fixture.Snapshots.GetActiveAsync(fixture.Id, default))!.Snapshot;
            Assert.AreNotEqual(original.Name, active.Name);
            Assert.AreEqual(result.SnapshotName, active.Name);
            Assert.AreEqual(firstArtifact.ArtifactId, active.Artifacts.Single().ArtifactId);
        }
        var historical = (await fixture.Snapshots.GetAsync(new(original.Name), default)).Snapshot;
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(original), JsonSerializer.SerializeToElement(historical)));
    }

    private static KnowledgeProjectionInputEvidence Input(string binding, string artifact, ResourceScopeRef owner) =>
        ContributionInput(binding, Guid.NewGuid()) with
        {
            DataSourceScopeRef = owner,
            DataSourceName = binding + "-source",
            AcquiredArtifacts = [new() { ArtifactId = artifact, Kind = KnowledgeArtifactKind.Durable, Disposition = KnowledgeArtifactDisposition.Publishable }]
        };

    private static ResolvedKnowledgeDataSourceBinding Dependency(KnowledgeProjectionInputEvidence input) => new()
    {
        BindingName = input.BindingName,
        DataSourceScopeRef = input.DataSourceScopeRef,
        DataSourceNamespace = input.DataSourceNamespace,
        DataSourceName = input.DataSourceName,
        DataSourceUid = input.DataSourceUid,
        DataSourceGeneration = input.DataSourceGeneration
    };

    private static ResolvedFlowComposition Plan(string name, string point, string child, ResourceScopeRef owner, JsonElement input, JsonElement output) =>
        new(new(name, FlowCallVersionStrategy.Exact, "1.0.0", ResourceNamespace.Default, owner), input, output,
            new("template", "executable", new Dictionary<string, IReadOnlyList<FlowCompositionCall>>
            {
                [point] = [new() { Flow = new(child, FlowCallVersionStrategy.Exact, "1.0.0", ResourceNamespace.Default, owner) }]
            }));
}
