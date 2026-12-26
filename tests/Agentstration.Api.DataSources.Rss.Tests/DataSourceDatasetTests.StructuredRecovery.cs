using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Artifacts;
using Agentstration.Artifacts.Contracts;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task StructuredRssRetainsOneQueryablePublicationWhenArtifactAcknowledgementIsLost()
    {
        StructuredStorageFixture.RequirePostgreSql();
        LostAcknowledgement? registrar = null;
        await using var factory = Factory().WithWebHostBuilder(builder => builder
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" }))
            .ConfigureServices(services =>
            {
                services.RemoveAll<IStoredArtifactRegistrar>();
                services.AddSingleton<IStoredArtifactRegistrar>(provider =>
                    registrar = new(provider.GetRequiredService<ArtifactManagementService>()));
            }));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var fixture = await PrepareAsync(services, declareAcquisitionOutput: false,
            operationResult: JsonSerializer.SerializeToElement(new { mediaType = "application/rss+xml", content = RssTransformationTestData.Feed(2) }));
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, postgres: true, legacyCollections: false);
        var schemas = services.GetServices<IBootstrapResourceHandler>().Single(handler => handler.Kind == "Schema");
        foreach (var declaration in RssTransformationTestData.Declarations)
            await schemas.ApplyAsync(declaration, RssTransformationTestData.Operation(Owner), default);

        var source = new SchemaBinding { Reference = new() { Name = "rss-2-0-json", Version = "1.0.0", ScopeRef = Owner } };
        var draft = new DataMaterializationPreviewRequest(new(source), Owner, ResourceNamespace.Default);
        var preview = await services.GetRequiredService<DataMaterializationService>().PreviewAsync(draft, default);
        Assert.IsNotNull(preview.Fingerprint, JsonSerializer.Serialize(preview.Diagnostics));
        Assert.AreEqual("/items", preview.Selection?.SourcePointer);
        var confirm = new ConfirmDataMaterializationRequest(new("rss-records", "RSS records", "1.0.0", draft, preview.Fingerprint),
            NewSpace: new("rss-records", "RSS records", Owner, NewProfile: storage.Profile("RSS records")), ModelVersion: "1.0.0",
            TechnicalAdaptation: new() { Name = "rss-2-0-mapping", Version = "1.0.0", ScopeRef = Owner },
            SharedSchema: new("rss-model", "RSS model", "1.0.0"));
        var bindings = services.GetRequiredService<DataMaterializationBindingService>();
        var plan = await bindings.ConfirmAsync(confirm, default);
        Assert.AreEqual(plan, await bindings.ConfirmAsync(confirm, default));
        var sources = services.GetRequiredService<DataSourceManagementService>();
        var desired = Source("rss-primary", fixture, JsonSerializer.SerializeToElement(new { dataset = "rss" }));
        var primary = await sources.CreateAsync(desired with
        {
            Definition = desired.Definition with { Dataset = desired.Definition.Dataset! with { Storage = null, Structured = plan } }
        }, default);

        // Both configurations may reuse the model before a producer reserves this write scope.
        var stores = services.GetRequiredService<StoreService>();
        var original = await stores.ResolveAsync(plan.Destination, plan.EntitySetUid, default);
        var reused = await bindings.BindAsync(new(plan.Materialization!, plan.Destination, plan.EntitySetUid,
            TechnicalAdaptation: plan.TechnicalAdaptation), default);
        var secondaryDefinition = desired with
        {
            Metadata = new() { Name = "rss-secondary" },
            Definition = desired.Definition with { Dataset = desired.Definition.Dataset! with { Storage = null, Structured = reused } }
        };
        var secondary = await sources.CreateAsync(secondaryDefinition, default);
        var edited = await sources.PutAsync(secondary.Value.Namespace, secondary.Value.Name, Owner,
            secondary.Value.Definition with { DisplayName = "Edited secondary" }, secondary.ETag, default);
        await sources.DeleteAsync(edited.Value.Namespace, edited.Value.Name, Owner, edited.ETag, default);
        var current = await stores.ResolveAsync(plan.Destination, plan.EntitySetUid, default);
        Assert.AreEqual(original.Space.Uid, current.Space.Uid);
        Assert.AreEqual(original.Space.Generation, current.Space.Generation);
        Assert.IsNotNull(original.Space.Definition.ProfileVersion);
        Assert.AreEqual(original.Space.Definition.ProfileVersion, current.Space.Definition.ProfileVersion);
        Assert.AreEqual(original.Revision.Uid, current.Space.ModelRevisions.Single().Uid);
        Assert.AreEqual(original.Revision.Model.DefinitionHash, current.Revision.Model.DefinitionHash);

        var acquired = await AcquireAsync(client, primary.Value.Name);
        Assert.AreEqual(DataSourceAcquisitionState.Succeeded, acquired.State, acquired.ErrorCode);
        Assert.IsNotNull(registrar);
        Assert.HasCount(2, registrar.Registrations);
        Assert.IsNotNull(acquired.StructuredReceipt);
        Assert.HasCount(2, acquired.StructuredReceipt.Members);
        var accepted = acquired.Dataset!.StructuredIngestion!;
        Assert.AreEqual(plan.Materialization, accepted.Materialization);
        Assert.AreEqual(plan.Destination, accepted.Destination);
        Assert.AreEqual(plan.TechnicalAdaptation!.Version, accepted.Adaptation!.Declaration.Source!.Version);
        Assert.AreEqual(AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(
            new { accepted.Adaptation.Declaration.DefinitionHash, accepted.Adaptation.EngineContractDigest }, JsonSerializerOptions.Web)),
            acquired.StructuredReceipt.AdaptationDigest);
        foreach (var (artifact, publication) in registrar.Registrations)
        {
            Assert.AreEqual(acquired.Manifest!.Artifacts.Single().ArtifactId, artifact.ArtifactId.ToString());
            Assert.AreEqual(acquired.StructuredReceipt.PublicationId, publication.PublicationId);
            Assert.AreEqual(acquired.StructuredReceipt.Digest, publication.PublicationDigest);
            Assert.AreEqual(acquired.StructuredReceipt.MappingDigest, publication.MappingDigest);
            Assert.AreEqual(acquired.StructuredReceipt.AdaptationDigest, publication.AdaptationDigest);
            CollectionAssert.AreEqual(acquired.StructuredReceipt.Members.Select(member => new StoreMaterializedRecord(member.Id, member.ContentDigest)).ToArray(),
                publication.Members.ToArray());
        }
        using (services.GetRequiredService<IRequestContextScopeFactory>().Push(fixture.Context))
        {
            var run = (await services.GetRequiredService<IFlowRepository>().GetRunExactAsync(acquired.ScopeRef!.Value, acquired.FlowRunId, default))!.Value;
            Assert.AreEqual(1, run.Steps.Count(step => step.ChildFlowRunId is not null));
            Assert.AreEqual(1, run.Steps.Single(step => step.StepName == "publication-prepare").OperationProgress!.Attempt);
            Assert.AreEqual(1, run.Steps.Single(step => step.StepName == "publication-seal").OperationProgress!.Attempt);
            Assert.AreEqual(2, run.Steps.Single(step => step.StepName == "publication-register").OperationProgress!.Attempt);
        }

        // ADR-0313 reserves this scope for the first producer. Rejection must preserve its seal.
        var denied = await Assert.ThrowsAsync<DataSourceValidationException>(() => sources.CreateAsync(secondaryDefinition, default));
        Assert.AreEqual("store_producer_write_denied", denied.Code);
        var published = await stores.ResolveAsync(plan.Destination, plan.EntitySetUid, default);
        Assert.AreEqual(original.Space.Uid, published.Space.Uid);
        Assert.AreEqual(original.Revision.Uid, published.Revision.Uid);
        Assert.AreEqual(original.Revision.Model.DefinitionHash, published.Revision.Model.DefinitionHash);
        Assert.AreEqual(original.Space.Definition.ProfileVersion, published.Space.Definition.ProfileVersion);
        var producer = published.Space.Producers.Single();
        Assert.AreEqual(primary.Value.Uid, producer.Configuration.Producer.Uid);
        Assert.AreEqual(acquired.Uid, producer.Publication!.ExecutionUid);
        Assert.IsTrue(producer.Publication.References(acquired.StructuredReceipt.PublicationId, acquired.StructuredReceipt.Digest));

        await CheckRetainedQueryToolAsync(client, services, acquired);
        await CheckBorrowedSnapshotAsync(services, acquired);
    }

    private static async Task CheckRetainedQueryToolAsync(HttpClient client, IServiceProvider services, DataSourceAcquisitionResource acquired)
    {
        var selection = (await services.GetRequiredService<DataSourceDocumentAccessService>().DescribeAsync(default, acquired.Name, default)).Selection;
        var queries = services.GetRequiredService<DataSourceQueryService>();
        var query = await queries.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceQuery,
            ScopeRef = Owner,
            Metadata = new() { Name = "one-rss-item" },
            Definition = new()
            {
                DisplayName = "One RSS item",
                Selection = selection,
                Query = StructuredStorageFixture.Json("""{"$filter":"title eq 'Item 1'","$select":"title"}""")
            }
        }, default);
        var version = await queries.PublishAsync(Owner, query.Value.Namespace, query.Value.Name, "1.0.0", query.ETag, default);
        var reference = new DataSourceQueryReference { Query = new(query.Value.Name, Owner, query.Value.Namespace), QueryUid = query.Value.Uid };
        var tool = await services.GetRequiredService<DataSourceQueryToolService>().PublishAsync(reference,
            new("rss-title", "RSS title", "1.0.0", version.Version), default);
        using var response = await client.PostAsJsonAsync($"/api/tools/{tool.Name}/run?scopeRef=/instance",
            new RunToolRequest(Empty, ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var run = (await response.Content.ReadFromJsonAsync<RunToolResponse>())!;
        Assert.AreEqual("completed", run.Status, JsonSerializer.Serialize(run));
        var result = run.Output!.Value.Deserialize<DataSourceQueryExecutionResult>(JsonSerializerOptions.Web)!;
        Assert.AreEqual(version.Uid, result.QueryVersionUid);
        Assert.AreEqual(acquired.Uid, result.Result.AcquisitionUid);
        Assert.AreEqual(acquired.StructuredReceipt!.PublicationId, result.Result.PublicationId);
        Assert.AreEqual(acquired.Manifest!.Artifacts.Single().ArtifactId, result.Result.ArtifactId);
        Assert.IsTrue(JsonElement.DeepEquals(StructuredStorageFixture.Json("""{"title":"Item 1"}"""),
            result.Result.Page.Documents.Single().Value));

        var flows = services.GetRequiredService<FlowService>();
        var flow = await flows.CreateExactAsync(Owner, new CreateFlowCommand("named-query-consumer", null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []), Graph: new()
            {
                EntryStep = "input",
                InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }),
                Steps = [new InputFlowStepDefinition { Name = "input" },
                    new ToolFlowStepDefinition { Name = "invoke", Tool = new(tool.Name, ScopeRef: Owner), ArgumentsMapping = Empty },
                    new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.invoke.output}") }],
                Transitions = [new("input-tool", "input", "completed", "invoke"), new("tool-output", "invoke", "success", "output")]
            }), default, default);
        _ = await flows.PublishVersionExactAsync(Owner, flow.Value.Id, "1.0.0", true, default);
        using var runResponse = await client.PostAsJsonAsync("/api/flows/named-query-consumer/runs?scopeRef=/instance",
            new CreateFlowRunRequest(Empty, "1.0.0") { DefinitionScopeRef = Owner, ExecutionScopeRef = Owner });
        Assert.AreEqual(HttpStatusCode.Accepted, runResponse.StatusCode, await runResponse.Content.ReadAsStringAsync());
        var flowRun = (await runResponse.Content.ReadFromJsonAsync<FlowRun>())!;
        for (var i = 0; i < 600 && flowRun.Status is FlowRunStatus.Pending or FlowRunStatus.Running; i++)
        {
            await Task.Delay(20);
            flowRun = (await client.GetFromJsonAsync<FlowRun>($"/api/flowRuns/{flowRun.Id}"))!;
        }
        Assert.AreEqual(FlowRunStatus.Succeeded, flowRun.Status, JsonSerializer.Serialize(flowRun));
        var output = flowRun.Output!.Value.Deserialize<DataSourceQueryExecutionResult>(JsonSerializerOptions.Web)!;
        Assert.AreEqual(result.QueryVersionUid, output.QueryVersionUid);
        Assert.AreEqual(result.Result.PublicationId, output.Result.PublicationId);
        Assert.AreEqual(result.Result.ArtifactId, output.Result.ArtifactId);
        Assert.IsTrue(JsonElement.DeepEquals(result.Result.Page.Documents.Single().Value, output.Result.Page.Documents.Single().Value));
    }

    private static async Task CheckBorrowedSnapshotAsync(IServiceProvider services, DataSourceAcquisitionResource acquired)
    {
        var source = await services.GetRequiredService<ProjectionCompositionService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.Projection,
            Metadata = new() { Name = "rss-history" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "RSS history",
                DataSources = [new() { Name = "feed", DataSource = new(acquired.DataSourceName, Owner), MaximumAge = TimeSpan.FromHours(1) }],
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner }
            }
        }, default);
        var id = new ProjectionId(source.Value.Name, ScopeRef: Owner);
        var projected = await services.GetRequiredService<KnowledgeProjectionService>().StartAsync(id, new() { IdempotencyKey = "retained-feed" }, default);
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, projected.Value.State, projected.Value.ErrorMessage);
        var snapshot = (await services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(id, default))!.Snapshot;
        var contribution = new KnowledgeContributionSelection("feed", acquired.DataSourceUid);
        var retained = snapshot.Artifacts.Single(artifact => artifact.Contribution == contribution);
        Assert.IsTrue(retained.BorrowedPublication);
        Assert.AreEqual(acquired.Manifest!.Artifacts.Single().ArtifactId, retained.ArtifactId);
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(acquired.Publication!.Store),
            JsonSerializer.SerializeToElement(retained.Content!.Store)));
        var access = services.GetRequiredService<KnowledgeAccessService>();
        var first = await access.QueryDocumentsAsync(id, new()
        {
            Contribution = contribution,
            SnapshotId = snapshot.Name,
            Query = StructuredStorageFixture.Json("""{"$select":"title","$orderby":"title"}"""),
            PageSize = 1
        }, default);
        Assert.AreEqual("Item 0", first.DocumentPage!.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsNotNull(first.NextCursor);
        var second = await access.QueryDocumentsAsync(id, new() { Cursor = first.NextCursor, Contribution = contribution }, default);
        Assert.AreEqual("Item 1", second.DocumentPage!.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsNull(second.NextCursor);
    }

    private sealed class LostAcknowledgement(IStoredArtifactRegistrar inner) : IStoredArtifactRegistrar
    {
        public List<(FlowRunArtifactResource Artifact, StoreMaterializationReference Publication)> Registrations { get; } = [];

        public async Task<FlowRunArtifactResource> RegisterStoredAsync(RegisterStoredArtifactRequest request, CancellationToken token)
        {
            var result = await inner.RegisterStoredAsync(request, token);
            Registrations.Add((result, request.Materialization.Publication!.Store!));
            if (Registrations.Count == 1)
                throw new StorageException("storage_publication_unavailable", "Injected lost acknowledgement.", 503);
            return result;
        }
    }
}
