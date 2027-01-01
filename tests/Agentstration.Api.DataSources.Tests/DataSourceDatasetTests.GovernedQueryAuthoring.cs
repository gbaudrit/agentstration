using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Asc.Abstractions;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;
using Agentstration.Tools.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false, false, QueryArgumentsShape.Wrapped)]
    [DataRow(true, false, QueryArgumentsShape.Wrapped)]
    [DataRow(true, true, QueryArgumentsShape.Wrapped)]
    [DataRow(true, false, QueryArgumentsShape.DoubleWrapped)]
    [DataRow(true, false, QueryArgumentsShape.Flat)]
    public Task InstanceBootstrapPublishesAndRunsKnowledgeQueryOfferThroughAwp(bool retained, bool acquisitionFails,
        QueryArgumentsShape argumentsShape) => RunQueryOfferThroughAwpAsync(retained, acquisitionFails, argumentsShape, invokeDirect: false);

    [TestMethod]
    public Task DirectQueryPresentsOnlyBusinessReferencesToTheModelAndRevalidatesAtDelivery() =>
        RunQueryOfferThroughAwpAsync(false, false, QueryArgumentsShape.Wrapped, invokeDirect: true);

    private static async Task RunQueryOfferThroughAwpAsync(bool retained, bool acquisitionFails,
        QueryArgumentsShape argumentsShape, bool invokeDirect)
    {
        var catalog = Directory.CreateTempSubdirectory("agentstration-knowledge-query-bootstrap-");
        try
        {
            var profile = catalog.CreateSubdirectory("query-knowledge");
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "profile.yaml"), """
                apiVersion: agentstration.io/v1
                kind: BootstrapProfile
                metadata: { name: query-knowledge }
                definition: { displayName: Query Knowledge, targetScope: instance }
                """);
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "10-knowledge.yaml"), """
                apiVersion: agentstration.io/v1
                kind: DataSourceQueryExposure
                metadata: { name: bootstrap-query-source }
                definition: {}
                ---
                apiVersion: agentstration.io/v1
                kind: Knowledge
                metadata: { name: query-knowledge }
                definition:
                  publish: 1.0.0
                  content:
                    displayName: Query Knowledge
                    units:
                      - key: feed
                        description: Published feed
                        required: true
                        requirements: { operations: [{ operation: query }] }
                ---
                apiVersion: agentstration.io/v1
                kind: KnowledgeBinding
                metadata: { name: query-knowledge-local }
                definition:
                  knowledge: { name: query-knowledge }
                  version: 1.0.0
                  policy: { visibility: shared, lifetime: durable, isolation: none }
                  units:
                    - unit: feed
                      dataSource: { name: bootstrap-query-source }
                      operations: [{ operation: query }]
                      useDefaultQueryTool: true
                  toolOffers: [{ unit: feed, operation: { operation: query }, name: query }]
                ---
                apiVersion: agentstration.io/v1
                kind: Agent
                metadata: { name: query-knowledge-agent }
                definition:
                  displayName: Query Knowledge reader
                  instructions: Consult the Knowledge feed.
                  modelProfile: { name: reasoning-default, scopeRef: /instance }
                  runtimeProfile: { name: maf-builtin, scopeRef: /instance }
                  knowledgeRequirements:
                    - key: news
                      required: true
                      binding: { name: query-knowledge-local, scopeRef: /instance }
                      version: 1.0.0
                      operations: [{ unit: feed, name: query }]
                """);
            var model = new QueryOfferProbeModel(retained || invokeDirect, argumentsShape, invokeDirect);
            await using var factory = Factory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Agentstration:Bootstrap:Path", catalog.FullName);
                builder.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost");
                if (retained || invokeDirect) builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
                builder.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(model)));
            });
            await using var worker = await AwpTestWorker.StartAsync(factory);
            await using var acquisitionWorker = invokeDirect ? await AwpTestWorker.StartAsync(factory) : null;
            var services = factory.Services;
            var schema = invokeDirect ? StructuredStorageFixture.Json("""
                {"type":"array","items":{"type":"object","properties":{"title":{"type":"string"}},"required":["title"]}}
                """) : StructuredStorageFixture.Json("""
                {"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"title":{"type":"string"}}}}}}
                """);
            var fixture = await PrepareAsync(services, emptyInput: true, discoverOperation: invokeDirect,
                declareAcquisitionOutput: !invokeDirect,
                operationResult: invokeDirect ? StructuredStorageFixture.Json("""[{"title":"https://example.test/news"}]""")
                    : retained ? StructuredStorageFixture.Json("""{"items":[{"title":"Fresh news"},{"title":"Next news"}]}""") : null,
                operationOutputSchema: schema);
            var desired = Source("bootstrap-query-source", fixture, Empty);
            using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
            using var storageClient = factory.CreateClient();
            SelectConsoleContext(storageClient, Owner);
            await using var storage = retained ? await StructuredStorageFixture.StartAsync(services, storageClient, Owner, false,
                legacyCollections: false) : null;
            var design = storage is null ? null : await storage.AdoptAsync(services, Owner, "knowledge-query-store",
                StructuredStorageFixture.InlineSchema(schema), ["title"], "/items");
            var source = (await services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
            {
                Definition = desired.Definition with
                { Dataset = desired.Definition.Dataset! with { Storage = null, Structured = design, Lifecycle = new() { AllowDirect = !retained } } }
            }, default)).Value;

            var bootstrap = services.GetRequiredService<IBootstrapProfileApiService>();
            var selection = new BootstrapProfileSelection(["query-knowledge"]);
            var actor = fixture.Context.PrincipalId;
            var preview = await bootstrap.PreviewAsync(selection, actor, default);
            Assert.IsTrue(preview.CanApply, string.Join("\n", preview.Resources.Select(item => item.Message)));
            var applied = await bootstrap.ApplyAsync(selection, preview.Digest, actor, default);
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, applied.Definition.Status, applied.Definition.Error);
            Assert.AreEqual(BootstrapResourceDisposition.Create,
                applied.Definition.Resources.Single(item => item.Kind == KnowledgeKinds.Binding).Disposition);

            var replay = await bootstrap.PreviewAsync(selection, actor, default);
            Assert.IsTrue(replay.CanApply, string.Join("\n", replay.Resources.Select(item => item.Message)));
            Assert.IsTrue(replay.Resources.All(item => item.Disposition == BootstrapResourceDisposition.Skip));
            var reapplied = await bootstrap.ApplyAsync(selection, replay.Digest, actor, default);
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, reapplied.Definition.Status, reapplied.Definition.Error);

            var agent = await services.GetRequiredService<IResourceStore>().GetExactAsync<AgentResource>(
                new(Owner, ResourceNamespace.Default, AgentResourceKinds.Agent, "query-knowledge-agent"), default);
            Assert.IsNotNull(agent);
            var acquisitionService = services.GetRequiredService<DataSourceAcquisitionService>();
            Assert.HasCount(0, await acquisitionService.ListAsync(source.Namespace, source.Name, Owner, default));
            if (acquisitionFails)
                storage!.Bindings.Failure = new("sample.rejected", "The fixture rejected the acquisition.")
                { ProviderFailure = AscProviderFailureKind.Rejected };
            var run = await RunKnowledgeAgentAsync(factory, agent.Value, "Read the feed", Owner);
            Assert.AreEqual(ResourceScopeRef.Workspace(fixture.Context.WorkspaceId), run.ExecutionScopeRef);
            if (retained)
            {
                var acquired = (await acquisitionService.ListAsync(source.Namespace, source.Name, Owner, default)).Single();
                var callId = RuntimeToolCallIdentity.FromModelCallId("read-feed");
                var call = run.Status.ToolCalls.Single(item => item.Id == callId.ToString());
                Assert.AreEqual("news_feed_query", call.Name);
                Assert.AreEqual(callId.ToString(), call.Id);
                Assert.AreEqual(acquired.Name, call.AcquisitionId);
                Assert.AreEqual(acquired.FlowRunId, call.AcquisitionFlowRunId);
                Assert.AreEqual(acquisitionFails ? DataSourceAcquisitionState.Failed : DataSourceAcquisitionState.Succeeded,
                    acquired.State, $"{acquired.ErrorCode}: {acquired.ErrorMessage}");
                Assert.AreEqual(acquisitionFails ? RuntimeRunState.Failed : RuntimeRunState.Succeeded, call.State);
                var pages = model.Pages;
                Assert.HasCount(acquisitionFails ? 1 : 2, pages);
                if (acquisitionFails)
                    StringAssert.Contains(pages[0].GetRawText(), "knowledge_acquisition_failed");
                else
                {
                    var handle = pages[0].GetProperty("nextCursor").GetString();
                    Assert.IsNotNull(handle);
                    StringAssert.StartsWith(handle, "p_");
                    Assert.AreEqual(24, handle.Length);
                    Assert.AreEqual(JsonValueKind.Null, pages[1].GetProperty("nextCursor").ValueKind);
                    Assert.IsTrue(pages.All(page => !page.GetRawText().Contains("CfDJ8", StringComparison.Ordinal)));
                    CollectionAssert.AreEquivalent(new[] { "Fresh news", "Next news" },
                        pages.Select(page => page.GetProperty("result").GetProperty("page").GetProperty("documents")[0]
                            .GetProperty("value").GetProperty("title").GetString()).ToArray());
                }
                var events = await services.GetRequiredService<IRuntimeRunStore>().ListEventsExactAsync(run.ExecutionScopeRef, run.Id, 0, default);
                var requested = events.Single(entry => entry.ModelCall?.RequestedToolCallIds.Contains(callId) == true);
                var acquisition = events.Single(entry => entry.Kind == RuntimeRunEventKind.ToolCallAcquisitionStarted);
                var received = events.First(entry => entry.ModelCall?.ReceivedToolCallIds.Contains(callId) == true);
                Assert.IsTrue(requested.Sequence < acquisition.Sequence && acquisition.Sequence < received.Sequence);
                Assert.AreEqual(acquired.FlowRunId, acquisition.ToolCall?.AcquisitionFlowRunId);
                if (!acquisitionFails)
                {
                    _ = await RunKnowledgeAgentAsync(factory, agent.Value, "Read the feed again", Owner);
                    Assert.HasCount(1, await acquisitionService.ListAsync(source.Namespace, source.Name, Owner, default));
                }
                return;
            }
            if (invokeDirect)
            {
                var page = model.Pages.Single().GetProperty("result").GetProperty("page");
                var document = page.GetProperty("documents")[0];
                var handle = document.GetProperty("value").GetProperty("title").GetString()!;
                Assert.StartsWith("[[d:", handle);
                Assert.EndsWith("/title]]", handle);
                Assert.AreEqual(handle, run.Status.Response);
                Assert.DoesNotContain("https://example.test/news", page.GetRawText());
                Assert.DoesNotContain("[[", document.GetProperty("id").GetString()!);
                var delivered = await storageClient.GetFromJsonAsync<RuntimeRun>($"/api/runtime/runs/{run.Id}?scopeRef=/instance");
                Assert.AreEqual("https://example.test/news", delivered!.Status.Response);
            }
            else Assert.AreEqual("news_feed_query", run.Status.Response);

            var query = await services.GetRequiredService<DataSourceQueryService>()
                .EnsureDefaultAsync(Owner, new(source.Name, Owner, source.Namespace), source.Uid, default);
            Assert.IsNotNull(query);
            var exposure = await services.GetRequiredService<DataSourceQueryToolService>().SetExposureAsync(query, false, null, default);
            Assert.IsFalse(exposure.Enabled);
            if (invokeDirect)
            {
                var revoked = await storageClient.GetFromJsonAsync<RuntimeRun>($"/api/runtime/runs/{run.Id}?scopeRef=/instance");
                Assert.AreEqual(RuntimeReferenceDelivery.UnavailableValue, revoked!.Status.Response);
                return;
            }
            var failed = await RunKnowledgeAgentAsync(factory, agent.Value, "Read the feed", Owner, RuntimeRunState.Failed);
            Assert.AreEqual("knowledge_tool_changed", failed.Status.ErrorCode);
            Assert.AreEqual("A reviewed Knowledge Tool contract has changed.", failed.Status.Error);
        }
        finally { catalog.Delete(recursive: true); }
    }

    public enum QueryArgumentsShape { Wrapped, DoubleWrapped, Flat }

    private sealed class QueryOfferProbeModel(bool invokeTool, QueryArgumentsShape argumentsShape, bool echoReference = false) : IChatClientResolver, IChatClient
    {
        public IReadOnlyList<JsonElement> Pages { get; private set; } = [];

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var tools = (options?.Tools ?? []).OfType<AIFunctionDeclaration>().ToArray();
            if (!invokeTool)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Join(", ", tools.Select(tool => tool.Name))))
                { FinishReason = ChatFinishReason.Stop });
            var toolName = tools.Single(tool => tool.Name == "news_feed_query").Name;
            var results = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
                .Select(result => JsonSerializer.SerializeToElement(result.Result)).ToArray();
            if (results.Length > 0)
            {
                if (results.Length == 1 && results[0].TryGetProperty("nextCursor", out var next)
                    && next.ValueKind == JsonValueKind.String)
                    return Call("read-next", new { cursor = next.GetString() });

                Pages = results;
                var answer = echoReference ? results.Single().GetProperty("result").GetProperty("page").GetProperty("documents")[0]
                    .GetProperty("value").GetProperty("title").GetString()! : "Received the Knowledge Tool result";
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer))
                { FinishReason = ChatFinishReason.Stop });
            }
            return Call("read-feed", new { pageSize = 1 });

            Task<ChatResponse> Call(string id, object request)
            {
                var arguments = argumentsShape switch
                {
                    QueryArgumentsShape.Flat => JsonSerializer.SerializeToElement(request).EnumerateObject()
                        .ToDictionary(property => property.Name, property => (object?)property.Value, StringComparer.Ordinal),
                    QueryArgumentsShape.DoubleWrapped => new Dictionary<string, object?> { ["request"] = new { request } },
                    _ => new Dictionary<string, object?> { ["request"] = request }
                };
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent(id, toolName, arguments)]))
                { FinishReason = ChatFinishReason.ToolCalls });
            }
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    [TestMethod]
    public async Task DirectQueryPaginatesTheSameAcquisitionAndExposesOnlyItsProjectedContract()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var schema = StructuredStorageFixture.Json("""
            {"type":"array","items":{"type":"object","properties":{
               "title":{"type":"string"},"score":{"type":"integer"},"privateNote":{"type":"string"}
            },"required":["title","score","privateNote"]}}
            """);
        var records = StructuredStorageFixture.Json("""
            [{"title":"First","score":1,"privateNote":"a"},{"title":"Second","score":2,"privateNote":"b"}]
            """);
        var fixture = await PrepareAsync(factory.Services, emptyInput: true, operationResult: records,
            declareAcquisitionOutput: false, operationOutputSchema: schema);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var desired = Source("direct-query-source", fixture, Empty);
        var source = (await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
        {
            Definition = desired.Definition with
            { Dataset = desired.Definition.Dataset! with { Storage = null, Lifecycle = new() { AllowDirect = true } } }
        }, default)).Value;
        var queries = factory.Services.GetRequiredService<DataSourceQueryService>();
        var sourceReference = new ResourceReference(source.Name, Owner, source.Namespace);
        var defaultQuery = await queries.EnsureDefaultAsync(Owner, sourceReference, source.Uid, default);
        Assert.IsNotNull(defaultQuery);
        Assert.AreEqual("get", defaultQuery.Definition.DisplayName);
        Assert.IsTrue(defaultQuery.Definition.Selection.Direct);
        Assert.IsTrue(defaultQuery.Definition.Fields!.All(value => value.Return && value.Filter && value.Sort));

        var definition = defaultQuery.Definition with
        {
            DisplayName = "Titles",
            Fields = [new("title", Filter: true), new("score", Return: false, Sort: true)]
        };
        var contextScopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        using (contextScopes.PushInstance(fixture.Context with
        {
            Restriction = new(Guid.NewGuid(), fixture.Context.WorkspaceId, new HashSet<string> { AuthorizationPermissions.RunsRead })
        }))
        {
            await queries.PreviewAsync(new(definition), default);
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => queries.PreviewAsync(new(definition, new()), default));
        }
        var draft = await queries.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = Owner,
            Kind = DataSourceResourceKinds.DataSourceQuery,
            Metadata = new() { Name = "only-titles" },
            Definition = definition
        }, default);
        await queries.PublishAsync(Owner, draft.Value.Namespace, draft.Value.Name, "1.0.0", draft.ETag, default);
        var reference = new DataSourceQueryReference { Query = new("only-titles", Owner, draft.Value.Namespace), QueryUid = draft.Value.Uid };
        var first = await queries.ExecuteAsync(reference, new() { PageSize = 1, Orderby = [new("score", "desc")] }, null, null, default);
        Assert.AreEqual("Second", first.Result.Page.Documents.Single().Value.GetProperty("title").GetString());
        Assert.HasCount(1, first.Result.Page.Documents[0].Value.EnumerateObject().ToArray());
        Assert.IsNotNull(first.NextCursor);
        var next = await queries.ExecuteAsync(reference, new() { Cursor = first.NextCursor }, null, null, default);
        Assert.AreEqual(first.Result.AcquisitionUid, next.Result.AcquisitionUid);
        Assert.AreEqual("First", next.Result.Page.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsNull(next.NextCursor);
        var tools = factory.Services.GetRequiredService<DataSourceQueryToolService>();
        var toolSets = factory.Services.GetRequiredService<ToolSetService>();
        var exposure = await tools.SetExposureAsync(draft.Value, true, null, default);
        Assert.IsNotNull(exposure.Tool);
        var tool = (await factory.Services.GetRequiredService<IResourceStore>().GetExactAsync<ToolResource>(
            new(Owner, draft.Value.Namespace, ToolResourceKinds.Tool, exposure.Tool.Name), default))!.Value;
        Assert.AreEqual(tool.Definition.DisplayName, exposure.ToolDisplayName);
        Assert.IsNotNull(first.Result.DirectPageEvidence);
        Assert.DoesNotContain(first.Result.DirectPageEvidence, JsonSerializer.Serialize(first));
        Assert.DoesNotContain(first.Result.DirectPageEvidence, first.ToString());
        var authority = factory.Services.GetRequiredService<IRuntimeDirectQueryAuthority>();
        var provider = tool.Definition.Provider;
        Assert.IsNotNull(provider);
        var currentProvider = (await factory.Services.GetRequiredService<IResourceStore>().GetExactAsync<ToolProviderResource>(
            new(provider.ScopeRef!.Value, provider.Namespace!.Value, ToolResourceKinds.ToolProvider, provider.Name), default))!.Value;
        var sourceTool = new RuntimeQuerySourceTool(Owner, tool.Namespace, tool.Name, tool.Uid, tool.Generation,
            currentProvider.Uid, currentProvider.Generation);
        var evidence = new RuntimeDirectQueryRead(fixture.Context.TenantId, fixture.Context.WorkspaceId,
            fixture.Context.PrincipalId, Owner, JsonSerializer.Serialize(first.Query, JsonSerializerOptions.Web),
            first.QueryVersionUid, first.DefinitionDigest, first.ContractDigest, first.Result.AcquisitionId,
            first.Result.AcquisitionUid, first.Result.PublicationId, first.Result.DirectPageEvidence);
        var authorized = await authority.ReadAsync(evidence, sourceTool, default);
        Assert.IsNotNull(authorized);
        Assert.DoesNotContain("Second", authorized.ToString());
        Assert.AreEqual("Second", authorized.Documents[0].GetProperty("value").GetProperty("title").GetString());
        Assert.IsFalse(authorized.Documents[0].GetProperty("value").TryGetProperty("privateNote", out _));
        Assert.IsNull(await authority.ReadAsync(evidence with { AcquisitionUid = Guid.NewGuid() }, sourceTool, default));
        Assert.IsNull(await authority.ReadAsync(evidence with { Principal = Guid.NewGuid() }, sourceTool, default));
        Assert.IsNull(await authority.ReadAsync(evidence, sourceTool with { Uid = Guid.NewGuid() }, default));
        Assert.IsNull(await authority.ReadAsync(evidence, sourceTool with { ProviderUid = Guid.NewGuid() }, default));
        var policies = factory.Services.GetRequiredService<IResourceAccessPolicyService>();
        var descendant = ResourceScopeRef.Workspace(fixture.Context.WorkspaceId);
        var toolIdentity = new ResourceAccessIdentity(tool.Uid, Owner, tool.Namespace, tool.Kind);
        Assert.IsFalse((await policies.EvaluateAsync(toolIdentity, descendant, ResourceAccessAction.Use, default)).Allowed);
        var queryIdentity = new ResourceAccessIdentity(draft.Value.Uid, Owner, draft.Value.Namespace, draft.Value.Kind);
        var grant = await policies.PutAsync(new(queryIdentity,
            [new(descendant, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, default);
        Assert.IsTrue((await policies.EvaluateAsync(toolIdentity, descendant, ResourceAccessAction.Use, default)).Allowed);
        await policies.DeleteAsync(draft.Value.Uid, grant.ETag, default);
        Assert.IsFalse((await policies.EvaluateAsync(toolIdentity, descendant, ResourceAccessAction.Use, default)).Allowed);
        var toolSchema = tool.Definition.Schema!;
        Assert.IsFalse(toolSchema.Input.GetProperty("properties").GetProperty("request").GetProperty("properties").TryGetProperty("acquisitionId", out _));
        Assert.AreEqual("title", toolSchema.Output!.Value.GetProperty("properties").GetProperty("result").GetProperty("properties")
            .GetProperty("page").GetProperty("properties").GetProperty("documents").GetProperty("items").GetProperty("properties")
            .GetProperty("value").GetProperty("properties").EnumerateObject().Single().Name);
        using var invocation = await client.PostAsJsonAsync($"/api/tools/{exposure.Tool.Name}/run?scopeRef=/instance",
            new RunToolRequest(StructuredStorageFixture.Json("""{"request":{"orderby":[{"field":"score","direction":"desc"}]}}"""), ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.OK, invocation.StatusCode, await invocation.Content.ReadAsStringAsync());

        var disabled = await tools.SetExposureAsync(draft.Value, false, null, default);
        Assert.IsFalse(disabled.Enabled);
        Assert.IsNull(await authority.ReadAsync(evidence, sourceTool, default));
        using var rejected = await client.PostAsJsonAsync($"/api/tools/{exposure.Tool.Name}/run?scopeRef=/instance",
            new RunToolRequest(Empty, ToolRunMode.Execute));
        Assert.IsFalse(rejected.IsSuccessStatusCode);
        Assert.IsTrue((await queries.GetAsync(Owner, draft.Value.Namespace, draft.Value.Name, default)).Value.Definition.Enabled);
        var reenabled = await tools.SetExposureAsync(draft.Value, true, null, default);
        Assert.AreEqual(exposure.Tool, reenabled.Tool);
        Assert.IsTrue(reenabled.Enabled);
        var revisedDraft = await queries.UpdateAsync(Owner, draft.Value.Namespace, draft.Value.Name, definition with
        { Fields = [new("title", Filter: true), new("score", Sort: true)] }, draft.ETag, default);
        var revised = await queries.PublishAsync(Owner, draft.Value.Namespace, draft.Value.Name, "2.0.0", revisedDraft.ETag, default);
        Assert.AreNotEqual(exposure.ContractDigest, revised.ContractDigest);
        Assert.AreEqual(exposure.ContractDigest, (await tools.ExposureAsync(draft.Value, default)).ContractDigest);
        var retained = await RunNamedQueryToolAsync(client, exposure.Tool);
        Assert.AreEqual("1.0.0", retained.Query.Version);
        var retainedPublication = SystemGraphIds.Publication(draft.Value.Uid, "1.0.0");
        var graph = (await client.GetFromJsonAsync<SystemGraphPage>("/api/system-graph?root=" + Uri.EscapeDataString(retainedPublication)))!;
        var dependency = graph.Relations.Single(edge => edge.Target == retainedPublication && edge.SourceField == "definition.bindings/query");
        Assert.AreEqual("latest-compatible-at", dependency.Resolution);
        Assert.AreEqual("compatible-dynamic-no-republication", dependency.Assessment);
        var exposurePath = $"/api/datasourcequeries/{draft.Value.Name}/exposure?scopeRef=/instance";
        using var adoption = await client.PutAsJsonAsync(exposurePath, new DataSourceQueryExposureRequest(true, UpdateToLatest: true));
        Assert.AreEqual(HttpStatusCode.OK, adoption.StatusCode, await adoption.Content.ReadAsStringAsync());
        var updatedTool = (await adoption.Content.ReadFromJsonAsync<DataSourceQueryExposure>())!;
        Assert.AreEqual(revised.ContractDigest, updatedTool.ContractDigest);
        Assert.AreNotEqual(exposure.Tool, updatedTool.Tool);

        var operation = new BootstrapResourceOperationContext("knowledge-query", ".", BootstrapProfileScope.Instance);
        var handlers = factory.Services.GetServices<IBootstrapResourceHandler>().ToDictionary(handler => handler.Kind);
        var knowledge = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Knowledge,
            Metadata = new() { Name = "query-knowledge" },
            Definition = StructuredStorageFixture.Json("""
                {"publish":"1.0.0","content":{"displayName":"Query Knowledge","units":[
                  {"key":"titles","description":"Feed titles","required":true,"requirements":{"operations":[{"operation":"query"}]}}]}}
                """)
        };
        var binding = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Binding,
            Metadata = new() { Name = "query-knowledge-local" },
            Definition = StructuredStorageFixture.Json("""
                {"knowledge":{"name":"query-knowledge"},"version":"1.0.0",
                  "policy":{"visibility":"shared","lifetime":"durable","isolation":"none"},
                  "units":[{"unit":"titles","dataSource":{"name":"direct-query-source"},
                            "operations":[{"operation":"query"}],"useDefaultQueryTool":true}],
                  "toolOffers":[{"unit":"titles","operation":{"operation":"query"},"name":"query"}]}
                """)
        };
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handlers[knowledge.Kind].ApplyAsync(knowledge, operation, default));
        var bindingHandler = handlers[binding.Kind];
        var planning = new BootstrapPlanningContext();
        var missing = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            bindingHandler.PlanAsync(binding, operation, planning, default));
        Assert.AreEqual("bootstrap_knowledge_binding_default_query_tool_unavailable", missing.Message);
        planning.Register("DataSourceQueryExposure", source.Name, source.Namespace.Value);
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await bindingHandler.PlanAsync(binding, operation, planning, default)).Disposition);
        var defaultTool = await tools.SetExposureAsync(defaultQuery, true, null, default);
        var other = (await factory.Services.GetRequiredService<IResourceStore>().GetExactAsync<ToolResource>(
            new(Owner, draft.Value.Namespace, ToolResourceKinds.Tool, defaultTool.Tool!.Name), default))!.Value;
        Assert.AreEqual(provider, other.Definition.Provider);
        Assert.IsNull(await authority.ReadAsync(evidence, sourceTool with
        { Name = other.Name, Uid = other.Uid, Generation = other.Generation }, default));
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await bindingHandler.ApplyAsync(binding, operation, default));
        var bound = (await factory.Services.GetRequiredService<IResourceStore>().GetExactAsync<KnowledgeBindingResource>(
            new(Owner, ResourceNamespace.Default, KnowledgeKinds.Binding, binding.Metadata.Name), default))!.Value;
        Assert.AreEqual(defaultTool.Tool, bound.Definition.Units.Single().PublishedQueryTool);
        Assert.AreNotEqual(updatedTool.Tool, bound.Definition.Units.Single().PublishedQueryTool);
        Assert.AreEqual("query", bound.ToolOfferPublications.Single().Operations.Single().Name);
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await bindingHandler.ApplyAsync(binding, operation, default));

        var setPath = $"/api/datasourcequeries/tools/set?scopeRef=/instance&sourceUid={source.Uid}";
        var set = (await client.GetFromJsonAsync<ResourceReference>(setPath))!;
        var shared = (await toolSets.GetExactAsync(Owner, source.Namespace, set.Name, default))!.Value;
        var sharedVersion = (await toolSets.GetVersionExactAsync(Owner, source.Namespace, set.Name, shared.Definition.Version, default))!.Value;
        CollectionAssert.AreEquivalent(new[] { updatedTool.Tool!.Name, defaultTool.Tool!.Name },
            sharedVersion.Members.Select(member => member.ToolName).ToArray());
        using var sync = await client.PutAsync(setPath, null);
        Assert.AreEqual(HttpStatusCode.OK, sync.StatusCode, await sync.Content.ReadAsStringAsync());
        Assert.AreEqual(shared.Generation, (await toolSets.GetExactAsync(Owner, source.Namespace, set.Name, default))!.Value.Generation);

        await tools.SetExposureAsync(draft.Value, false, null, default);
        var current = (await toolSets.GetExactAsync(Owner, source.Namespace, set.Name, default))!.Value;
        Assert.AreEqual(defaultTool.Tool, current.Definition.Members.Single().Tool);
        Assert.AreNotEqual(shared.Definition.Version, current.Definition.Version);
        await tools.SetExposureAsync(defaultQuery, false, null, default);
        var inactive = (await toolSets.GetExactAsync(Owner, source.Namespace, set.Name, default))!.Value;
        Assert.IsFalse(inactive.Definition.Enabled);
        Assert.IsEmpty(inactive.Definition.Members);
        Assert.HasCount(2, (await toolSets.GetVersionExactAsync(Owner, source.Namespace, set.Name, shared.Definition.Version, default))!.Value.Members);

        // An independently published relay retains its own grant when only Query Use is withdrawn.
        var independent = await tools.PublishAsync(reference, new("retained-titles", "Retained titles", "1.0.0"), default);
        var relay = (await factory.Services.GetRequiredService<IResourceStore>().GetExactAsync<ToolResource>(
            new(Owner, draft.Value.Namespace, ToolResourceKinds.Tool, independent.Name), default))!.Value;
        var relayIdentity = new ResourceAccessIdentity(relay.Uid, Owner, relay.Namespace, relay.Kind);
        _ = await policies.PutAsync(new(relayIdentity,
            [new(descendant, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, default);
        var queryGrant = await policies.PutAsync(new(queryIdentity,
            [new(descendant, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, default);
        using (contextScopes.Push(fixture.Context))
            await tools.ValidateRetainedUseAsync(relay, source, default);
        _ = await policies.PutAsync(new(queryIdentity, [new(descendant, [ResourceAccessAction.Discover])]), queryGrant.ETag, default);
        Assert.IsTrue((await policies.EvaluateAsync(relayIdentity, descendant, ResourceAccessAction.Use, default)).Allowed);
        using (contextScopes.Push(fixture.Context))
        {
            var denied = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => tools.ValidateRetainedUseAsync(relay, source, default));
            Assert.AreEqual("data_source_query_access_denied", denied.Code);
        }
    }

    [TestMethod]
    public async Task StructuredQueryDraftUsesTheMaterializedSchemaAndPreviewsAnExactAcquisition()
    {
        StructuredStorageFixture.RequirePostgreSql();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
        var sourceSchema = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""
            {"type":"object","properties":{"dataset":{"type":"string"}}}
            """));
        var design = await storage.AdoptAsync(factory.Services, Owner, "authoring-space", sourceSchema, ["dataset"]);
        var desired = Source("authoring-source", fixture, JsonSerializer.SerializeToElement(new { dataset = "RSS title" }));
        var source = (await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
        {
            Definition = desired.Definition with { Dataset = desired.Definition.Dataset! with { Storage = null, Structured = design } }
        }, default)).Value;
        var queries = factory.Services.GetRequiredService<DataSourceQueryService>();
        var reference = new ResourceReference(source.Name, Owner, source.Namespace);
        var schema = await queries.DescribeRecordSchemaAsync(reference, source.Uid, Owner, default);
        Assert.IsTrue(schema.GetProperty("properties").TryGetProperty("dataset", out _));
        var handler = factory.Services.GetServices<IBootstrapResourceHandler>().Single(value => value.Kind == "DataSourceQueryExposure");
        var declaration = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = handler.Kind,
            Metadata = new() { Name = source.Name, Namespace = source.Namespace },
            Definition = Empty
        };
        var operation = new BootstrapResourceOperationContext("query-authoring", ".", BootstrapProfileScope.Instance)
        { ActorPrincipalId = fixture.Context.PrincipalId };
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await handler.PlanAsync(declaration, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(declaration, operation, default));
        var managed = (await queries.GetAsync(Owner, source.Namespace, DataSourceQueryService.DefaultName(source.Uid), default)).Value;
        var tools = factory.Services.GetRequiredService<DataSourceQueryToolService>();
        var exposure = await tools.ExposureAsync(managed, default);
        Assert.IsTrue(exposure.Enabled);
        Assert.IsNotNull(exposure.Tool);
        Assert.IsNotNull(await tools.GetToolSetAsync(Owner, source.Uid, default));
        Assert.AreEqual(BootstrapResourceDisposition.Skip, (await handler.PlanAsync(declaration, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(declaration, operation, default));
        var acquired = await AcquireAsync(client, source.Name);
        var preview = await queries.PreviewAsync(new(managed.Definition with
        {
            DisplayName = "Titles",
            Fields = [new("dataset", Filter: true, Sort: true)]
        }, new() { AcquisitionId = acquired.Name }), default);
        Assert.AreEqual(acquired.Uid, preview.Result!.AcquisitionUid);
        Assert.AreEqual("RSS title", preview.Result.Page.Documents.Single().Value.GetProperty("dataset").GetString());
        Assert.HasCount(1, preview.Result.Page.Documents.Single().Value.EnumerateObject().ToArray());
        Assert.AreEqual("dataset", preview.EffectiveQuery.GetProperty("$select").GetString());
        Assert.IsNull(preview.Result.NextCursor);
    }
}
