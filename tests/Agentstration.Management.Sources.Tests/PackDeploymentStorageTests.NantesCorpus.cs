using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Security.Contracts;
using Agentstration.Stores;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private static readonly ResourceNamespace NantesNamespace = ResourceNamespace.Parse("agentstration.nantes");
    private static readonly JsonElement EmptyCorpusInput = JsonSerializer.SerializeToElement(new { });

    private async Task AssertNantesCorporaAsync(IServiceProvider native, RequestContext readerA, RequestContext readerB,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        token = deadline.Token;
        var fixture = native.GetRequiredService<NantesCorpusFixture>();
        var scopes = native.GetRequiredService<IRequestContextScopeFactory>();
        var projections = native.GetRequiredService<KnowledgeProjectionService>();
        var publishers = await CreateNantesWorkspaceActorsAsync(native, readerA.TenantId, readerA.WorkspaceId, readerB.WorkspaceId,
            "publisher", [AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.ResourcesWrite,
                AuthorizationPermissions.RunsRead, AuthorizationPermissions.RunsExecute, AuthorizationPermissions.ArtifactsInspect,
                AuthorizationPermissions.ArtifactsReadContent, AuthorizationPermissions.ArtifactsWrite], token);
        var a = await ReadNantesCorpusAsync(native, publishers.A, readerA, fixture.AddWorkspace(readerA.WorkspaceId, "A"), token);
        var b = await ReadNantesCorpusAsync(native, publishers.B, readerB, fixture.AddWorkspace(readerB.WorkspaceId, "B"), token);
        Assert.AreNotEqual(a.Uid, b.Uid);
        foreach (var (reader, foreign) in new[] { (readerA, b), (readerB, a) })
        {
            using var caller = scopes.Push(reader);
            var failure = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
                projections.GetAsync(foreign.Name, NantesNamespace, token));
            Assert.AreEqual("knowledge_projection_not_found", failure.Code);
        }
    }

    private async Task<KnowledgeProjectionResource> ReadNantesCorpusAsync(IServiceProvider native, RequestContext publisher, RequestContext reader,
        NantesCorpusChat model, CancellationToken token)
    {
        const string corpus = "nantes-classified-records";
        const string rss = "rss-2-0-actualites";
        const string alertsSource = "nantes-metropole-alertes";
        var owner = ResourceScopeRef.Workspace(reader.WorkspaceId);
        var scopes = native.GetRequiredService<IRequestContextScopeFactory>();
        using var publisherScope = scopes.Push(publisher);
        var acquisitions = native.GetRequiredService<DataSourceAcquisitionService>();
        var documents = native.GetRequiredService<DataSourceDocumentAccessService>();
        var projections = native.GetRequiredService<KnowledgeProjectionService>();
        var stores = native.GetRequiredService<StoreService>();
        var deployedStore = (await stores.GetAsync(owner, NantesNamespace, corpus, token)).Value;
        Assert.AreEqual(ResourceManagementAuthorityKind.PackInstallation, deployedStore.Governance.ManagedBy?.Kind);
        var news = await AcquireAsync(rss, "news");
        var alerts = await AcquireAsync(alertsSource, "alerts");
        var originals = new Dictionary<(string Source, string Id), (string Revision, JsonElement Value)>();
        await ReadOriginalsAsync(news, "actualites");
        await ReadOriginalsAsync(alerts, "alertes");
        var completed = await ProjectAsync(news, alerts, "initial-corpus");
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, completed.State, $"{completed.ErrorCode}: {completed.ErrorMessage}");
        await AssertPromotedAsync(completed.ProducerPublicationPending, corpus);
        CollectionAssert.AreEquivalent(new[] { news.Uid, alerts.Uid }, completed.Inputs.Select(input => input.AcquisitionUid).ToArray());
        Assert.AreEqual(originals.Count, model.Classified.Count);
        var publishedStore = (await stores.GetAsync(owner, NantesNamespace, corpus, token)).Value;
        AssertSameStore(publishedStore);
        var receipt = publishedStore.Producers.Single().Publication;
        Assert.IsNotNull(receipt);
        Assert.AreEqual(completed.Uid, receipt.ExecutionUid);

        model.RejectNews = true;
        var replacement = await AcquireAsync(rss, "replacement-news");
        Assert.AreNotEqual(news.Uid, replacement.Uid);
        var rejected = await ProjectAsync(replacement, alerts, "invalid-corpus");
        Assert.AreEqual(KnowledgeProjectionState.Failed, rejected.State, $"{rejected.ErrorCode}: {rejected.ErrorMessage}");
        Assert.AreEqual(KnowledgeProjectionStage.Projection, rejected.FailureStage);
        Assert.IsNull(rejected.SnapshotName);
        Assert.IsTrue(rejected.Inputs.Any(input => input.AcquisitionUid == replacement.Uid));
        Assert.IsTrue(model.RejectedResponses > 0);
        var retainedStore = (await stores.GetAsync(owner, NantesNamespace, corpus, token)).Value;
        AssertSameStore(retainedStore);
        var retained = retainedStore.Producers.Single().Publication;
        Assert.IsNotNull(retained);
        Assert.AreEqual(receipt.ExecutionUid, retained.ExecutionUid);
        Assert.AreEqual(receipt.Reference, retained.Reference);
        Assert.AreEqual(receipt.Digest, retained.Digest);

        var binding = new ScopedResourceAddress(owner, NantesNamespace, KnowledgeKinds.Binding, "nantes-metropole-knowledge-local");
        var knowledge = await native.GetRequiredService<KnowledgeInstanceService>().ResolveManualAsync(binding,
            idempotencyKey: null, adoptChanges: false, token);
        Assert.AreEqual(owner, knowledge.ScopeRef);
        Assert.AreEqual(ProvisioningState.Succeeded, knowledge.Status.ProvisioningState);
        using var readerScope = scopes.Push(reader);
        Assert.IsFalse(await native.GetRequiredService<IAuthorizationService>().HasPermissionAsync(
            reader, AuthorizationPermissions.ResourcesWrite, token));
        var resources = native.GetRequiredService<IResourceStore>();
        var agent = await resources.GetExactAsync<AgentResource>(new(owner, NantesNamespace, AgentResourceKinds.Agent,
            "nantes-corpus-classe"), token);
        Assert.IsNotNull(agent);
        var classifiedBeforeRead = model.Classified.Count;
        var runs = native.GetRequiredService<RuntimeRunService>();
        var run = (await runs.CreateAsync(RuntimeRunScope.Workspace(reader.TenantId, new(reader.WorkspaceId), reader.PrincipalId),
            new(agent.Value.Name, agent.Value.Generation) { Namespace = NantesNamespace, ScopeRef = owner, ResourceUid = agent.Value.Uid },
            new() { Messages = [new(RuntimeMessageRole.User, "Quels contenus ont été classés ?")] },
            new() { Streaming = RuntimeStreamingMode.Disabled }, RuntimeRunOrigin.Api, "nantes-qualification", token)).Value;
        var runStore = native.GetRequiredService<IRuntimeRunStore>();
        while (!run.Status.State.IsTerminal())
        {
            await Task.Delay(35, token);
            run = (await runStore.GetExactAsync(owner, run.Id, token))!.Value;
        }
        Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, JsonSerializer.Serialize(run.Status));
        Assert.AreEqual("nantes_corpus_query", run.Status.ToolCalls.Single().Name);
        Assert.AreEqual(classifiedBeforeRead, model.Classified.Count);

        Assert.AreEqual(JsonValueKind.Object, model.CorpusResult.ValueKind, model.CorpusResult.ToString());
        var rows = model.CorpusResult.GetProperty("documents").EnumerateArray().ToArray();
        Assert.HasCount(originals.Count, rows);
        Assert.AreEqual(rows.Length, rows.Select(row => row.GetProperty("Id").GetGuid()).Distinct().Count());
        var classificationRuns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var source = row.GetProperty("source").GetString()!;
            var acquisition = source == "actualites" ? news : alerts;
            var provenance = row.GetProperty("provenance");
            var id = provenance.GetProperty("documentId").GetString()!;
            Assert.IsTrue(originals.Remove((source, id), out var original), $"Unexpected {source} document {id}.");
            Assert.IsTrue(JsonElement.DeepEquals(original.Value, row.GetProperty("original")));
            var title = original.Value.GetProperty(source == "actualites" ? "title" : "titre").GetString();
            StringAssert.StartsWith(title, $"{model.Label} ");
            Assert.AreEqual(original.Revision, provenance.GetProperty("revision").GetString());
            Assert.AreEqual(acquisition.Name, provenance.GetProperty("acquisitionId").GetString());
            Assert.AreEqual(acquisition.Uid, provenance.GetProperty("acquisitionUid").GetGuid());
            Assert.AreEqual(acquisition.StructuredReceipt!.PublicationId, provenance.GetProperty("publicationId").GetString());
            var classificationRun = provenance.GetProperty("classifierRunId").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(classificationRun));
            Assert.IsTrue(classificationRuns.Add(classificationRun));
            Assert.AreEqual(source == "actualites" ? "vie-locale" : "mobilite",
                row.GetProperty("classification").GetProperty("categorie").GetString());
        }
        Assert.IsEmpty(originals);
        TestContext.WriteLine($"Nantes {model.Label}: RSS and alerts sealed, {rows.Length} records classified and read by the Agent. "
            + $"Failed replacement {rejected.Uid} retained corpus {receipt.Reference}.");
        return completed;

        async Task<DataSourceAcquisitionResource> AcquireAsync(string name, string key)
        {
            var acquisition = (await acquisitions.StartAsync(NantesNamespace, name, owner, EmptyCorpusInput,
                correlationId: null, idempotencyKey: key, token)).Value;
            while (acquisition.State is DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running
                or DataSourceAcquisitionState.WaitingForChild or DataSourceAcquisitionState.WaitingForInput)
            {
                using (scopes.PushSystem()) await acquisitions.RecoverPendingAsync(token);
                acquisition = (await acquisitions.GetAsync(NantesNamespace, acquisition.Name, token)).Value;
                await Task.Delay(100, token);
            }
            Assert.AreEqual(DataSourceAcquisitionState.Succeeded, acquisition.State,
                $"{name}: {acquisition.ErrorCode}: {acquisition.ErrorMessage}");
            Assert.IsNotNull(acquisition.StructuredReceipt);
            if (acquisition.ProducerPublicationPending)
            {
                using (scopes.PushSystem()) await acquisitions.RecoverPendingAsync(token);
                acquisition = (await acquisitions.GetAsync(NantesNamespace, acquisition.Name, token)).Value;
            }
            await AssertPromotedAsync(acquisition.ProducerPublicationPending, name);
            return acquisition;
        }

        async Task ReadOriginalsAsync(DataSourceAcquisitionResource acquisition, string source)
        {
            var selection = (await documents.DescribeAsync(NantesNamespace, acquisition.Name, token)).Selection;
            var page = await documents.QueryAsync(selection,
                new() { Profile = selection.Contract.Profile, PageSize = 10, Query = EmptyCorpusInput }, token);
            Assert.HasCount(NantesCorpusFixture.SourceRecordCount, page.Page.Documents);
            foreach (var document in page.Page.Documents)
                originals.Add((source, document.Id), (document.Revision, document.Value.Clone()));
        }

        async Task<KnowledgeProjectionResource> ProjectAsync(DataSourceAcquisitionResource selectedNews,
            DataSourceAcquisitionResource selectedAlerts, string key)
        {
            var accepted = (await projections.AdmitAsync(new(corpus, NantesNamespace, owner), new()
            {
                IdempotencyKey = key,
                AcquisitionIds = new Dictionary<string, string>
                {
                    ["news"] = selectedNews.Name,
                    ["alerts"] = selectedAlerts.Name
                }
            }, token)).Value;
            using (scopes.PushSystem()) await projections.RecoverPendingAsync(token);
            var result = (await projections.GetAsync(accepted.Name, NantesNamespace, token)).Value;
            if (result.ProducerPublicationPending)
            {
                using (scopes.PushSystem()) await projections.RecoverPendingAsync(token);
                result = (await projections.GetAsync(accepted.Name, NantesNamespace, token)).Value;
            }
            return result;
        }

        async Task AssertPromotedAsync(bool pending, string producer)
        {
            if (!pending) return;
            var events = await native.GetRequiredService<ISecurityAuditStore>().ListLatestAsync(200, token);
            var reasons = events
                .Where(entry => entry.WorkspaceId == publisher.WorkspaceId && entry.ActorPrincipalId == publisher.PrincipalId
                    && entry.Action == SecurityAuditActions.ManagedResourceMutationDenied)
                .Select(entry => entry.ReasonCode)
                .Distinct(StringComparer.Ordinal);
            Assert.Fail($"{producer} did not promote the Store publication after recovery. Denied mutations: {string.Join(", ", reasons)}.");
        }

        void AssertSameStore(StoreResource current)
        {
            Assert.AreEqual(deployedStore.Uid, current.Uid);
            Assert.AreEqual(deployedStore.Generation, current.Generation);
            Assert.AreEqual(deployedStore.Governance, current.Governance);
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(deployedStore.Definition),
                JsonSerializer.SerializeToElement(current.Definition)));
        }
    }

    private sealed class NantesCorpusFixture(ICurrentRequestContext context) : IChatClientResolver, IHttpContentFetcher
    {
        internal const int SourceRecordCount = 2;
        private readonly ConcurrentDictionary<Guid, (NantesCorpusChat Chat, IReadOnlySet<string> ModelNames)> workspaces = new();
        private Uri? openApiEndpoint;
        private AepManifest? openApiManifest;

        internal NantesCorpusChat AddWorkspace(Guid id, string label, IReadOnlyList<string>? modelNames = null)
        {
            var model = new NantesCorpusChat(label);
            var allowed = (modelNames ?? ["nantes-json-classifier", "nantes-tool-chat"]).ToHashSet(StringComparer.Ordinal);
            Assert.IsTrue(workspaces.TryAdd(id, (model, allowed)));
            return model;
        }

        internal void RegisterOpenApi(Uri endpoint, AepManifest manifest) =>
            (openApiEndpoint, openApiManifest) = (endpoint, manifest);

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            throw new AssertFailedException($"Nantes model {modelProfileName} must resolve in its exact Workspace.");

        public ValueTask<IChatClient> ResolveAsync(ResourceScopeRef scope, ResourceNamespace @namespace, string modelProfileName,
            CancellationToken cancellationToken = default)
        {
            Assert.AreEqual(NantesNamespace, @namespace);
            Assert.AreEqual(ResourceScopeKind.Workspace, scope.Kind);
            var workspace = workspaces[scope.TargetId!.Value];
            Assert.IsTrue(workspace.ModelNames.Contains(modelProfileName), modelProfileName);
            return ValueTask.FromResult<IChatClient>(workspace.Chat);
        }

        public Task<HttpFetchResult> FetchAsync(HttpFetchRequest request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("news.google.com", request.Url.Host);
            Assert.AreEqual("/rss/search", request.Url.AbsolutePath);
            var label = workspaces[context.Current.WorkspaceId].Chat.Label;
            var feed = RssTransformationTestData.Feed(SourceRecordCount).Replace("Item ", $"{label} Item ", StringComparison.Ordinal);
            return Task.FromResult(new HttpFetchResult(request.Url, "nantes.rss", "application/rss+xml", Encoding.UTF8.GetBytes(feed)));
        }

        internal async Task<HttpResponseMessage?> RespondAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (openApiEndpoint is null || request.RequestUri?.Authority != openApiEndpoint.Authority)
                return null;
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == AepProtocol.DiscoveryPath)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(openApiManifest, options: AepProtocol.JsonOptions) };
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual(AepConnectedServiceAcquisitionProtocol.Path, request.RequestUri.AbsolutePath);
            var input = await request.Content!.ReadFromJsonAsync<AepConnectedServiceAcquisitionRequest>(AepProtocol.JsonOptions, token);
            Assert.IsNotNull(input);
            Assert.AreEqual("openapi-operation", input.OperationTypeId);
            Assert.IsTrue(string.Equals("GET", input.Definition.GetProperty("method").GetString(), StringComparison.OrdinalIgnoreCase));
            Assert.AreEqual("getRecords", input.Definition.GetProperty("operationId").GetString());
            Assert.AreEqual("244400404_alertes-notifications-nantes-metropole",
                input.Parameters.GetProperty("path").GetProperty("dataset_id").GetString());
            var label = workspaces[context.Current.WorkspaceId].Chat.Label;
            var result = RssTransformationTestData.NantesAlerts(SourceRecordCount, label + " ");
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new AepConnectedServiceAcquisitionResponse(result), options: AepProtocol.JsonOptions)
            };
        }
    }

    private sealed class NantesCorpusChat(string label) : IChatClient
    {
        private int rejected;
        internal string Label => label;
        internal ConcurrentQueue<string> Classified { get; } = new();
        internal bool RejectNews { get; set; }
        internal int RejectedResponses => Volatile.Read(ref rejected);
        internal JsonElement CorpusResult { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (options?.Tools is { Count: > 0 } tools)
            {
                const string query = "nantes_corpus_query";
                Assert.AreEqual(query, Assert.IsInstanceOfType<AIFunctionDeclaration>(tools.Single()).Name);
                var result = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().SingleOrDefault();
                if (result is null)
                    return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                        [new FunctionCallContent("corpus-query", query, new Dictionary<string, object?>
                        {
                            ["query"] = EmptyCorpusInput, ["limit"] = 10
                        })]))
                    { FinishReason = ChatFinishReason.ToolCalls });
                CorpusResult = JsonSerializer.SerializeToElement(result.Result);
                return Reply("Corpus consulté.");
            }

            var input = RssTransformationTestData.Json(messages.First(message => message.Role == ChatRole.User).Text);
            var source = input.GetProperty("source").GetString();
            Assert.IsTrue(source is "actualites" or "alertes", source);
            var news = source == "actualites";
            var title = input.GetProperty("item").GetProperty(news ? "title" : "titre").GetString()!;
            StringAssert.StartsWith(title, $"{label} ");
            if (RejectNews && news)
            {
                Interlocked.Increment(ref rejected);
                return Reply("{}");
            }
            Classified.Enqueue(title);
            return Reply(news
                ? """{"categorie":"vie-locale","attentionImmediate":false}"""
                : """{"categorie":"mobilite","attentionImmediate":false}""");
        }

        private static Task<ChatResponse> Reply(string text) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
        { FinishReason = ChatFinishReason.Stop });

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type type, object? key = null) => type.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
