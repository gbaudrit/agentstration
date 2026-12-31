using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Agentstration.Agents;
using Agentstration.Api.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    private const string NantesQuestion = "Which Nantes article was published on 2026-11-17 UTC? Give the title, description, UTC date and link.";
    private const string NantesAnswer = "Nantes tram | Line 2 reopens | 2026-11-17T10:30:00Z | https://example.test/tram";
    private const string NantesUrl = "https://news.google.com/rss/search?ceid=FR%3Afr&gl=FR&hl=fr&q=Nantes%20when%3A1h";
    private const string NantesFeed = """
        <rss version="2.0"><channel>
          <title>Nantes</title><link>https://example.test/</link><description>Frozen fixture v1</description>
          <item><title>Nantes ferry</title><description>Winter timetable</description>
            <pubDate>Mon, 16 Nov 2026 22:30:00 GMT</pubDate><link>https://example.test/ferry</link></item>
          <item><title>Nantes tram</title><description>Line 2 reopens</description>
            <pubDate>Tue, 17 Nov 2026 10:30:00 GMT</pubDate><link>https://example.test/tram</link></item>
        </channel></rss>
        """;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task NantesComparisonMeasuresRealRunsOverTheSameFrozenRssAndGovernedPublication()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = limit.Token;
        var feed = new FrozenRssTransport();
        await using var factory = Factory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost");
            builder.UseSetting("Agentstration:ToolExecution:PersistResponses", "true");
            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IChatClientResolver, NantesFixtureModel>());
                services.AddSingleton<IHttpMessageHandlerBuilderFilter>(feed);
            });
        });
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var bootstrap = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        await services.GetRequiredService<IWorkspacePlatformResourceProvisioner>().EnsureAllAsync(ct);
        var workspace = await services.GetRequiredService<IOperationalTopologyProvisioner>().GetInstanceOperationsWorkspaceAsync(ct);
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(
            new(bootstrap.PrincipalId, workspace.TenantId, workspace.Id));
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, postgres: false, legacyCollections: false);
        var (query, context) = await PublishNantesNewsAsync(services, bootstrap.PrincipalId, storage, ct);
        var directAgent = await NantesAgentAsync(services, "rss-http", ct, http: true);
        var queryAgent = await NantesAgentAsync(services, "rss-query", ct, knowledge: query);
        var contextAgent = await NantesAgentAsync(services, "rss-context", ct, knowledge: context);
        var relay = await NantesAgentAsync(services, "rss-relay", ct);

        var acquisitions = services.GetRequiredService<DataSourceAcquisitionService>();
        var direct = await RunKnowledgeAgentAsync(factory, directAgent, NantesQuestion, Owner);
        Assert.IsEmpty(await AcquisitionsAsync());
        var textOnly = await RunKnowledgeAgentAsync(factory, queryAgent, NantesQuestion + " [text-only]", Owner);
        Assert.AreEqual("Je vais consulter nantes_actualites_query.", textOnly.Status.Response);
        Assert.IsEmpty(textOnly.Status.ToolCalls);
        Assert.IsEmpty(await AcquisitionsAsync());
        var plainCall = (await ModelCallsAsync(textOnly)).Single();
        Assert.IsTrue(plainCall.Succeeded);
        Assert.IsFalse(plainCall.RequestedTools);
        Assert.IsEmpty(plainCall.RequestedToolCallIds);

        var cold = await RunKnowledgeAgentAsync(factory, queryAgent, NantesQuestion, Owner, execution: new()
        {
            PersistToolResponses = true,
            PersistModelInputBeforeReplacement = true
        });
        var calls = await ModelCallsAsync(cold);
        Assert.HasCount(2, calls);
        Assert.IsTrue(calls[0].RequestedTools);
        Assert.IsTrue(calls[1].ReceivedToolResults);
        Assert.AreEqual(calls[0].RequestedToolCallIds.Single(), calls[1].ReceivedToolCallIds.Single());
        var acquired = (await AcquisitionsAsync()).Single();
        Assert.AreEqual(DataSourceAcquisitionState.Succeeded, acquired.State, acquired.ErrorCode);
        Assert.AreEqual(acquired.FlowRunId, cold.Status.ToolCalls.Single(call => call.Name == "nantes_actualites_query").AcquisitionFlowRunId);
        var store = new ScopedResourceAddress(Owner, ResourceNamespace.Default, StoreResourceKinds.Store, "rss-2-0-articles");
        var inventory = await services.GetRequiredService<StoreProducerRegistry>().ObserveAsync(store, ct);
        Assert.AreEqual(StoreProducerFreshness.Fresh, inventory.State);
        var producer = inventory.Producers.Single().Binding;
        Assert.IsNotNull(acquired.StructuredReceipt);
        Assert.AreEqual(2, acquired.StructuredReceipt.Count);
        Assert.IsNotNull(producer.Publication);
        Assert.AreEqual(acquired.Uid, producer.Publication.ExecutionUid);
        Assert.IsTrue(producer.Publication.References(acquired.StructuredReceipt.PublicationId, acquired.StructuredReceipt.Digest));
        Assert.AreEqual(acquired.DataSourceUid, producer.Configuration.Producer.Uid);
        Assert.AreEqual(TimeSpan.FromHours(1), producer.Configuration.Freshness.MaximumAge);
        Assert.IsTrue(producer.Configuration.Freshness.RefreshOnDemand);
        // Ollama may finish with "stop" even though the message contains a structured Tool call.
        var stopped = await RunKnowledgeAgentAsync(factory, queryAgent, NantesQuestion + " [stop]", Owner);
        AssertSymbolicNantesAnswer(stopped.Status.Response, document: true);
        Assert.HasCount(1, stopped.Status.ToolCalls.Where(call => call.Name == "nantes_actualites_query").ToArray());
        var stoppedCalls = await ModelCallsAsync(stopped);
        Assert.HasCount(2, stoppedCalls);
        Assert.IsTrue(stoppedCalls[0].RequestedTools);
        Assert.IsTrue(stoppedCalls[1].ReceivedToolResults);

        // The comparison reads the durable metrics projection, independently of the event stream.
        var comparison = await CompareNantesAsync(client,
            [new("AgentRun", Owner.Value, textOnly.Id), new("AgentRun", Owner.Value, stopped.Id)], ct);
        var plain = comparison.Runs[0];
        Assert.AreEqual(plainCall.Id, plain.DirectEvidence.ModelCalls.Items.Single().Id);
        Assert.IsTrue(plain.DirectEvidence.JournalFullyRead);
        // No request from this model call does not prove a Tool-free Agent execution path.
        Assert.AreEqual("Unavailable", plain.DirectTools.Coverage);
        Assert.IsNull(plain.DirectTools.ObservedCalls);
        Assert.IsNull(plain.DirectTools.ObservedAttempts);

        var structured = comparison.Runs[1];
        Assert.AreEqual("Complete", structured.DirectTools.Coverage);
        Assert.IsNull(structured.Deltas!.DirectToolCalls.Absolute);
        Assert.IsNull(structured.Deltas.DirectToolAttempts.Absolute);
        // The exposed query and its internal relay count separately. Only the query returns to the model.
        Assert.AreEqual(2, structured.DirectTools.ObservedCalls);
        Assert.AreEqual(2, structured.DirectTools.ObservedAttempts);
        var attempt = structured.DirectTools.Tools.Items.Single(tool => tool.Name == "nantes_actualites_query").Attempts.Items.Single();
        Assert.AreEqual(stoppedCalls[0].RequestedToolCallIds.Single().ToString("D"), attempt.CallId);
        Assert.AreEqual(stoppedCalls[1].Id, attempt.FollowingModelCallId);

        var warm = await RunKnowledgeAgentAsync(factory, queryAgent, NantesQuestion, Owner);
        var prepared = await RunKnowledgeAgentAsync(factory, contextAgent, NantesQuestion, Owner);
        AssertSymbolicNantesAnswer(direct.Status.Response);
        var runStore = services.GetRequiredService<IRuntimeRunStore>();
        AssertSymbolicNantesAnswer(cold.Status.Response, document: true);
        AssertSymbolicNantesAnswer(warm.Status.Response, document: true);
        var queryEvents = await runStore.ListEventsExactAsync(cold.ExecutionScopeRef, cold.Id, 0, ct);
        var modelCall = queryEvents.Select(item => item.ModelCall).Single(call => call?.HasToolInput == true)!;
        Assert.AreEqual(4, modelCall.RetainedReplacementCount);
        var modelInputComparison = await client.GetFromJsonAsync<ModelInputComparison>(
            $"/api/tool-governance/runtime/{cold.Id}/model-calls/{modelCall.Id:D}/comparison?scopeRef=/instance", ct);
        Assert.IsNotNull(modelInputComparison);
        var compared = modelInputComparison.Parts.Single();
        Assert.IsNotNull(compared.ToolCallId);
        Assert.IsNull(compared.QueryReceipt);
        Assert.Contains("https://example.test/tram", compared.Before);
        Assert.DoesNotContain("https://example.test/", compared.Sent);
        Assert.DoesNotContain("materializedPageEvidence", compared.Before);
        Assert.DoesNotContain("materializedPageEvidence", compared.Sent);
        var sentPath = $"/api/tool-governance/runtime/{cold.Id}/model-calls/{modelCall.Id:D}/tool-input?scopeRef=/instance";
        var toolCall = cold.Status.ToolCalls.Single(call => call.Name == "nantes_actualites_query");
        Assert.IsTrue(toolCall.HasResponse);
        var rawPath = RawCapturePath("runtime", cold.Id, toolCall.Id, toolCall.InvocationId);
        var raw = await ReadCaptureAsync(rawPath);
        Assert.Contains("https://example.test/tram", raw.Content);
        Assert.AreEqual(0, raw.UnavailableParts);
        var nestedQuery = queryEvents.Where(item => item.Kind == RuntimeRunEventKind.ToolCallCompleted)
            .Select(item => item.ToolCall).OfType<RuntimeToolCall>()
            .Single(call => call.Name == "datasource.queries.execute-governed");
        Assert.IsTrue(nestedQuery.HasResponse);
        var optedOut = await RunKnowledgeAgentAsync(factory, queryAgent, NantesQuestion, Owner,
            execution: new() { PersistToolResponses = false });
        var optedOutEvents = await runStore.ListEventsExactAsync(optedOut.ExecutionScopeRef, optedOut.Id, 0, ct);
        var optedOutTools = optedOutEvents.Where(item => item.Kind == RuntimeRunEventKind.ToolCallCompleted)
            .Select(item => item.ToolCall).OfType<RuntimeToolCall>().ToArray();
        Assert.HasCount(2, optedOutTools);
        Assert.IsTrue(optedOutTools.All(call => !call.HasResponse));
        Assert.IsFalse(optedOutEvents.Any(item => item.ModelCall?.HasToolInput == true));
        var sent = await ReadCaptureAsync(sentPath);
        Assert.DoesNotContain("https://example.test/", sent.Content);
        Assert.HasCount(4, compared.Changes);
        var urlChanges = compared.Changes.Where(change => change.RuleId == "builtin.url").ToArray();
        Assert.HasCount(2, urlChanges);
        Assert.HasCount(2, compared.Changes.Where(change => change.RuleId == "builtin.uuid").ToArray());
        foreach (var change in urlChanges)
        {
            Assert.StartsWith("/result/page/documents/", change.Path);
            Assert.EndsWith("/value/link", change.Path);
            Assert.Contains(change.Alias, compared.Sent);
            Assert.Contains(change.Alias, sent.Content);
        }
        var events = await runStore.ListEventsExactAsync(direct.ExecutionScopeRef, direct.Id, 0, ct);
        var deltas = string.Concat(events.Where(e => e.Kind == RuntimeRunEventKind.ResponseDelta).Select(e => e.Content));
        Assert.AreEqual(direct.Status.Response, deltas);
        foreach (var run in new[] { direct, cold, stopped, warm, prepared })
        {
            var presented = await client.GetFromJsonAsync<RuntimeRun>($"/api/runtime/runs/{run.Id}?scopeRef=/instance", ct);
            Assert.AreEqual(NantesAnswer, presented!.Status.Response, run.Properties.Agent.ResourceId);
        }

        var httpFlow = await RunFlowAsync("rss-direct", new DirectFlowDefinition(Target(directAgent)), false);
        var queryFlow = await RunFlowAsync("rss-sequence", new OrchestrationFlowDefinition(
            [Target(relay), Target(queryAgent)], new SequentialOrchestrationPattern(IncludeFullHistory: false)), true);
        Assert.AreEqual(3, feed.Calls);
        Assert.AreEqual(acquired.Uid, (await AcquisitionsAsync()).Single().Uid);
        var acquisition = (await services.GetRequiredService<FlowRunService>().GetExactAsync(
            cold.ExecutionScopeRef, acquired.FlowRunId, ct))!.Value;
        Assert.AreEqual(Owner, acquisition.Scope.AccessScopeRef);
        Assert.AreEqual(cold.Scope.PrincipalId, acquisition.Scope.PrincipalId);
        await VerifyNantesComparisonsAsync(client, direct, cold, warm, prepared, httpFlow, queryFlow, acquisition, ct);

        var flowEvents = await services.GetRequiredService<FlowRunService>().ListEventsAsync(queryFlow.Scope, queryFlow.Id, 0, ct);
        var flowCaptureCall = flowEvents.Where(item => item.Type == FlowRunEventType.ModelCallCompleted)
            .Select(item => item.Payload?.Deserialize<RuntimeModelCall>(JsonSerializerOptions.Web))
            .Single(call => call?.HasToolInput == true)!;
        var flowTool = flowEvents.Where(item => item.Type == FlowRunEventType.ToolCallCompleted)
            .Select(item => item.Payload!.Value)
            .Single(payload => payload.TryGetProperty("ToolName", out var name) && name.GetString() == "nantes_actualites_query");
        var flowSentPath = $"/api/tool-governance/flow/{queryFlow.Id}/model-calls/{flowCaptureCall.Id:D}/tool-input?scopeRef=/instance";
        var flowRawPath = RawCapturePath("flow", queryFlow.Id, flowTool.GetProperty("ToolCallId").GetString()!,
            flowTool.GetProperty("InvocationId").GetString()!);
        var flowRaw = await ReadCaptureAsync(flowRawPath);
        Assert.Contains("https://example.test/tram", flowRaw.Content);
        var flowSent = await ReadCaptureAsync(flowSentPath);
        Assert.Contains("[[d:", flowSent.Content);

        var resources = services.GetRequiredService<IResourceStore>();
        var source = await resources.GetByUidAsync<DataSourceResource>(acquired.DataSourceUid, ct);
        Assert.IsNotNull(source);
        var disabled = await resources.PutExactAsync(Owner, source.Value with
        {
            Definition = source.Value.Definition with { Enabled = false }
        }, source.ETag, false, ct);
        var revokedRaw = await ReadCaptureAsync(rawPath);
        Assert.AreEqual(1, revokedRaw.UnavailableParts);
        Assert.AreEqual(string.Empty, revokedRaw.Content);
        Assert.AreEqual(0, revokedRaw.OriginalLength);
        var revokedInput = await ReadCaptureAsync(sentPath);
        Assert.AreEqual(1, revokedInput.UnavailableParts);
        Assert.AreEqual(string.Empty, revokedInput.Content);
        Assert.AreEqual(0, revokedInput.OriginalLength);
        Assert.IsNotNull(await client.GetFromJsonAsync<RuntimeRun>($"/api/runtime/runs/{cold.Id}?scopeRef=/instance", ct));
        Assert.AreEqual(string.Empty, (await ReadCaptureAsync(flowRawPath)).Content);
        var revokedFlowInput = await ReadCaptureAsync(flowSentPath);
        Assert.AreEqual(1, revokedFlowInput.UnavailableParts);
        Assert.AreEqual(string.Empty, revokedFlowInput.Content);
        await resources.PutExactAsync(Owner, source.Value, disabled.ETag, false, ct);
        Assert.AreEqual(raw.Content, (await ReadCaptureAsync(rawPath)).Content);
        Assert.AreEqual(sent.Content, (await ReadCaptureAsync(sentPath)).Content);
        Assert.AreEqual(flowRaw.Content, (await ReadCaptureAsync(flowRawPath)).Content);
        Assert.AreEqual(flowSent.Content, (await ReadCaptureAsync(flowSentPath)).Content);

        await services.GetRequiredService<RuntimeReferenceRegistry>().DeleteAsync(cold.ExecutionScopeRef, cold.Id, ct);
        var withoutReceipt = await client.GetFromJsonAsync<ModelInputComparison>(
            $"/api/tool-governance/runtime/{cold.Id}/model-calls/{modelCall.Id:D}/comparison?scopeRef=/instance", ct);
        Assert.IsNotNull(withoutReceipt);
        Assert.IsTrue(withoutReceipt.Partial);
        Assert.IsEmpty(withoutReceipt.Parts);

        static string RawCapturePath(string owner, string runId, string callId, string invocationId) =>
            $"/api/tool-governance/{owner}/{runId}/response?scopeRef=/instance"
            + $"&toolCallId={Uri.EscapeDataString(callId)}&invocationId={Uri.EscapeDataString(invocationId)}";

        async Task<ToolResponseCapture> ReadCaptureAsync(string path)
        {
            using var response = await client.GetAsync(path, ct);
            response.EnsureSuccessStatusCode();
            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
            return (await response.Content.ReadFromJsonAsync<ToolResponseCapture>(ct))!;
        }

        async Task<RuntimeModelCall[]> ModelCallsAsync(RuntimeRun run)
        {
            var uri = $"/api/runtime/runs/{run.Id}";
            var scope = Uri.EscapeDataString(run.ExecutionScopeRef.Value);
            var events = await client.GetFromJsonAsync<RuntimeRunEvent[]>($"{uri}/eventHistory?scopeRef={scope}", ct);
            Assert.IsNotNull(events);
            var stream = await client.GetStringAsync($"{uri}/events?scopeRef={scope}", ct);
            var replay = stream.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
                .Select(line => JsonSerializer.Deserialize<RuntimeRunEvent>(line[6..], JsonSerializerOptions.Web)!).ToArray();
            CollectionAssert.AreEqual(events.Select(item => item.EventId).ToArray(), replay.Select(item => item.EventId).ToArray());
            return replay.Select(item => item.ModelCall).OfType<RuntimeModelCall>().ToArray();
        }

        async Task<IReadOnlyList<DataSourceAcquisitionResource>> AcquisitionsAsync() =>
            await acquisitions.ListAsync(ResourceNamespace.Default, "rss-2-0-actualites", Owner, ct);

        static FlowTargetReference Target(AgentResource agent) => new(FlowTargetKind.Agent, agent.Name,
            agent.Generation.ToString(CultureInfo.InvariantCulture), ScopeRef: Owner, ResourceUid: agent.Uid);

        async Task<FlowRun> RunFlowAsync(string name, FlowDefinition definition, bool deferred)
        {
            var flows = services.GetRequiredService<FlowService>();
            var flow = await flows.CreateExactAsync(Owner, new(name, null, "1.0.0", true, definition,
                deferred ? new Dictionary<string, string> { [FlowMetadataKeys.DeferredTools] = "true" } : null),
                ResourceNamespace.Default, ct);
            var published = await flows.PublishVersionExactAsync(Owner, flow.Value.Id, "1.0.0", true, ct);
            using var response = await client.PostAsJsonAsync($"/api/flows/{name}/runs", new CreateFlowRunRequest(
                JsonSerializer.SerializeToElement(NantesQuestion), published.Value.Version)
            { PersistToolResponses = deferred }, ct);
            Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            var run = (await response.Content.ReadFromJsonAsync<FlowRun>(ct))!;
            var runs = services.GetRequiredService<FlowRunService>();
            while (!run.Status.IsTerminal())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
            }
            Assert.AreEqual(FlowRunStatus.Succeeded, run.Status, JsonSerializer.Serialize(run.Error));
            AssertSymbolicNantesAnswer(run.Output?.GetString(), document: deferred);
            if (!deferred)
            {
                var journal = await runs.ListEventsAsync(run.Scope, run.Id, 0, ct);
                var stream = string.Concat(journal.Where(e => e.Type == FlowRunEventType.StepOutputDelta)
                    .Select(e => e.Payload?.GetProperty("content").GetString()));
                Assert.AreEqual(run.Output?.GetString(), stream);
            }
            var presented = await runs.PresentAsync(run, run.Scope, ct);
            Assert.AreEqual(NantesAnswer, presented.Output?.GetString());
            return run;
        }
    }

    private static void AssertSymbolicNantesAnswer(string? answer, bool document = false)
    {
        Assert.IsNotNull(answer);
        var prefix = NantesAnswer[..NantesAnswer.IndexOf("https://", StringComparison.Ordinal)];
        Assert.StartsWith(prefix, answer);
        AssertNantesHandle(answer[prefix.Length..], document);
    }

    private static void AssertNantesHandle(string value, bool document = false)
    {
        Assert.StartsWith(document ? "[[d:" : "[[v:", value);
        Assert.EndsWith(document ? "/link]]" : "]]", value);
        Assert.AreEqual(document ? 43 : 38, value.Length);
        Assert.IsTrue(Guid.TryParseExact(value.AsSpan(4, 32), "N", out _));
    }

    private static BootstrapResourceDocument NantesManifest(string name, int index = 0)
    {
        var path = Path.Combine(RssTransformationTestData.ProfilesPath, "rss-2-0-complete", name);
        return ResourceManifestSerializer.FromYamlDocuments<BootstrapResourceDocument>(File.ReadAllText(path))[index];
    }

    private static async Task<(RuntimeKnowledgeRequirement Query, RuntimeKnowledgeRequirement Context)> PublishNantesNewsAsync(
        IServiceProvider services, Guid actor, StructuredStorageFixture storage, CancellationToken ct)
    {
        Assert.AreEqual("1.1.0", NantesManifest("profile.yaml").Definition.GetProperty("version").GetString());
        var handlers = services.GetServices<IBootstrapResourceHandler>().ToDictionary(handler => handler.Kind);
        var operation = RssTransformationTestData.Operation(Owner) with { ActorPrincipalId = actor };
        await ApplyAsync(NantesManifest("01-rss-2-0-xml.yaml"));
        await ApplyAsync(NantesManifest("02-rss-2-0-json.yaml"));
        await ApplyAsync(NantesManifest("03-rss-2-0-mapping.yaml"));
        await ApplyAsync(NantesManifest("50-materialization.yaml"));
        var store = NantesManifest("60-store.yaml");
        var configuration = JsonNode.Parse(store.Definition.GetRawText())!;
        configuration["storage"]!["name"] = storage.Storage.Name;
        await ApplyAsync(store with { Definition = JsonSerializer.SerializeToElement(configuration) });

        // Run the same acquisition child and XML adaptation as the profile. Only the HTTP response is frozen.
        var preparation = services.GetRequiredService<BootstrapResourcePreparation>();
        var planning = new BootstrapPlanningContext();
        foreach (var file in new[] { "70-rss-service.yaml", "80-rss-discovery.yaml", "90-data-source.yaml" })
        {
            var (resource, _) = await preparation.PrepareAsync(NantesManifest(file), operation, planning, true, [], [], ct);
            planning.Register(resource.Kind, resource.Metadata.Name, resource.Metadata.Namespace.Value, resource);
            await ApplyAsync(resource);
        }
        await ApplyAsync(NantesManifest("96-query-exposures.yaml"));
        await ApplyAsync(NantesManifest("97-rss-producer.yaml"));

        // Install the RSS unit only. The alerts feed and the private Hindsight Store would change the experiment.
        for (var index = 0; index < 2; index++)
        {
            var declaration = NantesManifest("98-knowledge.yaml", index);
            var definition = JsonNode.Parse(declaration.Definition.GetRawText())!;
            var units = (definition["content"] ?? definition)["units"]!.AsArray();
            var news = units.Single(unit => (unit!["key"] ?? unit["unit"])!.GetValue<string>() == "actualites");
            foreach (var other in units.Where(unit => unit != news).ToArray())
                units.Remove(other);
            if (definition["toolOffers"] is JsonArray offers)
            {
                var newsOffer = offers.Single(offer => offer!["unit"]!.GetValue<string>() == "actualites");
                foreach (var other in offers.Where(offer => offer != newsOffer).ToArray())
                    offers.Remove(other);
            }
            await ApplyAsync(declaration with { Definition = JsonSerializer.SerializeToElement(definition) });
        }

        var address = new ScopedResourceAddress(Owner, ResourceNamespace.Default, KnowledgeKinds.Binding, "nantes-metropole-knowledge-local");
        var saved = await services.GetRequiredService<KnowledgeBindingService>().GetAsync(address, ct);
        var publication = saved.Value.ToolOfferPublications.Single();
        var tool = publication.Operations.Single();
        Assert.AreEqual("actualites", tool.UnitKey);
        Assert.AreEqual("query", tool.Name);
        Assert.AreEqual(saved.Value.Definition.Units.Single().PublishedQueryTool!.Name, tool.Contract.Source.Address.Name);
        var provider = await services.GetRequiredService<KnowledgeContextProviderService>().PublishAsync(address,
            new("news", tool.UnitUid, tool.Operation, Empty, "/result/page/documents", 4096), saved.ETag, ct);
        var exact = new RuntimeBoundResourceReference(address, saved.Value.Uid);
        return (new("nantes", true, exact, ToolOfferDigest: publication.Digest, Operations: [new(tool.UnitUid, tool.Name)]),
            new("nantes", true, exact, ContextProviders: [provider.Digest]));

        async Task ApplyAsync(BootstrapResourceDocument declaration) =>
            Assert.AreEqual(BootstrapResourceApplyResult.Created,
                await handlers[declaration.Kind].ApplyAsync(declaration, operation, ct), declaration.Metadata.Name);
    }

    private static async Task<AgentResource> NantesAgentAsync(IServiceProvider services, string name, CancellationToken ct,
        bool http = false, RuntimeKnowledgeRequirement? knowledge = null)
    {
        var agents = services.GetRequiredService<AgentManagementService>();
        var agent = await agents.PutAgentAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = name },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = name,
                Instructions = http || knowledge is not null ? "Read the supplied news and answer with citations." : "Repeat the question unchanged.",
                ModelProfile = new("reasoning-default", Owner),
                RuntimeProfile = new("maf-builtin", Owner),
                Tools = http ? [new("agentstration.http.get", Owner)] : [],
                Knowledge = knowledge is null ? [] : [knowledge]
            }
        }, null, true, ct);
        await agents.EnsureExecutionRevisionAsync(agent.Value.Namespace, agent.Value.Name, Owner, agent.Value.Generation, ct);
        Assert.AreEqual(1L, agent.Value.Generation);
        return agent.Value;
    }

    private async Task VerifyNantesComparisonsAsync(HttpClient client, RuntimeRun direct, RuntimeRun cold,
        RuntimeRun warm, RuntimeRun prepared, FlowRun httpFlow, FlowRun queryFlow, FlowRun acquisition, CancellationToken ct)
    {
        ExecutionComparisonReference[] references =
        [
            new("AgentRun", Owner.Value, direct.Id), new("AgentRun", Owner.Value, cold.Id),
            new("AgentRun", Owner.Value, warm.Id), new("AgentRun", Owner.Value, prepared.Id),
            new("FlowRun", Owner.Value, httpFlow.Id), new("FlowRun", Owner.Value, queryFlow.Id),
            new("FlowRun", Owner.Value, acquisition.Id)
        ];
        var agents = await CompareNantesAsync(client, references[..4], ct);
        var flows = await CompareNantesAsync(client, references[4..6], ct);
        var mixed = await CompareNantesAsync(client, references, ct);
        if (TestContext.TestResultsDirectory is { } directory)
        {
            var path = Path.Combine(directory, "nantes-comparison.json");
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(mixed, JsonSerializerOptions.Web), ct);
            TestContext.AddResultFile(path);
        }
        CollectionAssert.AreEqual(agents.Runs.Concat(flows.Runs).Select(run => run.Direct.ProviderTotal.Value).ToArray(),
            mixed.Runs.Take(6).Select(run => run.Direct.ProviderTotal.Value).ToArray());
        Assert.AreEqual(0L, mixed.Runs[6].Direct.ProviderTotal.Value, JsonSerializer.Serialize(new
        {
            acquisition.TokenUsage.Direct,
            Steps = acquisition.Steps.Select(step => new { step.StepName, step.StepType, step.Status, step.Usage }),
            Tools = acquisition.DefinitionSnapshot.Graph?.Steps.OfType<ToolFlowStepDefinition>()
                .Select(step => new { step.Name, step.Tool.ResourceId, step.Tool.ScopeRef })
        }));
        int[] counts = [2, 2, 2, 1, 2, 3, 0];
        for (var index = 0; index < counts.Length; index++)
        {
            var row = mixed.Runs[index];
            var count = counts[index];
            Assert.AreEqual("Succeeded", row.Status);
            Assert.AreEqual(index switch { < 4 => "1", 6 => "2.0.0", _ => "1.0.0" }, row.Definition.Version);
            Assert.IsTrue(row.DurationMilliseconds >= 0);
            Assert.AreEqual(count, row.Direct.ObservedModelCalls);
            Assert.AreEqual(count * 11L, row.Direct.Input.Value);
            Assert.AreEqual(count * 4L, row.Direct.Output.Value);
            Assert.AreEqual(count * 15L, row.Direct.ProviderTotal.Value);
            Assert.AreEqual(index == 5 ? "Partial" : "Complete", row.Direct.ProviderTotal.Coverage);
            Assert.AreEqual(row.Direct.ProviderTotal.Coverage, row.Inclusive.ProviderTotal.Coverage);
            Assert.AreEqual(row.Direct.ProviderTotal.Value, row.Inclusive.ProviderTotal.Value);
            Assert.HasCount(count, row.DirectEvidence.ModelCalls.Items);
            if (count > 0) Assert.AreEqual(row.Direct.ProviderTotal.Value, row.DirectEvidence.ModelCalls.Items[^1].CumulativeProviderTotal);
            foreach (var call in row.DirectEvidence.ModelCalls.Items)
            {
                Assert.AreEqual(new ComparedCallTokens(11, 4, 15) { ComponentsMatchTotal = true }, call.Tokens);
                Assert.AreEqual("rss-fixture-v1", call.Model);
                Assert.AreEqual("fixture", call.ProviderContribution);
                Assert.AreEqual("reasoning-default", call.ModelProfile);
                Assert.IsNotNull(call.AgentRevisionUid);
            }
            Assert.AreEqual("Complete", row.DirectTools.Coverage, $"Direct Tool coverage for Run {index}");
            Assert.AreEqual(row.DirectTools.ObservedCalls, row.DirectTools.ObservedAttempts);
            Assert.IsTrue(row.DirectTools.EstimatedResultTokens > 0);
            Assert.AreEqual(index switch { 0 or 4 => 1, 6 => 3, _ => 2 }, row.DirectTools.ObservedCalls);
            Assert.AreEqual(row.DirectTools.ObservedCalls, row.DirectTools.AttemptsWithResultEstimate);
            if (index is 0 or 4)
            {
                Assert.IsTrue(row.HasUnknownToolConsumption);
                var http = row.DirectTools.Tools.Items.Single();
                Assert.AreEqual("http.get", http.Name);
                // Immediate AWP dispatch now preserves the model's call ID. Attribution uses that exact ID.
                var received = row.DirectEvidence.ModelCalls.Items[^1].ReceivedToolCallIds.Single();
                Assert.AreEqual(RuntimeToolCallIdentity.FromModelCallId("read-news").ToString(), received);
                Assert.AreEqual(received, http.Attempts.Items.Single().CallId);
                Assert.AreEqual(row.DirectEvidence.ModelCalls.Items[^1].Id, http.Attempts.Items.Single().FollowingModelCallId);
                Assert.AreEqual(15L, http.FollowingModelTotalTokens);
            }
            if (index is 1 or 2 or 3 or 5)
            {
                // Both the exposed Tool and its internal relay have estimates. Only a model-requested Tool returns to the model.
                var tools = row.DirectTools.Tools.Items;
                var relay = tools.Single(tool => tool.Name == "datasource.queries.execute-governed");
                Assert.IsNull(relay.FollowingModelTotalTokens);
                var exposed = tools.Single(tool => tool.Name == (index == 3 ? "nantes_news" : "nantes_actualites_query"));
                var final = row.DirectEvidence.ModelCalls.Items[^1];
                if (index == 3)
                {
                    Assert.IsEmpty(final.ReceivedToolCallIds);
                    Assert.IsNull(exposed.FollowingModelTotalTokens);
                }
                else
                {
                    Assert.AreEqual(final.ReceivedToolCallIds.Single(), exposed.Attempts.Items.Single().CallId);
                    if (index == 5)
                    {
                        // The deferred participant resumes under a distinct step execution. Do not infer cross-step attribution.
                        Assert.AreNotEqual(row.DirectEvidence.ModelCalls.Items[^2].StepExecutionId, final.StepExecutionId);
                        Assert.IsNull(exposed.FollowingModelTotalTokens);
                    }
                    else
                    {
                        Assert.AreEqual(15L, exposed.FollowingModelTotalTokens);
                        Assert.AreEqual(final.Id, exposed.Attempts.Items.Single().FollowingModelCallId);
                    }
                }
            }
        }
        var triggered = mixed.Runs[1];
        Assert.AreEqual("Complete", triggered.Inclusive.ModelCallCoverage);
        Assert.AreEqual("Complete", triggered.Preparation.EvidenceCoverage);
        Assert.AreEqual("Complete", triggered.Preparation.Attributed.ProviderTotal.Coverage);
        Assert.IsFalse(triggered.Preparation.ObservedReusedPublication);
        Assert.AreEqual(0L, triggered.Preparation.Attributed.ProviderTotal.Value);
        Assert.Contains(new ExecutionOverlap(1, 6, 2, 0), mixed.Overlaps);
        var orchestration = mixed.Runs[6];
        Assert.AreEqual("data-source-orchestration-builtin", orchestration.Definition.Id);
        var child = orchestration.Dependencies.Items.Single();
        Assert.AreEqual("ChildFlow", child.Kind);
        var detail = await client.GetFromJsonAsync<FlowRun>($"/api/flowRuns/{child.Child.RunId}", ct);
        Assert.IsNotNull(detail);
        Assert.AreEqual("http-operation-acquisition-builtin", detail.FlowId.ToString());
        var zero = new FlowRunTokenUsageTotal(0, 0, 0, FlowRunTokenUsageCoverage.Complete, 0, 0);
        Assert.AreEqual(new FlowRunTokenUsage(FlowRunTokenUsageState.Final, zero, zero), detail.TokenUsage);
        Assert.AreEqual(detail.TokenUsage, acquisition.TokenUsage);
        Assert.AreEqual(0, child.Direct.ObservedModelCalls);
        Assert.AreEqual(0L, child.Direct.ProviderTotal.Value);
        Assert.AreEqual("Complete", child.Direct.ProviderTotal.Coverage);
        Assert.Contains("NoModelCalls", child.Direct.ProviderTotal.Provenance);
        var edge = triggered.Dependencies.Items.Single(item => item.Kind == "KnowledgePreparation");
        Assert.AreEqual(references[6], edge.Child);
        Assert.AreEqual(child.Child, triggered.Dependencies.Items.Single(item => item.Kind == "ChildFlow").Child);
        Assert.IsEmpty(triggered.Preparation.PriorObservations);
        var reused = mixed.Runs[2].Preparation;
        Assert.IsTrue(reused.ObservedReusedPublication);
        Assert.AreEqual(references[6], reused.PriorObservations.Single().Reference);
        Assert.AreEqual(0L, reused.PriorObservations.Single().ObservedDirect.ProviderTotal.Value);
        Assert.IsTrue(mixed.Runs[3].Preparation.ObservedReusedPublication);
        Assert.IsTrue(mixed.Runs[5].Preparation.ObservedReusedPublication);
        Assert.AreEqual(mixed.Runs[0].Definition.RevisionUid, mixed.Runs[4].DirectEvidence.ModelCalls.Items[0].AgentRevisionUid);
        Assert.AreEqual(mixed.Runs[1].Definition.RevisionUid, mixed.Runs[2].Definition.RevisionUid);
        Assert.AreEqual(mixed.Runs[2].Definition.RevisionUid, mixed.Runs[5].DirectEvidence.ModelCalls.Items[^1].AgentRevisionUid);
        Assert.AreEqual(0m, agents.Runs[2].Deltas!.Direct.ProviderTotal.Absolute);
        Assert.IsNull(flows.Runs[1].Deltas!.Direct.ProviderTotal.Absolute);
        Assert.AreEqual("partial_coverage", flows.Runs[1].Deltas!.Direct.ProviderTotal.Reason);
    }

    private static async Task<ExecutionComparison> CompareNantesAsync(HttpClient client,
        ExecutionComparisonReference[] selected, CancellationToken ct)
    {
        using var reply = await client.PostAsJsonAsync("/api/execution-comparisons/query",
            new ExecutionComparisonRequest(selected, 0), ct);
        Assert.AreEqual(HttpStatusCode.OK, reply.StatusCode, await reply.Content.ReadAsStringAsync(ct));
        var comparison = (await reply.Content.ReadFromJsonAsync<ExecutionComparison>(ct))!;
        CollectionAssert.AreEqual(selected, comparison.Runs.Select(run => run.Reference).ToArray());
        return comparison;
    }

    private sealed class FrozenRssTransport : IHttpMessageHandlerBuilderFilter
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            if (builder.Name is "agentstration-tool-http-get" or "IHttpContentFetcher") builder.PrimaryHandler = new FeedHandler(this);
        };

        private sealed class FeedHandler(FrozenRssTransport transport) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.AreEqual(HttpMethod.Get, request.Method);
                Assert.AreEqual(NantesUrl, request.RequestUri!.AbsoluteUri);
                Interlocked.Increment(ref transport.calls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(NantesFeed, Encoding.UTF8, "application/rss+xml")
                });
            }
        }
    }

    private sealed class NantesFixtureModel : IChatClientResolver, IChatClient
    {
        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default)
        {
            Assert.AreEqual("reasoning-default", modelProfileName);
            return ValueTask.FromResult<IChatClient>(this);
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var history = messages.ToArray();
            var question = history.Last(message => message.Role == ChatRole.User).Text;
            Assert.Contains(NantesQuestion, question);
            var result = history.SelectMany(message => message.Contents).OfType<FunctionResultContent>().SingleOrDefault();
            var tool = options?.Tools?.OfType<AIFunctionDeclaration>().SingleOrDefault();
            if (tool is null)
            {
                if (options?.Instructions?.Contains("Repeat the question", StringComparison.Ordinal) == true)
                    return Answer(NantesQuestion);
                return Answer(FromDocuments(JsonSerializer.Deserialize<JsonElement>(history.First().Text)));
            }
            if (result is null)
            {
                Assert.IsTrue(tool.Name is "http.get" or "nantes_actualites_query");
                if (question.Contains("[text-only]", StringComparison.Ordinal))
                {
                    Assert.AreEqual("nantes_actualites_query", tool.Name);
                    return Answer("Je vais consulter nantes_actualites_query.");
                }
                var arguments = new Dictionary<string, object?>();
                if (tool.Name == "http.get") arguments.Add("url", NantesUrl);
                return Reply(new(ChatRole.Assistant, [new FunctionCallContent("read-news", tool.Name, arguments)]),
                    question.Contains("[stop]", StringComparison.Ordinal) ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls);
            }

            var payload = JsonSerializer.SerializeToElement(result.Result);
            if (tool.Name == "http.get")
            {
                var xml = payload.GetProperty("content").GetString();
                Assert.IsNotNull(xml);
                var received = XDocument.Parse(xml);
                var links = received.Descendants("link").Select(link => link.Value).ToArray();
                var expected = XDocument.Parse(NantesFeed).Descendants("link").Select(link => link.Value).ToArray();
                Assert.HasCount(expected.Length, links);
                Assert.HasCount(expected.Length, links.Distinct(StringComparer.Ordinal).ToArray());
                var normalized = xml;
                for (var index = 0; index < links.Length; index++)
                {
                    AssertNantesHandle(links[index]);
                    normalized = normalized.Replace($"<link>{links[index]}</link>", $"<link>{expected[index]}</link>", StringComparison.Ordinal);
                }
                Assert.AreEqual(NantesFeed, normalized);
                var articles = received.Descendants("item").Select(item => new Article(
                    item.Element("title")!.Value, item.Element("description")!.Value, item.Element("link")!.Value,
                    DateTimeOffset.Parse(item.Element("pubDate")!.Value, CultureInfo.InvariantCulture)));
                return Answer(SelectArticle(articles, links[1]));
            }
            return Answer(FromDocuments(payload.GetProperty("result").GetProperty("page").GetProperty("documents"), byReference: true));
        }

        private sealed record Article(string Title, string Description, string Link, DateTimeOffset PublishedAt);

        private static string FromDocuments(JsonElement documents, bool byReference = false)
        {
            var articles = documents.EnumerateArray()
                .Select(document => document.GetProperty("value").Deserialize<Article>(JsonSerializerOptions.Web)!).ToArray();
            if (!byReference) return SelectArticle(articles);
            foreach (var article in articles) AssertNantesHandle(article.Link, document: true);
            return SelectArticle(articles, articles.Single(article => article.Title == "Nantes ferry").Link);
        }

        private static string SelectArticle(IEnumerable<Article> articles, string ferryLink = "https://example.test/ferry")
        {
            var items = articles.ToArray();
            Assert.HasCount(2, items);
            Assert.Contains(new Article("Nantes ferry", "Winter timetable", ferryLink,
                new DateTimeOffset(2026, 11, 16, 22, 30, 0, TimeSpan.Zero)), items);
            var selected = items.Single(article => article.PublishedAt.UtcDateTime.Date == new DateTime(2026, 11, 17, 0, 0, 0, DateTimeKind.Utc));
            return FormattableString.Invariant($"{selected.Title} | {selected.Description} | {selected.PublishedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ} | {selected.Link}");
        }

        private static Task<ChatResponse> Answer(string text) => Reply(new(ChatRole.Assistant, text), ChatFinishReason.Stop);

        private static Task<ChatResponse> Reply(ChatMessage message, ChatFinishReason reason) =>
            Task.FromResult(new ChatResponse(message)
            {
                ModelId = "rss-fixture-v1",
                FinishReason = reason,
                Usage = new() { InputTokenCount = 11, OutputTokenCount = 4, TotalTokenCount = 15 }
            });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ModelChatClientMetadata) ? new ModelChatClientMetadata(
                "reasoning-default", "offline", "fixture", "fixture", "rss-fixture-v1") :
            serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }
}
