using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NantesBootstrapClassifiesNativeNewsAndAlertsIndependently(bool postgres) =>
        RunNantesProfileAsync(postgres, publishCorpus: false);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NantesProjectionPublishesAndResumesItsGovernedCorpus(bool postgres) =>
        RunNantesProfileAsync(postgres, publishCorpus: true);

    private static async Task RunNantesProfileAsync(bool postgres, bool publishCorpus)
    {
        if (postgres) StructuredStorageFixture.RequirePostgreSql();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        const string profileName = "rss-2-0-complete";
        using var catalog = new NantesBootstrapCatalog(profileName);
        var model = new NantesClassifierFixture();
        var clock = new PublicationClock();
        await using var factory = Factory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost",
                ["Agentstration:Bootstrap:Path"] = catalog.Root
            }));
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IChatClientResolver>(model));
                if (!publishCorpus) return;
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                services.AddSingleton(provider => new SealedOutputInterruption(ActivatorUtilities.CreateInstance<KnowledgeOutputPublisher>(provider)));
                services.Replace(ServiceDescriptor.Singleton<IKnowledgeOutputPublisher>(provider => provider.GetRequiredService<SealedOutputInterruption>()));
            });
        });
        var services = factory.Services;
        await using var worker = await AwpTestWorker.StartAsync(factory, clock: publishCorpus ? clock : null);
        var profile = RssTransformationTestData.Read(profileName)
            .Where(resource => publishCorpus || resource.Metadata.Name != "nantes-classification-projection").ToArray();
        const int newsCount = 6;
        const int alertCount = 7;
        var alerts = JsonSerializer.SerializeToElement(new
        {
            total_count = alertCount,
            results = Enumerable.Range(0, alertCount).Select(index => new
            {
                id = $"alerte-{index}", titre = $"Alerte {index}", detail = "<p>Message d'alerte</p>", importance = "information",
                debut = "2026-11-17T10:00:00Z", fin = "2026-11-17T12:00:00Z", status = "active",
                lieu_nom_complet = (string?)null, lieu_adresse = (string?)null, lieu_ville = "Nantes", lieu_codepostal = (int?)44000,
                lieu_quartier = (string?)null, lieu_theme = (string?)null, lieu_categorie = (string?)null,
                lieu_type = (string?)null, lieu_site_web = (string?)null, geolocalisation = new { lon = -1.55, lat = 47.21 }
            }).ToArray()
        });
        var rss = await PrepareAsync(services, declareAcquisitionOutput: false, resourceSuffix: "news",
            operationResult: JsonSerializer.SerializeToElement(new { mediaType = "application/rss+xml", content = RssTransformationTestData.Feed(newsCount) }),
            operationOutputSchema: RssTransformationTestData.Json("""
                {"type":"object","properties":{"mediaType":{"type":"string"},"content":{"type":"string"}},"required":["mediaType","content"]}
                """));
        var alert = await PrepareAsync(services, declareAcquisitionOutput: false, resourceSuffix: "alerts", operationResult: alerts,
            operationOutputSchema: RssTransformationTestData.Json("""
                {"type":"object","properties":{"total_count":{"type":"integer"},"results":{"type":"array","items":{"type":"object"}}},"required":["total_count","results"]}
                """));

        using var client = factory.CreateClient();
        var agentTemplate = (await client.GetFromJsonAsync<AgentResource>("/api/agents/sql-expert", ct))!;
        SelectConsoleContext(client, Owner);
        var modelTemplate = (await client.GetFromJsonAsync<ModelProfileResource>(
            $"/api/modelprofiles/{agentTemplate.Definition.ModelProfile.Name}?scopeRef=%2Finstance", ct))!;
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(rss.Context);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, postgres, legacyCollections: false,
            clock: publishCorpus ? clock : null);
        var declarations = profile.Where(resource => resource.Kind
            is "Schema" or "DataMaterialization" or "Store" or "DataSource" or "DataSourceQueryExposure" or "Knowledge" or "KnowledgeBinding" or "Flow"
            || resource.Metadata.Name is "nantes-item-classifier" or "nantes-ollama-classifier"
            || publishCorpus && (resource.Kind is "Projection" or "StoreProducerBinding"
                || resource.Metadata.Name is "nantes-corpus-classe" or "nantes-ollama-chat")).Select(SubstituteFixture).ToArray();
        await catalog.WriteAsync(declarations, ct);
        var applied = await ApplyProfileAsync();
        Assert.IsTrue(applied.Definition.Resources.Any(resource => resource is
            { Kind: FlowResourceKinds.Flow, Name: "nantes-classification", Disposition: BootstrapResourceDisposition.Create }));

        var classifierModel = (await client.GetFromJsonAsync<ModelProfileResource>("/api/modelprofiles/nantes-ollama-classifier?scopeRef=%2Finstance", ct))!;
        Assert.AreEqual(ModelOutputFormat.JsonObject, classifierModel.Definition.Output.Format);
        Assert.AreEqual(ReasoningMode.Disabled, classifierModel.Definition.Reasoning.Mode);

        const string flow = "nantes-classification";
        const string versionUrl = "/api/flows/nantes-classification/versions/1.0.0?scopeRef=%2Finstance";
        var first = (await client.GetFromJsonAsync<FlowVersionResponse>(versionUrl, ct))!;
        var reapplied = await ApplyProfileAsync();
        Assert.HasCount(declarations.Length, reapplied.Definition.Resources);
        Assert.IsTrue(reapplied.Definition.Resources.All(resource => resource.Disposition == BootstrapResourceDisposition.Skip));
        var replay = (await client.GetFromJsonAsync<FlowVersionResponse>(versionUrl, ct))!;
        Assert.AreEqual(first.DefinitionHash, replay.DefinitionHash);
        Assert.AreEqual(first.PublishedAt, replay.PublishedAt);
        Assert.HasCount(2, replay.Graph!.Steps.OfType<ForeachFlowStepDefinition>());

        var flowClient = new FlowApiClient(client);
        var snapshot = await flowClient.GetFlowSnapshotAsync(ResourceNamespace.Default, flow, Owner, ct);
        Assert.AreEqual(Owner, snapshot.Value.ScopeRef);
        Assert.AreEqual("1.0.0", snapshot.Value.ActiveVersion);
        Assert.HasCount(2, snapshot.Value.Graph!.Steps.OfType<ForeachFlowStepDefinition>());
        var versions = await flowClient.GetFlowVersionsAsync(ResourceNamespace.Default, flow, Owner, ct);
        Assert.HasCount(1, versions);
        Assert.AreEqual(snapshot.Value.Id, versions[0].FlowId);
        Assert.AreEqual(snapshot.Value.Namespace, versions[0].Namespace);
        Assert.AreEqual(snapshot.Value.ScopeRef, versions[0].ScopeRef);
        Assert.AreEqual(first.DefinitionHash, versions[0].DefinitionHash);

        var newsAcquisition = await AcquireAsync(client, "rss-2-0-actualites");
        var alertAcquisition = await AcquireAsync(client, "nantes-metropole-alertes");
        if (publishCorpus)
        {
            await VerifyNantesCorpusPublicationAsync(services, client, rss.Context, model, newsAcquisition, alertAcquisition, newsCount + alertCount, clock, ct);
            return;
        }

        using var started = await client.PostAsJsonAsync($"/api/flows/{flow}/runs",
            new CreateFlowRunRequest(Empty) { ExecutionScopeRef = Owner }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync(ct));
        var id = (await started.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        var runs = services.GetRequiredService<FlowRunService>();
        var execution = new FlowRunScope(rss.Context.TenantId, new(rss.Context.WorkspaceId), rss.Context.PrincipalId) { LogicalScopeRef = Owner };
        FlowRun result;
        do
        {
            await Task.Delay(30, ct);
            result = (await runs.GetAsync(id, execution, ct))!.Value;
        }
        while (!result.Status.IsTerminal());
        Assert.AreEqual(FlowRunStatus.Succeeded, result.Status, JsonSerializer.Serialize(result.Error));
        VerifyOutput("actualites", "title", newsCount, newsAcquisition);
        VerifyOutput("alertes", "titre", alertCount, alertAcquisition);
        Assert.AreEqual(newsCount + alertCount, model.Inputs.Count);
        Assert.AreEqual(1, model.Corrections);

        void VerifyOutput(string unit, string field, int count, DataSourceAcquisitionResource acquisition)
        {
            var rows = result.Output!.Value.GetProperty(unit).EnumerateArray().ToArray();
            Assert.HasCount(count, rows);
            Assert.AreEqual(count, model.Inputs.Count(item => item.GetProperty("source").GetString() == unit));
            Assert.AreEqual(count, rows.Select(row => row.GetProperty("provenance").GetProperty("classifierRunId").GetString()).Distinct().Count());
            foreach (var row in rows)
            {
                var original = row.GetProperty("original");
                Assert.IsTrue(original.TryGetProperty(field, out _));
                var provenance = row.GetProperty("provenance");
                Assert.AreEqual(acquisition.Uid, provenance.GetProperty("acquisitionUid").GetGuid());
                Assert.AreEqual(acquisition.StructuredReceipt!.PublicationId, provenance.GetProperty("publicationId").GetString());
                Assert.AreEqual(unit == "actualites" ? "vie-locale" : "mobilite", row.GetProperty("classification").GetProperty("categorie").GetString());
            }
        }

        async Task<BootstrapApplicationResource> ApplyProfileAsync()
        {
            using var previewResponse = await client.PostAsJsonAsync("/api/bootstrap/profiles/preview",
                new BootstrapProfilePreviewRequest([profileName]), ct);
            Assert.AreEqual(HttpStatusCode.OK, previewResponse.StatusCode, await previewResponse.Content.ReadAsStringAsync(ct));
            var preview = (await previewResponse.Content.ReadFromJsonAsync<BootstrapCompositionPreview>(ct))!;
            Assert.IsTrue(preview.CanApply, JsonSerializer.Serialize(preview.Resources));
            using var started = await client.PostAsJsonAsync("/api/bootstrap/applications",
                new ApplyBootstrapProfilesRequest([profileName], preview.Digest, RequestId: Guid.NewGuid()), ct);
            Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync(ct));
            BootstrapApplicationResource application;
            do
            {
                await Task.Delay(50, ct);
                application = (await client.GetFromJsonAsync<BootstrapApplicationResource>(started.Headers.Location!, ct))!;
            }
            while (application.Definition.Status == BootstrapApplicationStatus.Running);
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, application.Definition.Status,
                JsonSerializer.Serialize(application.Definition.Resources.Where(resource => resource.Disposition == BootstrapResourceDisposition.Failed)));
            return application;
        }

        BootstrapResourceDocument SubstituteFixture(BootstrapResourceDocument resource)
        {
            var document = JsonNode.Parse(resource.Definition.GetRawText())!.AsObject();
            if (resource.Kind == "Store")
            {
                var type = storage.Profile(resource.Metadata.Name).StoreType;
                document["storage"] = new JsonObject { ["name"] = storage.Reference.Storage.Name };
                document.Remove("storeType");
                document["storeType"] = new JsonObject { ["id"] = type.ContributionId, ["version"] = type.Version };
            }
            if (resource.Kind == "DataSource")
            {
                var fixture = resource.Metadata.Name == "rss-2-0-actualites" ? rss : alert;
                var acquisition = Source(resource.Metadata.Name, fixture, JsonSerializer.SerializeToElement(new { dataset = resource.Metadata.Name }));
                document["dataset"]!["acquisition"] = JsonSerializer.SerializeToNode(acquisition.Definition.Dataset!.Acquisition, JsonSerializerOptions.Web);
            }
            if (resource.Kind == ModelResourceKinds.ModelProfile)
            {
                document["provider"] = JsonSerializer.SerializeToNode(modelTemplate.Definition.Provider, JsonSerializerOptions.Web);
                document["model"] = JsonSerializer.SerializeToNode(modelTemplate.Definition.Model, JsonSerializerOptions.Web);
            }
            return resource with { Definition = JsonSerializer.SerializeToElement(document) };
        }
    }

    private sealed class NantesBootstrapCatalog(string profile) : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("nantes-bootstrap-").FullName;

        public async Task WriteAsync(BootstrapResourceDocument[] declarations, CancellationToken ct)
        {
            var directory = Directory.CreateDirectory(Path.Combine(Root, profile)).FullName;
            File.Copy(Path.Combine(RssTransformationTestData.ProfilesPath, profile, "profile.yaml"), Path.Combine(directory, "profile.yaml"));
            for (var index = 0; index < declarations.Length; index++)
                await File.WriteAllTextAsync(Path.Combine(directory, FormattableString.Invariant($"{index:D2}.yaml")),
                    ResourceManifestSerializer.ToYaml(declarations[index]), ct);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed class NantesClassifierFixture : IChatClientResolver, IChatClient
    {
        public ConcurrentQueue<JsonElement> Inputs { get; } = new();
        public int Corrections { get; private set; }
        public JsonElement CorpusResult { get; private set; }
        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken ct = default) => ValueTask.FromResult<IChatClient>(this);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            if (options?.Tools is { Count: > 0 } tools)
            {
                Assert.AreEqual("nantes_corpus_query", Assert.IsInstanceOfType<AIFunctionDeclaration>(tools.Single()).Name);
                var result = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().SingleOrDefault();
                if (result is null)
                {
                    return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                        [new FunctionCallContent("corpus-query", "nantes_corpus_query", new Dictionary<string, object?> { ["query"] = Empty, ["limit"] = 25 })]))
                        { FinishReason = ChatFinishReason.ToolCalls });
                }
                CorpusResult = JsonSerializer.SerializeToElement(result.Result);
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Corpus consulté.")) { FinishReason = ChatFinishReason.Stop });
            }
            var prompts = messages.Where(message => message.Role == ChatRole.User).ToArray();
            var input = RssTransformationTestData.Json(prompts[0].Text);
            var news = input.GetProperty("source").GetString() == "actualites";
            var needsCorrection = !news && input.GetProperty("item").GetProperty("titre").GetString() == "Alerte 6";
            if (prompts.Length > 1)
            {
                Assert.IsTrue(needsCorrection);
                Assert.HasCount(2, prompts);
                StringAssert.Contains(prompts[1].Text, "json_schema_instance_additional_property");
                StringAssert.Contains(prompts[1].Text, "categorie et attentionImmediate");
                Corrections++;
            }
            else Inputs.Enqueue(input);
            var response = new JsonObject { ["categorie"] = news ? "vie-locale" : "mobilite", ["attentionImmediate"] = false };
            if (needsCorrection && prompts.Length == 1) response["Schema"] = new JsonObject();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, response.ToJsonString())) { FinishReason = ChatFinishReason.Stop });
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type type, object? key = null) => type.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
