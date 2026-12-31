using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Tools.Contracts;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueryAndGenericToolKeepTheSealedStorePublicationWithoutADataSource(bool postgres)
    {
        if (postgres) StructuredStorageFixture.RequirePostgreSql();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        using var chatProbe = new StoreCaptureProbe();
        await using var factory = Factory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.UseSetting("Agentstration:ToolExecution:PersistResponses", "true");
            builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(chatProbe)));
        });
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var context = await GetBootstrapContextAsync(factory);
        var workspace = ResourceScopeRef.Workspace(context.WorkspaceId);
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, workspace);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, workspace, postgres, legacyCollections: false);
        var schema = StructuredStorageFixture.Json("""
            {"type":"array","items":{"type":"object","required":["title"],"properties":{"title":{"type":"string"}}}}
            """);
        var design = await storage.AdoptAsync(services, workspace, "retained-store", StructuredStorageFixture.InlineSchema(schema), ["title"]);
        var resources = services.GetRequiredService<IResourceStore>();

        async Task<string[]> InventoryAsync()
        {
            var sources = await resources.ListExactAsync<DataSourceResource>(workspace, DataSourceResourceKinds.DataSource, 0, 1000, default);
            var acquisitions = await resources.ListExactAsync<DataSourceAcquisitionResource>(
                workspace, DataSourceResourceKinds.DataSourceAcquisition, 0, 1000, default);
            Assert.IsTrue(sources.Count < 1000 && acquisitions.Count < 1000);
            return sources.Select(s => "source:" + s.Value.Uid + ":" + s.ETag)
                .Concat(acquisitions.Select(a => "acquisition:" + a.Value.Uid + ":" + a.ETag)).Order(StringComparer.Ordinal).ToArray();
        }

        var originalInventory = await InventoryAsync();
        var clock = services.GetRequiredService<TimeProvider>();
        var ingestion = services.GetRequiredService<IStructuredIngestion>();
        var queries = services.GetRequiredService<DataSourceQueryService>();
        var providers = services.GetRequiredService<IStorePublicationQuery>();
        var publisher = services.GetRequiredService<IStoreIngestionToolPublisher>();

        async Task<(DataSourceQueryReference Reference, DataSourceQueryVersionResource Version)> SeedQueryAsync(
            StructuredIngestionDesign target, string name, string[] titles)
        {
            // Seed through the Store ingestion port with a registered Tool producer and no acquisition.
            var producerName = "seed-" + name;
            await publisher.PublishAsync(target.Destination, new(producerName, "Fixture producer", "1.0.0", target, false), default);
            var producer = new ScopedResourceAddress(workspace, ResourceNamespace.Default, ToolResourceKinds.ToolDefinition, producerName);
            var plan = await ingestion.AdmitAsync(target, producer, default);
            using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(titles.Select(title => new { title })));
            var receipt = await ingestion.PrepareAsync(plan, "publication-" + name + "-" + Guid.NewGuid().ToString("N"),
                "application/json", input, clock.GetUtcNow().AddMinutes(2), default);
            await ingestion.SealAsync(plan, receipt, default);
            var evidence = (await ingestion.RetainAsync(plan, receipt, default)).Store!;
            Assert.AreEqual(receipt.PublicationId, evidence.PublicationId);
            Assert.AreEqual(receipt.Digest, evidence.PublicationDigest);
            Assert.AreEqual(receipt.ModelDigest, evidence.ModelDigest);
            Assert.AreEqual(receipt.MappingDigest, evidence.MappingDigest);
            Assert.AreEqual(target.Destination.Uid, evidence.StoreUid);
            Assert.AreEqual(target.Destination.ModelRevisionUid, evidence.ModelRevisionUid);
            Assert.AreEqual(target.EntitySetUid, evidence.EntitySetUid);
            Assert.HasCount(titles.Length, evidence.Members);
            CollectionAssert.AreEqual(receipt.Members.Select(m => m.Id).ToArray(), evidence.Members.Select(m => m.Id).ToArray());
            var description = await providers.DescribeAsync(evidence, new(workspace, evidence.Address.Address), default);
            var model = description.SchemaSnapshot!;
            var contract = new DataSourceDocumentContractPin(description.QueryProfiles.Single(), model.Source,
                model.SchemaUid, model.DefinitionHash, model.ParentDefinitionHash);
            var selection = new DataSourceDocumentSelection
            {
                Source = new(evidence.Address.Name, workspace, evidence.Address.Namespace),
                SourceUid = evidence.StoreUid,
                AcquisitionScope = workspace,
                Contract = contract,
                StorePublication = evidence
            };
            var draft = await queries.CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceQuery,
                ScopeRef = workspace,
                Metadata = new() { Name = name },
                Definition = new()
                {
                    DisplayName = "Titles",
                    Selection = selection,
                    Query = StructuredStorageFixture.Json("""{"$orderby":"title asc"}""")
                }
            }, default);
            var published = await queries.PublishAsync(workspace, draft.Value.Namespace, name, "1.0.0", draft.ETag, default);
            var retained = published.Definition.Selection;
            Assert.AreEqual(evidence.PublicationId, retained.StorePublication!.PublicationId);
            Assert.AreEqual(evidence.PublicationDigest, retained.StorePublication.PublicationDigest);
            Assert.AreEqual(contract, retained.Contract);
            Assert.IsNull(retained.AcquisitionUid);
            Assert.IsNull(retained.AcquisitionId);
            return (new() { Query = new(name, workspace, draft.Value.Namespace), QueryUid = draft.Value.Uid }, published);
        }

        var (reference, version) = await SeedQueryAsync(design, "retained-titles", ["A", "B"]);
        var selection = version.Definition.Selection;
        var evidence = selection.StorePublication!;
        var toolService = services.GetRequiredService<DataSourceQueryToolService>();
        var tool = await toolService.EnsureGenericAsync(workspace, ResourceNamespace.Default, default);
        var exactVersion = reference with { Version = version.Version };

        var ns = ResourceNamespace.Default;
        var endpoint = $"/api/datasourcequeries/{reference.Query.Name}/tools?scopeRef={Uri.EscapeDataString(workspace.Value)}&namespace={ns.Value}";
        var publication = new PublishDataSourceQueryToolRequest("read-titles", "Read titles", "1.0.0", version.Version);
        var definition = new ScopedResourceAddress(workspace, ns, ToolResourceKinds.ToolDefinition, publication.Name);
        var published = new ScopedResourceAddress(workspace, ns, ToolResourceKinds.ToolDefinitionVersion,
            ToolDefinitionService.VersionName(publication.Name, publication.Version));
        using var refused = await client.PostAsJsonAsync(endpoint, publication with { Acquisition = new("foreign", Guid.NewGuid()) });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.IsNull(await resources.GetExactAsync<ToolDefinitionResource>(definition, default));
        Assert.IsNull(await resources.GetExactAsync<ToolDefinitionVersionResource>(published, default));
        using var created = await client.PostAsJsonAsync(endpoint, publication);
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode, await created.Content.ReadAsStringAsync());
        var dedicated = (await created.Content.ReadFromJsonAsync<ResourceReference>())!;
        var saved = (await resources.GetExactAsync<ToolDefinitionResource>(definition, default))!.Value;
        Assert.AreEqual(reference.QueryUid.ToString("D"), saved.Metadata.Annotations["agentstration.io/query-uid"]);
        Assert.IsFalse(saved.Metadata.Annotations.ContainsKey("agentstration.io/data-source-uid"));

        var exposureEndpoint = $"/api/datasourcequeries/{reference.Query.Name}/exposure?scopeRef={Uri.EscapeDataString(workspace.Value)}&namespace={ns.Value}";
        using var exposed = await client.PutAsJsonAsync(exposureEndpoint, new DataSourceQueryExposureRequest(true));
        Assert.AreEqual(HttpStatusCode.OK, exposed.StatusCode, await exposed.Content.ReadAsStringAsync());
        var exposure = (await exposed.Content.ReadFromJsonAsync<DataSourceQueryExposure>())!;
        Assert.IsTrue(exposure.Enabled);
        Assert.IsNotNull(exposure.Tool);
        Assert.AreEqual(version.ContractDigest, exposure.ContractDigest);
        Assert.IsNull(await toolService.GetToolSetAsync(workspace, evidence.StoreUid, default));
        Assert.IsNotNull(version.Shape);
        Assert.IsFalse(version.Shape.RequestSchema.GetProperty("properties").TryGetProperty("acquisitionId", out _));
        foreach (var relay in new[] { dedicated, exposure.Tool })
        {
            var actual = (await resources.GetExactAsync<ToolResource>(new(workspace, ns, ToolResourceKinds.Tool, relay.Name), default))!.Value;
            var contract = actual.Definition.Schema!;
            var parameters = contract.Input.GetProperty("properties");
            Assert.IsFalse(parameters.TryGetProperty("acquisition", out _));
            Assert.IsFalse(parameters.GetProperty("request").GetProperty("properties").TryGetProperty("acquisitionId", out _));
            if (relay == exposure.Tool)
            {
                Assert.IsTrue(JsonElement.DeepEquals(version.Shape.RequestSchema, parameters.GetProperty("request")));
                Assert.IsTrue(JsonElement.DeepEquals(version.Shape.ResultSchema, contract.Output!.Value));
            }
        }

        async Task<DataSourceQueryExecutionResult> RunToolAsync(DataSourceQueryExecutionRequest request, ResourceReference? relay = null)
        {
            var name = relay?.Name ?? tool.Name;
            var arguments = relay is not null ? JsonSerializer.SerializeToElement(new { request }, JsonSerializerOptions.Web)
                : JsonSerializer.SerializeToElement(new { query = exactVersion, contract = version.ContractDigest, request }, JsonSerializerOptions.Web);
            using var response = await client.PostAsJsonAsync($"/api/tools/{name}/run?scopeRef={Uri.EscapeDataString(workspace.Value)}",
                new RunToolRequest(arguments, ToolRunMode.Execute));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var result = (await response.Content.ReadFromJsonAsync<RunToolResponse>())!;
            Assert.AreEqual("completed", result.Status);
            return result.Output!.Value.Deserialize<DataSourceQueryExecutionResult>(JsonSerializerOptions.Web)!;
        }

        void VerifyPage(DataSourceQueryExecutionResult invocation, string title, int ordinal)
        {
            Assert.AreEqual(version.Uid, invocation.QueryVersionUid);
            Assert.AreEqual(version.Version, invocation.Query.Version);
            Assert.AreEqual(version.DefinitionDigest, invocation.DefinitionDigest);
            Assert.AreEqual(version.ContractDigest, invocation.ContractDigest);
            Assert.AreEqual(evidence.StoreUid, invocation.Result.StoreUid);
            Assert.AreEqual(evidence.PublicationId, invocation.Result.PublicationId);
            Assert.AreEqual(selection.Contract, invocation.Result.Contract);
            Assert.AreEqual(Guid.Empty, invocation.Result.AcquisitionUid);
            Assert.AreEqual(string.Empty, invocation.Result.AcquisitionId);
            Assert.IsNull(invocation.Result.ArtifactId);
            var expected = evidence.Members[ordinal].Id;
            var document = invocation.Result.Page.Documents.Single();
            var record = invocation.Result.Records.Single();
            Assert.AreEqual(expected, document.Id);
            Assert.AreEqual(expected, record.DocumentId);
            Assert.AreEqual(title, document.Value.GetProperty("title").GetString());
            Assert.AreEqual(ordinal, record.MemberOrdinal);
            Assert.IsNull(invocation.Result.NextCursor);
            Assert.IsNull(invocation.Result.Page.Cursor);
        }

        var initial = await queries.ExecuteAsync(reference, new() { PageSize = 1 }, null, null, default);
        VerifyPage(initial, "A", 0);
        var pinned = await RunToolAsync(new() { PageSize = 1 });
        VerifyPage(pinned, "A", 0);
        var namedPage = await RunToolAsync(new() { PageSize = 1 }, dedicated);
        VerifyPage(namedPage, "A", 0);
        var managedPage = await RunToolAsync(new() { PageSize = 1 }, exposure.Tool);
        VerifyPage(managedPage, "A", 0);
        Assert.IsNotNull(managedPage.NextCursor);
        Assert.IsNotNull(namedPage.NextCursor);
        Assert.IsNotNull(initial.NextCursor);
        Assert.IsNotNull(pinned.NextCursor);
        Assert.AreNotEqual(initial.NextCursor, pinned.NextCursor);
        await VerifyHistoricalCapturesAsync();

        var stores = services.GetRequiredService<StoreService>();
        var address = design.Destination.Address;
        var space = await stores.GetAsync(workspace, address.Namespace, address.Name, default);
        var model = space.Value.ModelRevisions.Single().Model;
        var evolved = JsonNode.Parse(model.Content.GetRawText())!;
        evolved["Structured"]!["Record"]!["newLabel"] = new JsonObject { ["$Nullable"] = true };
        var binding = StructuredStorageFixture.InlineSchema(JsonSerializer.SerializeToElement(evolved), model.Format, model.Dialect);
        var reviewed = await services.GetRequiredService<ISchemaBindingResolver>().ResolveAsync("/model", binding,
            new(workspace, address.Namespace, model.Format), default);
        var adoption = await stores.AdoptAsync(workspace, address.Namespace, address.Name,
            new("2.0.0", model.Format, binding, reviewed.DefinitionHash), space.ETag, default);
        var revision = adoption.Value.ModelRevisions[^1];
        Assert.AreEqual(design.EntitySetUid, revision.EntitySets.Single().Uid);
        var updated = design with { Destination = design.Destination with { ModelRevisionUid = revision.Uid } };
        var (successor, latestVersion) = await SeedQueryAsync(updated, "newer-titles", ["C"]);
        var current = latestVersion.Definition.Selection.StorePublication!;
        Assert.AreNotEqual(current.ModelDigest, evidence.ModelDigest);
        Assert.AreNotEqual(current.PublicationId, evidence.PublicationId);
        var fresh = await queries.ExecuteAsync(successor, new() { PageSize = 1 }, null, null, default);
        Assert.AreEqual(latestVersion.Uid, fresh.QueryVersionUid);
        Assert.AreEqual(current.PublicationId, fresh.Result.PublicationId);
        Assert.AreEqual("C", fresh.Result.Page.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsNull(fresh.NextCursor);

        var foreign = await Assert.ThrowsAsync<DataSourceValidationException>(() =>
            queries.ExecuteAsync(successor, new() { Cursor = initial.NextCursor }, null, null, default));
        Assert.AreEqual("data_source_query_cursor_invalid", foreign.Code);
        var continuation = await queries.ExecuteAsync(reference, new() { Cursor = initial.NextCursor }, null, null, default);
        var next = await RunToolAsync(new() { Cursor = pinned.NextCursor });
        VerifyPage(continuation, "B", 1);
        VerifyPage(next, "B", 1);
        var namedNext = await RunToolAsync(new() { Cursor = namedPage.NextCursor }, dedicated);
        VerifyPage(namedNext, "B", 1);
        var managedNext = await RunToolAsync(new() { Cursor = managedPage.NextCursor }, exposure.Tool);
        VerifyPage(managedNext, "B", 1);
        Assert.IsNull(managedNext.NextCursor);
        Assert.IsNull(namedNext.NextCursor);
        Assert.IsNull(continuation.NextCursor);
        Assert.IsNull(next.NextCursor);
        VerifyPage(await queries.ExecuteAsync(reference, new() { PageSize = 1 }, null, null, default), "A", 0);
        VerifyPage(await RunToolAsync(new() { PageSize = 1 }), "A", 0);
        CollectionAssert.AreEqual(originalInventory, await InventoryAsync());

        async Task VerifyHistoricalCapturesAsync()
        {
            var genericAgent = await CreateDeferredKnowledgeAgentAsync(services, "generic-store-query", [tool], ct, owner: workspace);
            var managedAgent = await CreateDeferredKnowledgeAgentAsync(services, "managed-store-query", [exposure.Tool!], ct, owner: workspace);
            chatProbe.Query = exactVersion;
            const string prompt = "Read the sealed Store publication.";
            var agent = await RunKnowledgeAgentAsync(factory, genericAgent, prompt, workspace,
                execution: new() { PersistToolResponses = true });
            Assert.Contains(evidence.PublicationId, agent.Status.Response!);
            var runtime = services.GetRequiredService<IRuntimeRunStore>();
            var agentEvents = await runtime.ListEventsExactAsync(agent.ExecutionScopeRef, agent.Id, 0, ct);
            var agentCalls = agentEvents.Where(item => item.Kind == RuntimeRunEventKind.ToolCallCompleted)
                .Select(item => item.ToolCall).OfType<RuntimeToolCall>().ToArray();
            Assert.HasCount(2, agentCalls, string.Join(", ", agent.Status.ToolCalls.Select(call => $"{call.Name}: {call.State} {call.ErrorCode}")));
            Assert.IsTrue(agentCalls.All(call => call.HasResponse));
            var agentModel = agentEvents.Select(item => item.ModelCall).Single(call => call?.HasToolInput == true)!;

            var flows = services.GetRequiredService<FlowService>();
            var flowId = new FlowId("read-store-query");
            var target = new FlowTargetReference(FlowTargetKind.Agent, managedAgent.Name,
                managedAgent.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), ScopeRef: workspace, ResourceUid: managedAgent.Uid);
            await flows.CreateExactAsync(workspace, new(flowId.Value, null, "1.0.0", true, new DirectFlowDefinition(target)), ns, ct);
            await flows.PublishVersionExactAsync(workspace, flowId, "1.0.0", true, ct);
            var flow = await RunFlowAsync(workspace, flowId, prompt, persistResponses: true);
            var flowModel = flow.Events.Where(item => item.Type == FlowRunEventType.ModelCallCompleted)
                .Select(item => item.Payload?.Deserialize<RuntimeModelCall>(JsonSerializerOptions.Web))
                .Single(call => call?.HasToolInput == true)!;
            var flowTools = FlowToolPayloads(flow.Events);
            Assert.HasCount(2, flowTools);
            Assert.IsTrue(flowTools.All(item => item.GetProperty("HasResponse").GetBoolean()));
            var optedOut = await RunFlowAsync(workspace, flowId, prompt, persistResponses: false);
            Assert.HasCount(2, FlowToolPayloads(optedOut.Events));
            Assert.IsTrue(FlowToolPayloads(optedOut.Events).All(item => !item.TryGetProperty("HasResponse", out _)));
            Assert.IsFalse(optedOut.Events.Where(item => item.Type == FlowRunEventType.ModelCallCompleted)
                .Any(item => item.Payload?.Deserialize<RuntimeModelCall>(JsonSerializerOptions.Web)?.HasToolInput == true));

            var paths = agentCalls.Select(call => RawPath("runtime", agent.Id, call.Id, call.InvocationId))
                .Concat(flowTools.Select(item => RawPath("flow", flow.Run.Id,
                    item.GetProperty("ToolCallId").GetString()!, item.GetProperty("InvocationId").GetString()!)))
                .Append($"/api/tool-governance/runtime/{agent.Id}/model-calls/{agentModel.Id:D}/tool-input?scopeRef={Uri.EscapeDataString(workspace.Value)}")
                .Append($"/api/tool-governance/flow/{flow.Run.Id}/model-calls/{flowModel.Id:D}/tool-input?scopeRef={Uri.EscapeDataString(workspace.Value)}").ToArray();
            var authorized = await Task.WhenAll(paths.Select(ReadCaptureAsync));
            Assert.IsTrue(authorized.All(capture => capture.Content.Contains(evidence.PublicationId, StringComparison.Ordinal)));
            Assert.IsTrue(authorized.All(capture => capture.UnavailableParts == 0));
            Assert.IsTrue(authorized.All(capture => !capture.Content.Contains("standalonePageEvidence", StringComparison.Ordinal)));
            var address = new ScopedResourceAddress(workspace, ns, DataSourceResourceKinds.DataSourceQuery, reference.Query.Name);
            var sourceQuery = (await resources.GetExactAsync<DataSourceQueryResource>(address, ct))!;
            var disabled = await resources.PutExactAsync(workspace, sourceQuery.Value with
            {
                Definition = sourceQuery.Value.Definition with { Enabled = false }
            }, sourceQuery.ETag, false, ct);
            var withheld = await Task.WhenAll(paths.Select(ReadCaptureAsync));
            Assert.IsTrue(withheld.All(capture => capture is { UnavailableParts: 1, OriginalLength: 0, Content.Length: 0 }));
            await resources.PutExactAsync(workspace, sourceQuery.Value, disabled.ETag, false, ct);
            CollectionAssert.AreEqual(authorized, await Task.WhenAll(paths.Select(ReadCaptureAsync)));
        }

        async Task<(FlowRun Run, IReadOnlyList<FlowRunEvent> Events)> RunFlowAsync(
            ResourceScopeRef scope, FlowId flow, string input, bool persistResponses)
        {
            using var response = await client.PostAsJsonAsync($"/api/flows/{flow.Value}/runs?scopeRef={Uri.EscapeDataString(scope.Value)}",
                new CreateFlowRunRequest(JsonSerializer.SerializeToElement(input), "1.0.0") { PersistToolResponses = persistResponses }, ct);
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            var run = (await response.Content.ReadFromJsonAsync<FlowRun>(ct))!;
            var runs = services.GetRequiredService<FlowRunService>();
            while (!run.Status.IsTerminal())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
            }
            Assert.AreEqual(FlowRunStatus.Succeeded, run.Status, JsonSerializer.Serialize(run.Error));
            return (run, await runs.ListEventsAsync(run.Scope, run.Id, 0, ct));
        }

        static JsonElement[] FlowToolPayloads(IReadOnlyList<FlowRunEvent> events) =>
            events.Where(item => item.Type == FlowRunEventType.ToolCallCompleted).Select(item => item.Payload!.Value).ToArray();

        string RawPath(string owner, string runId, string callId, string invocationId) =>
            $"/api/tool-governance/{owner}/{runId}/response?scopeRef={Uri.EscapeDataString(workspace.Value)}"
            + $"&toolCallId={Uri.EscapeDataString(callId)}&invocationId={Uri.EscapeDataString(invocationId)}";

        async Task<ToolResponseCapture> ReadCaptureAsync(string path)
        {
            using var response = await client.GetAsync(path, ct);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
            return (await response.Content.ReadFromJsonAsync<ToolResponseCapture>(ct))!;
        }
    }

    private sealed class StoreCaptureProbe : IChatClientResolver, IChatClient
    {
        public DataSourceQueryReference? Query { get; set; }

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var result = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().SingleOrDefault();
            if (result is not null)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(result.Result)))
                { FinishReason = ChatFinishReason.Stop });

            var tool = options!.Tools!.OfType<AIFunctionDeclaration>().Single();
            var arguments = new Dictionary<string, object?> { ["request"] = new { pageSize = 1 } };
            if (tool.JsonSchema.GetProperty("properties").TryGetProperty("query", out _))
                arguments.Add("query", JsonSerializer.SerializeToElement(Query, JsonSerializerOptions.Web));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("read-store", tool.Name, arguments)]))
            { FinishReason = ChatFinishReason.ToolCalls });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
