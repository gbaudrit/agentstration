using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Artifacts;
using Agentstration.Artifacts.Contracts;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSources;
using Agentstration.DataSpaces;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Tools;
using Agentstration.Tools.Contracts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(4)]
    [DataRow(6)]
    public async Task StructuredSnapshotKeepsArrivingDocumentsUpToThePublicationLimit(int limit)
    {
        await using var factory = Factory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" }));
            builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton(
                new AscStructuredIngestionLimits { MaximumRecordsPerPublication = limit })));
        });
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var inputs = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(inputs.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false,
            extensionSettings: new Dictionary<string, string?>
            {
                [$"{AscStructuredIngestionLimits.SectionName}:MaximumRecordsPerPublication"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
        var design = await storage.AdoptAsync(factory.Services, Owner, "capped-space", StructuredStorageFixture.InlineSchema(
            StructuredStorageFixture.Json("""{"type":"array","items":{"type":"object","properties":{"value":{"type":"number"}},"required":["value"]}}""")), ["value"]);
        var input = await factory.Services.GetRequiredService<DataSourceManagementService>()
            .CreateAsync(Source("capped-input", inputs, JsonSerializer.SerializeToElement(new { dataset = "capped" })), default);
        var recordContract = DataContracts.Declared(StructuredStorageFixture.Json(
            """{"type":"object","properties":{"value":{"type":"number"}},"required":["value"]}"""),
            "capped-projection", "application/json")!;
        var transform = await PublishAsync(factory.Services, "capped-transform", KnowledgeFlowContracts.ArtifactTransformation,
            JsonSerializer.SerializeToElement(new
            {
                artifacts = new[] { (Id: "z", Values: new[] { 8, 3 }), (Id: "a", Values: new[] { 7, 1, 6 }), (Id: "m", Values: new[] { 2 }) }
                    .Select(item => new
                    {
                        artifactId = item.Id,
                        kind = "inline",
                        disposition = "publishable",
                        mediaType = "application/json",
                        recordContract,
                        contentBase64 = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                            item.Values.Select(value => new { value }).ToArray()))
                    }).ToArray()
            }));
        var source = await factory.Services.GetRequiredService<KnowledgeSourceManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            Metadata = new() { Name = "capped-knowledge" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Capped knowledge",
                StructuredOutput = design,
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                DataSources = [new()
                {
                    Name = "json", DataSource = new(input.Value.Name, Owner), RefreshIfNecessary = true,
                    TransformationFlow = new() { Name = transform.Flow.Name, ScopeRef = Owner, Version = transform.Version, UseActiveVersion = false }
                }]
            }
        }, default);
        var id = new KnowledgeSourceId(source.Value.Name, ScopeRef: Owner);
        var projections = factory.Services.GetRequiredService<KnowledgeProjectionService>();
        var request = new StartKnowledgeProjectionRequest { IdempotencyKey = "arrival-order" };
        var projection = (await projections.StartAsync(id, request, default)).Value;
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, projection.State);
        var snapshot = (await factory.Services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(id, default))!.Snapshot;
        Assert.AreEqual(snapshot.Name, projection.SnapshotName);
        var expectedWarning = limit < 6 ? new KnowledgePublicationLimitWarning(6, limit, limit) : null;
        Assert.AreEqual(expectedWarning, projection.PublicationWarning);
        Assert.AreEqual(expectedWarning, snapshot.PublicationWarning);
        var runScope = new FlowRunScope(inputs.Context.TenantId, new(inputs.Context.WorkspaceId), inputs.Context.PrincipalId)
        { LogicalScopeRef = Owner };
        var run = (await factory.Services.GetRequiredService<FlowRunService>().GetAsync(projection.OrchestrationFlowRunId!, runScope, default))!.Value;
        Assert.AreEqual(FlowRunStatus.Succeeded, run.Status);
        Assert.AreEqual(expectedWarning?.OmittedDocuments,
            run.Steps.Single(step => step.StepName == "publication").OperationProgress?.OmittedItems);

        var publications = factory.Services.GetRequiredService<IStoragePublicationGateway>();
        var values = new List<int>();
        foreach (var artifact in snapshot.Artifacts)
        {
            var bytes = await publications.ReadAsync(artifact.Content!, 0, 1000, default);
            using var batch = JsonDocument.Parse(bytes);
            values.AddRange(batch.RootElement.EnumerateArray().Select(value => value.GetProperty("value").GetInt32()));
        }
        CollectionAssert.AreEqual(new[] { 8, 3, 7, 1, 6, 2 }[..limit], values.ToArray());
        var replay = (await projections.StartAsync(id, request, default)).Value;
        Assert.AreEqual(snapshot.Name, replay.SnapshotName);
        Assert.AreEqual(expectedWarning, replay.PublicationWarning);
    }

    [TestMethod]
    public async Task AcquiredJsonProjectsToImmutableStructuredKnowledgeWithGovernedToolsAndHistoricalQueries()
    {
        await using var factory = Factory().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var inputs = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(inputs.Context);
        using var client = factory.CreateClient(); SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
        var inputDraft = Source("structured-json-input", inputs, JsonSerializer.SerializeToElement(new { dataset = "structured" }));
        var input = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(inputDraft, default);
        var schema = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""
            {"type":"array","items":{"type":"object","required":["status","value"],"properties":{"status":{"type":"string"},"value":{"type":"number"}}}}
            """));
        var design = await storage.AdoptAsync(factory.Services, Owner, "projection-space", schema, ["status", "value"]);
        async Task<Agentstration.ConnectedServices.Contracts.ConnectedServiceDiscoveryFlowReference> Normalize(string name, int value) =>
            await PublishAsync(factory.Services, name, KnowledgeFlowContracts.ArtifactTransformation, JsonSerializer.SerializeToElement(new
            {
                artifacts = new[] { new
                {
                    artifactId = "batch", kind = "inline", disposition = "publishable", mediaType = "application/json",
                    contentBase64 = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                        new[] { new { status = "degraded", value }, new { status = "degraded", value } }))
                } }
            }));
        var firstFlow = await Normalize("normalize-structured-a", 42);
        var sources = factory.Services.GetRequiredService<KnowledgeSourceManagementService>();
        var source = await sources.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            ScopeRef = Owner,
            Metadata = new() { Name = "structured-knowledge" },
            Definition = new()
            {
                DisplayName = "Structured knowledge",
                StructuredOutput = design,
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                DataSources = [new() { Name = "json", DataSource = new(input.Value.Name, Owner), RefreshIfNecessary = true, MaximumAge = TimeSpan.FromHours(1),
                    TransformationFlow = new() { Name = firstFlow.Flow.Name, ScopeRef = Owner, Version = firstFlow.Version, UseActiveVersion = false } }]
            }
        }, default);
        var id = new KnowledgeSourceId(source.Value.Name, ScopeRef: Owner);
        var access = factory.Services.GetRequiredService<KnowledgeAccessService>();
        var description = await access.DescribeDocumentsAsync(id, null, default);
        var profile = description.QueryProfiles.Single();
        var query = new KnowledgeDocumentQueryRequest { Profile = profile, Query = StructuredStorageFixture.Json("""{"$filter":"status eq 'degraded'"}"""), PageSize = 1 };
        var first = await AwaitNativeAsync(await access.QueryDocumentsAsync(id, query, default),
            pending => access.QueryDocumentsAsync(id, query with { PreparationId = pending.PreparationId }, default));
        Assert.AreEqual("ready", first.State);
        Assert.AreEqual(42, first.DocumentPage!.Documents.Single().Value.GetProperty("value").GetInt32());
        Assert.IsNotNull(first.NextCursor);
        var a = first.SnapshotId!;
        var read = await access.ReadAsync(id, new() { SnapshotId = a }, default);
        Assert.IsTrue(read.Chunks.All(c => c.Content.Contains("\"value\":42", StringComparison.Ordinal)));
        var exposure = await factory.Services.GetRequiredService<KnowledgeSourceToolExposureService>().PublishAsync(id, "1.0.0", false, default);
        Assert.HasCount(6, exposure.Value.Operations);
        var queryTool = exposure.Value.Operations.Single(o => o.Operation == KnowledgeSourceOperation.StructuredQuery).Tool;
        var pinnedTool = await factory.Services.GetRequiredService<IFlowToolContractResolver>().ResolveAsync(
            queryTool.ScopeRef ?? Owner, queryTool.Namespace ?? ResourceNamespace.Default,
            new(queryTool.Name, queryTool.Namespace, queryTool.ScopeRef), default);
        Assert.AreEqual("object", pinnedTool.OutputSchema!.Value.GetProperty("type").GetString());
        using var toolCall = await client.PostAsJsonAsync($"/api/tools/{queryTool.Name}/run?scopeRef=/instance",
            new RunToolRequest(JsonSerializer.SerializeToElement(new { snapshotId = a, query = new { } }), ToolRunMode.Execute));
        Assert.IsTrue(toolCall.IsSuccessStatusCode, await toolCall.Content.ReadAsStringAsync());
        var toolResult = (await toolCall.Content.ReadFromJsonAsync<RunToolResponse>())!;
        Assert.AreEqual("completed", toolResult.Status, JsonSerializer.Serialize(toolResult));
        Assert.AreEqual(a, toolResult.Output!.Value.GetProperty("snapshotId").GetString());
        var spaces = factory.Services.GetRequiredService<DataSpaceService>();
        var old = design.Destination;
        var space = await spaces.GetAsync(old.Address.ScopeRef, old.Address.Namespace, old.Address.Name, default);
        var model = space.Value.ModelRevisions.Single();
        var evolved = JsonNode.Parse(model.Model.Content.GetRawText())!.AsObject();
        var entity = evolved.Where(entry => !entry.Key.StartsWith('$'))
            .SelectMany(entry => entry.Value!.AsObject()).Single(entry => entry.Key == "Record").Value!.AsObject();
        entity["newLabel"] = new JsonObject { ["$Nullable"] = true };
        var evolvedBinding = StructuredStorageFixture.InlineSchema(JsonSerializer.SerializeToElement(evolved), model.Model.Format, model.Model.Dialect);
        var reviewed = await factory.Services.GetRequiredService<ISchemaBindingResolver>().ResolveAsync("/model", evolvedBinding,
            new(old.Address.ScopeRef, old.Address.Namespace, model.Model.Format), default);
        var adoption = await spaces.AdoptAsync(old.Address.ScopeRef, old.Address.Namespace, old.Address.Name,
            new("2.0.0", model.Model.Format, evolvedBinding, reviewed.DefinitionHash), space.ETag, default);
        var newer = adoption.Value.ModelRevisions.Last();
        var newerDesign = design with { Destination = old with { ModelRevisionUid = newer.Uid }, EntitySetUid = newer.EntitySets.Single().Uid };
        var secondFlow = await Normalize("normalize-structured-b", 99);
        var binding = source.Value.Definition.DataSources.Single();
        await sources.PutAsync(id, source.Value.Definition with
        {
            StructuredOutput = newerDesign,
            DataSources = [binding with
            { TransformationFlow = new() { Name = secondFlow.Flow.Name, ScopeRef = Owner, Version = secondFlow.Version, UseActiveVersion = false } }]
        }, source.ETag, default);
        var currentQuery = query with { Profile = null };
        var second = await AwaitNativeAsync(await access.QueryDocumentsAsync(id, currentQuery, default),
            pending => access.QueryDocumentsAsync(id, currentQuery with { PreparationId = pending.PreparationId }, default));
        Assert.AreNotEqual(first.QueryProfile!.ModelDigest, second.QueryProfile!.ModelDigest);
        Assert.AreNotEqual(a, second.SnapshotId);
        Assert.AreEqual(99, second.DocumentPage!.Documents.Single().Value.GetProperty("value").GetInt32());
        var continued = await access.QueryDocumentsAsync(id, new() { Cursor = first.NextCursor }, default);
        Assert.AreEqual(a, continued.SnapshotId);
        Assert.AreEqual(42, continued.DocumentPage!.Documents.Single().Value.GetProperty("value").GetInt32());
        var exact = await access.QueryDocumentsAsync(id, query with { SnapshotId = a }, default);
        Assert.AreEqual(42, exact.DocumentPage!.Documents.Single().Value.GetProperty("value").GetInt32());
        var grouped = await access.QueryDocumentsAsync(id, query with
        {
            SnapshotId = a,
            PageSize = 10,
            Query = StructuredStorageFixture.Json("""{"$apply":"aggregate($count as Count,value with sum as Total)"}""")
        }, default);
        Assert.AreEqual(2, grouped.DocumentPage!.Groups.Single().GetProperty("Count").GetInt32());
        Assert.AreEqual(84, grouped.DocumentPage.Groups.Single().GetProperty("Total").GetInt32());
        var snapshots = await factory.Services.GetRequiredService<KnowledgeSnapshotService>().ListAsync(id, default);
        Assert.HasCount(2, snapshots);
        Assert.IsTrue(snapshots.All(s => s.Snapshot.Artifacts.All(artifact =>
            artifact.RecordContract is { MediaType: "application/json", Schema: { } schema } && schema.GetProperty("properties").TryGetProperty("value", out _)
                && artifact.DataContract?.Schema?.GetProperty("type").GetString() == "array")));

        Assert.IsTrue(snapshots.All(s => s.Snapshot.Artifacts.All(artifact => artifact.Content?.DataSpace is not null)));
        Assert.HasCount(1, await factory.Services.GetRequiredService<DataSourceAcquisitionService>().ListAsync(input.Value.Namespace, input.Value.Name, Owner, default));
        var acquisition = (await factory.Services.GetRequiredService<DataSourceAcquisitionService>().ListAsync(input.Value.Namespace, input.Value.Name, Owner, default)).Single();
        Assert.IsNotNull(acquisition.Publication?.Records, "The original acquisition remains available through its exact content publication.");
        var acquired = await factory.Services.GetRequiredService<DataSourceDatasetAcquisitionService>().ReadAsync(acquisition, 0, 65536, default);
        Assert.AreEqual(acquisition.Content!.Sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Convert.FromBase64String(acquired.ContentBase64))));
    }
    [TestMethod]
    public async Task KnowledgePreparationRetriesKeepTheirRequestAndPublicationFailurePreservesTheActiveSnapshot()
    {
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
        var design = await storage.AdoptAsync(factory.Services, Owner, "atomic-space", StructuredStorageFixture.InlineSchema(
            StructuredStorageFixture.Json("""{"type":"object","required":["value"],"properties":{"value":{"type":"integer"}}}""")), ["value"]);
        var input = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            Source("atomic-input", fixture, JsonSerializer.SerializeToElement(new { dataset = "atomic" })), default);

        async Task<KnowledgeFlowTarget> TransformAsync(string name, params string[] bodies)
        {
            var flow = await PublishAsync(factory.Services, name, KnowledgeFlowContracts.ArtifactTransformation,
                JsonSerializer.SerializeToElement(new
                {
                    artifacts = bodies.Select((body, index) => new
                    {
                        artifactId = name + "-" + index,
                        kind = "inline",
                        disposition = "publishable",
                        mediaType = "application/json",
                        contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(body))
                    })
                }));
            return new() { Name = flow.Flow.Name, ScopeRef = Owner, Version = flow.Version, UseActiveVersion = false };
        }

        var sources = factory.Services.GetRequiredService<KnowledgeSourceManagementService>();
        var source = await sources.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            Metadata = new() { Name = "atomic-knowledge" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Atomic Knowledge",
                StructuredOutput = design,
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                DataSources = [new() { Name = "input", DataSource = new(input.Value.Name, Owner), RefreshIfNecessary = true,
                    TransformationFlow = await TransformAsync("atomic-valid", """{"value":1}""") }]
            }
        }, default);
        var id = new KnowledgeSourceId(source.Value.Name, ScopeRef: Owner);
        var access = factory.Services.GetRequiredService<KnowledgeAccessService>();
        var snapshots = factory.Services.GetRequiredService<KnowledgeSnapshotService>();
        var query = new KnowledgeDocumentQueryRequest { Query = Empty };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.Bindings.BeforeBindAsync = (request, ct) => request.ModelBinding is { } model
            && model.TryGetProperty("mapping", out var mapping) && mapping.ValueKind == JsonValueKind.Object
            ? release.Task.WaitAsync(ct) : Task.CompletedTask;
        var context = factory.Services.GetRequiredService<ICurrentRequestContext>();
        var agentQuery = new KnowledgeDocumentQueryMcpTool(access, sources, context);
        var invocation = new InternalMcpToolInvocation(context.Current.TenantId, new(context.Current.WorkspaceId),
            context.Current.PrincipalId, "knowledge-query", null, JsonSerializer.SerializeToElement(new
            {
                source = new { name = source.Value.Name, @namespace = source.Value.Namespace.Value, scopeRef = Owner.Value, uid = source.Value.Uid },
                request = new { query = Empty }
            }), ToolDefinitionCallerKind.Agent);
        KnowledgeAccessResult preparing;
        Task<JsonElement?[]> toolResults;
        try
        {
            preparing = await access.QueryDocumentsAsync(id, query, default);
            Assert.AreEqual("preparing", preparing.State);
            Assert.IsNotNull(preparing.PreparationId);
            Assert.IsNotNull(preparing.RetryAfterMilliseconds);
            Assert.IsNull(preparing.SnapshotId);
            var changed = await Assert.ThrowsAsync<KnowledgeAccessException>(() => access.QueryDocumentsAsync(id, query with
            { PreparationId = preparing.PreparationId, PageSize = 1 }, default));
            Assert.AreEqual("knowledge_documents_preparation_parameters", changed.Code);

            var agentResult = agentQuery.ExecuteAsync(invocation, default);
            var mcpResult = agentQuery.ExecuteAsync(invocation with { CallId = "mcp-query", CallerKind = ToolDefinitionCallerKind.Mcp }, default);
            var flowAgentResult = agentQuery.ExecuteAsync(invocation with
            { CallId = "flow-agent-query", CallerKind = ToolDefinitionCallerKind.Flow, CallerId = "agent:fixture" }, default);
            toolResults = Task.WhenAll(agentResult, mcpResult, flowAgentResult);
            await Task.WhenAny(agentResult, mcpResult, flowAgentResult, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.IsFalse(agentResult.IsCompleted, "An Agent Query should await the in-flight preparation.");
            Assert.IsFalse(mcpResult.IsCompleted, "An MCP Query should await the in-flight preparation.");
            Assert.IsFalse(flowAgentResult.IsCompleted, "An Agent Query inside a Flow should await the in-flight preparation.");
        }
        finally { release.TrySetResult(); }

        var results = await toolResults.WaitAsync(TimeSpan.FromSeconds(45));
        var ready = await AwaitNativeAsync(preparing, pending => access.QueryDocumentsAsync(id, query with { PreparationId = pending.PreparationId }, default));
        Assert.AreEqual(1, ready.DocumentPage!.Documents.Single().Value.GetProperty("value").GetInt32());
        foreach (var result in results)
        {
            var automatic = result!.Value;
            Assert.AreEqual("ready", automatic.GetProperty("state").GetString());
            Assert.AreEqual(ready.SnapshotId, automatic.GetProperty("snapshotId").GetString());
            Assert.AreEqual(1, automatic.GetProperty("documentPage").GetProperty("documents")[0].GetProperty("value").GetProperty("value").GetInt32());
        }
        var failedTransform = await TransformAsync("atomic-invalid", """{"value":2}""", """{"value":"invalid"}""");
        await sources.PutAsync(id, source.Value.Definition with
        { DataSources = [source.Value.Definition.DataSources.Single() with { TransformationFlow = failedTransform }] }, source.ETag, default);
        var failed = await access.QueryDocumentsAsync(id, query, default);
        for (var attempt = 0; failed.State == "preparing" && attempt < 100; attempt++)
        {
            await Task.Delay(failed.RetryAfterMilliseconds ?? 50);
            failed = await access.QueryDocumentsAsync(id, query with { PreparationId = failed.PreparationId }, default);
        }
        Assert.AreEqual("failed", failed.State);
        Assert.IsNotNull(failed.ErrorCode);
        Assert.IsNull(failed.SnapshotId);
        Assert.HasCount(1, await snapshots.ListAsync(id, default));
        Assert.AreEqual(ready.SnapshotId, (await snapshots.GetActiveAsync(id, default))!.Snapshot.Name);
        var historical = await access.QueryDocumentsAsync(id, query with { SnapshotId = ready.SnapshotId }, default);
        Assert.AreEqual(1, historical.DocumentPage!.Documents.Single().Value.GetProperty("value").GetInt32());
    }

    [TestMethod]
    [DataRow(1_000)]
    [DataRow(10_000)]
    public Task KnowledgeArtifactReferenceLimitGuardsSnapshotPublication(int count) =>
        VerifyKnowledgeArtifactReferenceLimitAsync(count, restrictReference: false);

    [TestMethod]
    public Task KnowledgeArtifactReferenceLimitGuardsSnapshotPublicationWhenRejected() =>
        VerifyKnowledgeArtifactReferenceLimitAsync(1_000, restrictReference: true);

    private async Task VerifyKnowledgeArtifactReferenceLimitAsync(int count, bool restrictReference)
    {
        var referenceLimit = restrictReference ? 8_000 : 2_500_000;
        await using var factory = Factory().WithWebHostBuilder(builder => builder
            .UseSetting($"{ArtifactStorageReferenceLimits.SectionName}:MaximumDataSpaceReferenceCharacters",
                referenceLimit.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        Assert.AreEqual(referenceLimit, factory.Services.GetRequiredService<ArtifactStorageReferenceLimits>().MaximumDataSpaceReferenceCharacters);
        var fixture = await PrepareAsync(factory.Services);
        var requestScopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        using var caller = requestScopes.PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
        var design = await storage.AdoptAsync(factory.Services, Owner, "artifact-budget-space", StructuredStorageFixture.InlineSchema(
            StructuredStorageFixture.Json("""{"type":"array","items":{"type":"object","required":["value"],"properties":{"value":{"type":"integer"}}}}""")), ["value"]);
        var input = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            Source("artifact-budget-input", fixture, JsonSerializer.SerializeToElement(new { dataset = "artifact-budget" })), default);
        var sources = factory.Services.GetRequiredService<KnowledgeSourceManagementService>();
        var projections = factory.Services.GetRequiredService<KnowledgeProjectionService>();
        var snapshots = factory.Services.GetRequiredService<KnowledgeSnapshotService>();

        async Task<KnowledgeFlowTarget> TransformAsync(string name, params int[] batchSizes)
        {
            var flow = await PublishAsync(factory.Services, name, KnowledgeFlowContracts.ArtifactTransformation,
                JsonSerializer.SerializeToElement(new
                {
                    artifacts = batchSizes.Select((size, index) => new
                    {
                        artifactId = name + "-" + index,
                        kind = "inline",
                        disposition = "publishable",
                        mediaType = "application/json",
                        contentBase64 = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                            Enumerable.Range(0, size).Select(value => new { value })))
                    })
                }));
            return new() { Name = flow.Flow.Name, ScopeRef = Owner, Version = flow.Version, UseActiveVersion = false };
        }

        var source = await sources.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            Metadata = new() { Name = "artifact-budget-knowledge" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Artifact reference budget",
                StructuredOutput = design,
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                DataSources = [new()
                {
                    Name = "input", DataSource = new(input.Value.Name, Owner), RefreshIfNecessary = true,
                    TransformationFlow = await TransformAsync("artifact-budget-initial", restrictReference ? 1 : count)
                }]
            }
        }, default);
        var id = new KnowledgeSourceId(source.Value.Name, ScopeRef: Owner);
        var accepted = (await projections.StartAsync(id, new() { IdempotencyKey = "accepted" }, default)).Value;
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, accepted.State, accepted.ErrorMessage);
        var snapshot = (await snapshots.GetActiveAsync(id, default))!.Snapshot;
        Assert.AreEqual(accepted.SnapshotName, snapshot.Name);

        if (restrictReference)
        {
            var rejectedFlow = await TransformAsync("artifact-budget-rejected", 1, count);
            await sources.PutAsync(id, source.Value.Definition with
            { DataSources = [source.Value.Definition.DataSources.Single() with { TransformationFlow = rejectedFlow }] }, source.ETag, default);
            var failure = await Assert.ThrowsAsync<KnowledgeProjectionException>(() =>
                projections.StartAsync(id, new() { IdempotencyKey = "oversized" }, default));
            Assert.AreEqual("artifact_storage_reference_limit", failure.Code);
            StringAssert.Contains(failure.Message, "8000");
            var rejected = (await projections.ListAsync(id, default)).Single(projection => projection.State == KnowledgeProjectionState.Failed);
            Assert.AreEqual(failure.Code, rejected.ErrorCode);
            Assert.AreEqual(KnowledgeProjectionStage.Publication, rejected.FailureStage);
            Assert.IsNull(rejected.SnapshotName);
            Assert.HasCount(1, await snapshots.ListAsync(id, default));
            Assert.AreEqual(snapshot.Name, (await snapshots.GetActiveAsync(id, default))!.Snapshot.Name);

            await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES")!);
            await connection.OpenAsync();
            await using var publications = new NpgsqlCommand("""
                SELECT count(*), count(*) FILTER (WHERE sealed) FROM asc_jsonb.publications WHERE space_id = @space
                """, connection);
            publications.Parameters.AddWithValue("space", design.Destination.Uid.ToString("N"));
            await using var rows = await publications.ExecuteReaderAsync();
            Assert.IsTrue(await rows.ReadAsync());
            Assert.AreEqual(3L, rows.GetInt64(0));
            Assert.AreEqual(1L, rows.GetInt64(1), "Neither of the rejected projection's prepared publications may be sealed.");
            return;
        }

        var snapshotArtifact = snapshot.Artifacts.Single();
        using var workspace = requestScopes.Push(fixture.Context);
        var artifactId = FlowRunArtifactId.Parse(snapshotArtifact.ArtifactId);
        var artifact = (await factory.Services.GetRequiredService<ArtifactManagementService>().GetFlowRunArtifactAsync(artifactId, default))!.Value;
        Assert.AreEqual(snapshotArtifact.Content!.DataSpace!.PublicationDigest, artifact.Receipt.Materialization!.Publication!.DataSpace!.PublicationDigest);
        Assert.IsGreaterThan(131_072, artifact.Receipt.OpaqueReference.Length);
        var reference = ArtifactStorageReferences.Parse(artifact.Receipt.OpaqueReference)!.Publication!.DataSpace!;
        Assert.HasCount(count, reference.Members);
        var content = await factory.Services.GetRequiredService<IArtifactDurableStore>().ReadAsync(
            artifact.WorkspaceId, artifact.Receipt.OpaqueReference, 0, (int)artifact.Receipt.Length, default);
        using var recordArray = JsonDocument.Parse(content);
        CollectionAssert.AreEqual(Enumerable.Range(0, count).ToArray(),
            recordArray.RootElement.EnumerateArray().Select(value => value.GetProperty("value").GetInt32()).ToArray());
        CollectionAssert.AreEqual(reference.Members.Select(member => member.Digest).ToArray(),
            recordArray.RootElement.EnumerateArray().Select(AscStructuredEvidence.Digest).ToArray());
    }
}
