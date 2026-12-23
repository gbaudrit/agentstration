using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task RetrievalFlowReplayKeepsTheCallingTriggersOccurrence()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var published = await PublishAsync(factory.Services, "origin-retrieval", "test.retrieval",
            JsonSerializer.SerializeToElement(new { answer = "document" }));
        var origin = new ExecutionOriginEvidence(new(InitiatorKind.Trigger, Guid.NewGuid()),
            new(InitiatorKind.Trigger, Guid.NewGuid()), [new(LogicalContextKind.RuntimeRun, Guid.NewGuid())]);
        var request = new KnowledgeRetrievalFlowRequest(fixture.Context.TenantId, fixture.Context.WorkspaceId,
            fixture.Context.PrincipalId, new(published.Flow.Name, ResourceNamespace.Default, published.Version, false, null, null)
            { ScopeRef = Owner }, "origin-retrieval-run", fixture.Context.PrincipalId.ToString("D"), "origin-retrieval",
            KnowledgeRetrievalInvocationOrigin.Agent, JsonSerializer.SerializeToElement(new { }),
            new(RuntimeRunId: "parent-runtime", ToolInvocationId: "lookup") { VerifiedOrigin = origin })
        { LogicalScopeRef = Owner };

        var gateway = factory.Services.GetRequiredService<IKnowledgeRetrievalFlowGateway>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var first = await gateway.ExecuteAsync(request, deadline.Token);
        var replay = await gateway.ExecuteAsync(request, deadline.Token);
        Assert.AreEqual(first.RunId, replay.RunId);
        var stored = await factory.Services.GetRequiredService<IFlowRepository>().GetRunExactAsync(
            ResourceScopeRef.Workspace(fixture.Context.WorkspaceId), replay.RunId, deadline.Token);
        Assert.IsNotNull(stored);
        Assert.AreEqual(origin.Identity, stored.Value.VerifiedOrigin?.Identity);
        Assert.AreEqual(origin.Occurrence, stored.Value.VerifiedOrigin?.Occurrence);
        CollectionAssert.Contains(stored.Value.VerifiedOrigin!.Contexts.ToArray(), origin.Contexts.Single());
    }

    [TestMethod]
    public async Task ReusableProjectionProducesDirectResultThroughThePersistedExecutionPath()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        var requestScopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        using var scope = requestScopes.PushInstance(fixture.Context);
        var source = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            Source("projection-input", fixture, JsonSerializer.SerializeToElement(new { dataset = "direct result" })), default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var acquired = await AcquireAsync(client, source.Value.Name);
        using var created = await client.PostAsJsonAsync("/api/projections", new CreateProjectionRequest("project-dataset", new()
        {
            DisplayName = "Project dataset",
            ProjectionParameters = JsonSerializer.SerializeToElement(new { region = "north", limit = 15 }),
            ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
            DataSources = [new() { Name = "input", DataSource = new(source.Value.Name, Owner) }]
        }, Owner));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var definition = (await created.Content.ReadFromJsonAsync<ProjectionResource>())!;
        Assert.AreEqual("Projection", definition.Kind);
        Assert.IsNull(definition.Definition.StructuredOutput);
        var offer = await factory.Services.GetRequiredService<KnowledgeSourceToolExposureService>()
            .ProposeAsync(new(definition.Name, ScopeRef: Owner), default);
        Assert.IsTrue(offer.Ready);
        Assert.IsFalse(offer.Tools.Any(tool => tool.Operation is KnowledgeSourceOperation.Read or KnowledgeSourceOperation.SearchRegex));
        using var response = await client.PostAsJsonAsync("/api/projections/project-dataset/runs?scopeRef=%2Finstance",
            new StartKnowledgeProjectionRequest
            {
                IdempotencyKey = "reusable-projection",
                AcquisitionIds = new Dictionary<string, string> { ["input"] = acquired.Name }
            });
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        var accepted = (await response.Content.ReadFromJsonAsync<KnowledgeProjectionResource>())!;
        Assert.AreEqual(ProjectionKinds.Run, accepted.Kind);
        Assert.AreEqual(ProjectionManagementService.Reference(definition), accepted.Projection);

        using var invalid = await UpdateAsync(definition.Definition with { Lifecycle = new() { KeepHistory = true, HistoryRetention = TimeSpan.FromDays(7) } });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, invalid.StatusCode, await invalid.Content.ReadAsStringAsync());
        using var editorial = await UpdateAsync(definition.Definition with
        {
            Description = "Edited while execution is pending",
            ProjectionParameters = JsonSerializer.SerializeToElement(new { limit = 15, region = "north" })
        });
        Assert.AreEqual(HttpStatusCode.OK, editorial.StatusCode, await editorial.Content.ReadAsStringAsync());
        var edited = (await editorial.Content.ReadFromJsonAsync<ProjectionResource>())!;
        Assert.AreEqual(accepted.Projection, ProjectionManagementService.Reference(edited));

        using (requestScopes.PushSystem())
            await factory.Services.GetRequiredService<KnowledgeProjectionService>().RecoverPendingAsync(default);
        var result = await client.GetFromJsonAsync<KnowledgeProjectionResource>(response.Headers.Location);
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, result!.State, result.ErrorMessage);
        Assert.IsNull(result.SnapshotName);
        Assert.AreEqual(acquired.Uid, result.Inputs.Single().AcquisitionUid);
        Assert.AreEqual("direct result", ReadProjectionPayload(result.Manifest!.Artifacts.Single()));

        using var shared = await client.PostAsJsonAsync("/api/projections",
            new CreateProjectionRequest("project-dataset-shared", definition.Definition with { DisplayName = "Shared input" }, Owner));
        Assert.AreEqual(HttpStatusCode.Created, shared.StatusCode, await shared.Content.ReadAsStringAsync());
        using var sharedRun = await client.PostAsJsonAsync("/api/projections/project-dataset-shared/runs?scopeRef=%2Finstance",
            new StartKnowledgeProjectionRequest { IdempotencyKey = "second-projection" });
        Assert.AreEqual(HttpStatusCode.Accepted, sharedRun.StatusCode, await sharedRun.Content.ReadAsStringAsync());
        using (requestScopes.PushSystem())
            await factory.Services.GetRequiredService<KnowledgeProjectionService>().RecoverPendingAsync(default);
        var reused = await client.GetFromJsonAsync<KnowledgeProjectionResource>(sharedRun.Headers.Location);
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, reused!.State, reused.ErrorMessage);
        Assert.AreNotEqual(result.Uid, reused.Uid);
        Assert.AreEqual(acquired.Uid, reused.Inputs.Single().AcquisitionUid);

        var inputs = factory.Services.GetRequiredService<IKnowledgeProjectionInputResolver>();
        var acquisitions = factory.Services.GetRequiredService<DataSourceAcquisitionService>();
        var primary = await inputs.ResolveAsync(Owner, definition.Namespace, definition.Definition.DataSources.Single(),
            definition.Composition!.DataSources.Single(), acquired.Name, "projection-reader-a", default);
        var sharedDefinition = (await shared.Content.ReadFromJsonAsync<ProjectionResource>())!;
        var secondary = await inputs.ResolveAsync(Owner, sharedDefinition.Namespace, sharedDefinition.Definition.DataSources.Single(),
            sharedDefinition.Composition!.DataSources.Single(), acquired.Name, "projection-reader-b", default);
        try
        {
            Assert.AreEqual(acquired.Uid, primary.AcquisitionUid);
            Assert.AreEqual(primary.AcquisitionUid, secondary.AcquisitionUid);
            await inputs.ReleaseAsync(primary, default);
            var retained = (await acquisitions.GetAsync(acquired.Namespace, acquired.Name, default)).Value;
            CollectionAssert.AreEquivalent(new[] { "projection-reader-b" }, retained.ProjectionLeases.Keys.ToArray());
            await inputs.RevalidateAsync(Owner, sharedDefinition.Namespace, sharedDefinition.Definition.DataSources.Single(),
                sharedDefinition.Composition.DataSources.Single(), secondary, default);
            Assert.AreEqual("direct result", ReadProjectionPayload(secondary.PreparedArtifacts.Single()));
        }
        finally
        {
            await inputs.ReleaseAsync(primary, default);
            await inputs.ReleaseAsync(secondary, default);
        }

        var mismatched = definition.Definition with
        {
            DataSources = [definition.Definition.DataSources.Single() with
            { AcquisitionParameters = JsonSerializer.SerializeToElement(new { filter = "different" }) }]
        };
        using var separate = await client.PostAsJsonAsync("/api/projections",
            new CreateProjectionRequest("project-dataset-different", mismatched, Owner));
        Assert.AreEqual(HttpStatusCode.Created, separate.StatusCode, await separate.Content.ReadAsStringAsync());
        using var separateRun = await client.PostAsJsonAsync("/api/projections/project-dataset-different/runs?scopeRef=%2Finstance",
            new StartKnowledgeProjectionRequest { AcquisitionIds = new Dictionary<string, string> { ["input"] = acquired.Name } });
        Assert.AreEqual(HttpStatusCode.Accepted, separateRun.StatusCode, await separateRun.Content.ReadAsStringAsync());
        using (requestScopes.PushSystem())
            await factory.Services.GetRequiredService<KnowledgeProjectionService>().RecoverPendingAsync(default);
        var refused = await client.GetFromJsonAsync<KnowledgeProjectionResource>(separateRun.Headers.Location);
        Assert.AreEqual(KnowledgeProjectionState.Failed, refused!.State);
        Assert.AreEqual("knowledge_projection_acquisition_missing", refused.ErrorCode);
        Assert.IsNull(refused.Manifest);

        await factory.Services.GetRequiredService<DataSourceManagementService>().PutAsync(source.Value.Namespace, source.Value.Name,
            Owner, source.Value.Definition with { Enabled = false }, source.ETag, default);
        using var inaccessible = await client.GetAsync(response.Headers.Location);
        Assert.AreEqual(HttpStatusCode.Forbidden, inaccessible.StatusCode);
        using var repeated = await client.PostAsJsonAsync("/api/projections/project-dataset/runs?scopeRef=%2Finstance",
            new StartKnowledgeProjectionRequest
            {
                IdempotencyKey = "reusable-projection",
                AcquisitionIds = new Dictionary<string, string> { ["input"] = acquired.Name }
            });
        Assert.AreEqual(HttpStatusCode.Forbidden, repeated.StatusCode);

        async Task<HttpResponseMessage> UpdateAsync(ProjectionDefinition body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, "/api/projections/project-dataset?scopeRef=%2Finstance")
            { Content = JsonContent.Create(body) };
            request.Headers.IfMatch.Add(created.Headers.ETag!);
            return await client.SendAsync(request);
        }
    }

    [TestMethod]
    public async Task ProjectionCannotJoinAnInFlightAcquisitionFromAnotherDataSourceGeneration()
    {
        await using var factory = Factory();
        var services = factory.Services;
        var fixture = await PrepareAsync(services, discoverOperation: false);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var sources = services.GetRequiredService<DataSourceManagementService>();
        var acquisitions = services.GetRequiredService<DataSourceAcquisitionService>();
        var resolver = services.GetRequiredService<IKnowledgeProjectionInputResolver>();
        var source = await sources.CreateAsync(Source("refresh-partition", fixture,
            JsonSerializer.SerializeToElement(new { dataset = "first generation" })), ct);
        var pending = (await acquisitions.StartAsync(source.Value.Namespace, source.Value.Name, Owner, Empty,
            null, "pending-first-generation", ct)).Value;
        Assert.IsTrue(pending.State is DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running);

        var dataset = source.Value.Definition.Dataset!;
        var changed = await sources.PutAsync(source.Value.Namespace, source.Value.Name, Owner, source.Value.Definition with
        {
            Dataset = dataset with
            {
                Acquisition = dataset.Acquisition with
                {
                    Parameters = JsonSerializer.SerializeToElement(new { dataset = "second generation" })
                }
            }
        }, source.ETag, ct);
        Assert.AreEqual(pending.DataSourceUid, changed.Value.Uid);
        Assert.AreNotEqual(pending.DataSourceGeneration, changed.Value.Generation);
        var binding = new KnowledgeDataSourceBinding
        {
            Name = "input",
            DataSource = new(changed.Value.Name, Owner, changed.Value.Namespace),
            RefreshIfNecessary = true
        };
        var dependency = await resolver.ResolveDependencyAsync(Owner, changed.Value.Namespace, binding, ct);
        var refused = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            resolver.ResolveAsync(Owner, changed.Value.Namespace, binding, dependency, null, "new-generation-reader", ct));
        Assert.AreEqual("knowledge_refresh_unavailable", refused.Code);
        var unchanged = (await acquisitions.ListAsync(changed.Value.Namespace, changed.Value.Name, Owner, ct)).Single();
        Assert.AreEqual(pending.Uid, unchanged.Uid);
        Assert.IsEmpty(unchanged.ProjectionLeases);
    }

    private static string? ReadProjectionPayload(KnowledgeProjectionArtifact item)
    {
        using var parsed = JsonDocument.Parse(Convert.FromBase64String(item.ContentBase64!));
        return parsed.RootElement[0].GetProperty("dataset").GetString();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeKnowledgeWithoutTransformationsPreservesContentBeyondTheParameterBudget(bool orchestrate)
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var payload = new string('x', 20_000);
        var source = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            Source("untransformed-input", fixture, JsonSerializer.SerializeToElement(new { dataset = payload })), default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        _ = await AcquireAsync(client, source.Value.Name);
        var knowledge = await factory.Services.GetRequiredService<ProjectionCompositionService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.Projection,
            Metadata = new() { Name = "untransformed-knowledge" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Untransformed knowledge",
                Output = new(fixture.Storage, new(Write: true)),
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                Orchestration = orchestrate ? new("knowledge-orchestration-builtin", ScopeRef: Owner) : null,
                DataSources = [new() { Name = "input", DataSource = new(source.Value.Name, Owner) }]
            }
        }, default);
        var projected = await factory.Services.GetRequiredService<KnowledgeProjectionService>().StartAsync(
            new(knowledge.Value.Name, ScopeRef: Owner), new(), default);
        var repository = factory.Services.GetRequiredService<IFlowRepository>();
        var run = (await repository.GetRunExactAsync(ResourceScopeRef.Workspace(fixture.Context.WorkspaceId),
            projected.Value.ProjectionFlowRunId, default))!.Value;
        Assert.IsTrue(run.Input.GetRawText().Length > 65_536, "The retained content is repeated in the projection evidence and input manifest.");
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, projected.Value.State, projected.Value.ErrorMessage);
        Assert.IsNotNull(projected.Value.SnapshotName);
        Assert.IsTrue(projected.Value.VerifiedOrigin is { IsValid: true });
        Assert.AreEqual(projected.Value.VerifiedOrigin!.Identity, run.VerifiedOrigin?.Identity);
        Assert.AreEqual(projected.Value.VerifiedOrigin.Occurrence, run.VerifiedOrigin?.Occurrence);
        var coordinator = (await repository.GetRunExactAsync(run.ExecutionScopeRef, projected.Value.OrchestrationFlowRunId!, default))!.Value;
        Assert.AreEqual(coordinator.VerifiedOrigin?.Occurrence, run.VerifiedOrigin?.Occurrence);
        var outputArtifact = run.Output!.Value.GetProperty("artifacts")[0];
        using var content = JsonDocument.Parse(Convert.FromBase64String(outputArtifact.GetProperty("contentBase64").GetString()!));
        Assert.AreEqual(payload, content.RootElement[0].GetProperty("dataset").GetString());
        if (orchestrate)
        {
            Assert.HasCount(0, run.Composition!.Bindings["postAggregate"]);
            var child = (await repository.ListRunsAsync(run.Scope, null, null, 0, 100, default)).Items
                .Single(candidate => candidate.Value.ParentFlowRunId == run.Id).Value;
            Assert.AreEqual("knowledge-projection-builtin", child.FlowId.Value);
            Assert.IsTrue(JsonElement.DeepEquals(run.Input, child.Input));
            Assert.IsTrue(JsonElement.DeepEquals(run.Output.Value, child.Output!.Value));
        }
    }

    [TestMethod]
    public async Task NativeDatasetAndKnowledgeExecutePinnedOrderedSequencesThroughGovernedChildren()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var service = factory.Services.GetRequiredService<FlowService>();
        var value = JsonSerializer.SerializeToElement(new { type = "object" });
        var input = JsonSerializer.SerializeToElement(new { type = "object", properties = new { value = new { type = "object" }, parameters = new { type = "object" } }, required = new[] { "value", "parameters" }, additionalProperties = false });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = input,
            OutputSchema = value,
            Steps = [new InputFlowStepDefinition { Name = "input", Schema = input }, new OutputFlowStepDefinition { Name = "output", Schema = value, OutputMapping = JsonSerializer.SerializeToElement(new { stage = "${input.parameters.ordinal}", previous = "${input.value}" }) }],
            Transitions = [new("next", "input", "completed", "output")]
        };
        await service.CreateExactAsync(Owner, new("sequence-identity", null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input), new("output", FlowNodeKind.Output)], [new("input", "output")], ["output"]), Graph: graph), ResourceNamespace.Default, default);
        await service.PublishVersionExactAsync(Owner, new("sequence-identity"), "1.0.0", true, default);
        var calls = new FlowCompositionCall[]
        {
            new() { Flow = new("sequence-identity", ScopeRef: Owner), Parameters = JsonSerializer.SerializeToElement(new { ordinal = 1, literal = "${input.mustRemainLiteral}" }) },
            new() { Flow = new("sequence-identity", ScopeRef: Owner), Parameters = JsonSerializer.SerializeToElement(new { ordinal = 2 }) }
        };
        var definition = Source("composed-native", fixture, JsonSerializer.SerializeToElement(new { dataset = "composed-content" }));
        var source = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(definition with
        { Definition = definition.Definition with { Dataset = definition.Definition.Dataset! with { Transformations = calls } } }, default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var acquisition = await AcquireAsync(client, source.Value.Name);
        Assert.IsNotNull(acquisition.Content);
        var acquiredContent = await factory.Services.GetRequiredService<DataSourceDatasetAcquisitionService>().ReadAsync(acquisition, 0, 65536, default);
        using var acquiredJson = JsonDocument.Parse(Convert.FromBase64String(acquiredContent.ContentBase64));
        Assert.AreEqual(2, acquiredJson.RootElement[0].GetProperty("stage").GetInt32());
        Assert.AreEqual(1, acquiredJson.RootElement[0].GetProperty("previous").GetProperty("stage").GetInt32());
        Assert.IsNotNull(acquisition.Dataset!.Composition?.Receipt);
        Assert.HasCount(2, acquisition.Dataset.Composition.Receipt.Bindings["transformations"]);
        var repository = factory.Services.GetRequiredService<IFlowRepository>();
        var acquiredRun = await repository.GetRunExactAsync(ResourceScopeRef.Workspace(fixture.Context.WorkspaceId), acquisition.FlowRunId, default);
        Assert.AreEqual("data-source-orchestration-builtin", acquiredRun!.Value.FlowId.Value);
        Assert.IsNotNull(acquiredRun.Value.Composition);
        var acquisitionChildren = (await repository.ListRunsAsync(acquiredRun.Value.Scope, null, null, 0, 100, default)).Items
            .Where(run => run.Value.RootFlowRunId == acquisition.FlowRunId).ToArray();
        Assert.HasCount(3, acquisitionChildren);
        Assert.IsTrue(acquisitionChildren.Any(run => run.Value.Input.TryGetProperty("parameters", out var parameters)
            && parameters.TryGetProperty("literal", out var literal) && literal.GetString() == "${input.mustRemainLiteral}"));
        var secondDefinition = Source("composed-second", fixture, JsonSerializer.SerializeToElement(new { dataset = "second-content" }));
        var second = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(secondDefinition, default);
        _ = await AcquireAsync(client, second.Value.Name);
        var manifestSchema = (await service.GetVersionExactAsync(Owner, new("knowledge-projection-builtin"), "1.0.0", default))!.Value.Graph!.OutputSchema!.Value;
        var manifestInput = JsonSerializer.SerializeToElement(new { type = "object", properties = new { value = manifestSchema, parameters = new { type = "object" } }, required = new[] { "value", "parameters" }, additionalProperties = false });
        var manifestGraph = graph with
        {
            InputSchema = manifestInput,
            OutputSchema = manifestSchema,
            Steps = [new InputFlowStepDefinition { Name = "input", Schema = manifestInput }, new OutputFlowStepDefinition { Name = "output", Schema = manifestSchema, OutputMapping = JsonSerializer.SerializeToElement("${input.value}") }]
        };
        await service.CreateExactAsync(Owner, new("manifest-identity", null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input), new("output", FlowNodeKind.Output)], [new("input", "output")], ["output"]), Graph: manifestGraph), ResourceNamespace.Default, default);
        await service.PublishVersionExactAsync(Owner, new("manifest-identity"), "1.0.0", true, default);
        calls = calls.Select(call => call with { Flow = new("manifest-identity", ScopeRef: Owner) }).ToArray();
        var knowledge = await factory.Services.GetRequiredService<ProjectionCompositionService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.Projection,
            Metadata = new() { Name = "composed-knowledge" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Composed knowledge",
                Output = new(fixture.Storage, new(Write: true)),
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                Transformations = calls,
                DataSources = [new() { Name = "first", DataSource = new(source.Value.Name, Owner), Transformations = calls },
                    new() { Name = "second", DataSource = new(second.Value.Name, Owner), Transformations = calls }]
            }
        }, default);
        var projected = await factory.Services.GetRequiredService<KnowledgeProjectionService>().StartAsync(new(knowledge.Value.Name, ScopeRef: Owner), new(), default);
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, projected.Value.State, projected.Value.ErrorMessage);
        Assert.HasCount(2, projected.Value.Inputs);
        Assert.IsTrue(projected.Value.Inputs.All(evidence => evidence.TransformationComposition?.Receipt?.Bindings["transformations"].Count == 2));
        Assert.IsNotNull(projected.Value.ProjectionComposition);
        var projectedRun = await repository.GetRunExactAsync(ResourceScopeRef.Workspace(fixture.Context.WorkspaceId), projected.Value.ProjectionFlowRunId, default);
        Assert.AreEqual("knowledge-orchestration-builtin", projectedRun!.Value.FlowId.Value);
        Assert.IsNotNull(projectedRun.Value.Composition);
    }
}
