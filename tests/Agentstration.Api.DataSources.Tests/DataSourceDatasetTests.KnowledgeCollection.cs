using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Declarative;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Stores;
using Agentstration.Web.Console;
using Agentstration.Web.Features.Flows.Designer;
using Agentstration.Web.FlowDesigner.Backend;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow("replacement")]
    [DataRow("mid-page")]
    [DataRow("expired")]
    [DataRow("withdrawn")]
    [DataRow("revoked")]
    [DataRow("steady")]
    [DataRow("initial")]
    [DataRow("refresh")]
    [DataRow("refresh-disabled")]
    public async Task RetainedKnowledgeCollectionReopensItsExactAcquisition(string scenario)
    {
        StructuredStorageFixture.RequirePostgreSql();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var clock = new CollectionClock();
        await using var factory = Factory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" }));
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                UsePagedStoreQueries(services);
                if (scenario == "revoked")
                    services.Replace(ServiceDescriptor.Singleton<IResourceAccessPolicyService, CollectionAccessPolicy>());
            });
        });
        var services = factory.Services;
        var gateway = (PagedAcquisitionGateway)services.GetRequiredService<IStorePublicationQuery>();
        gateway.PreserveCursors = true;
        var fixture = await PrepareInputsAsync();
        using var context = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, Owner, true, legacyCollections: false, clock: clock);
        var itemSchema = StructuredStorageFixture.Json("""
            {"type":"object","properties":{"label":{"type":"string"},"edition":{"type":"string"}},"required":["label","edition"]}
            """);
        var arraySchema = JsonSerializer.SerializeToElement(new { type = "array", items = itemSchema });
        var sourceSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { specimens = arraySchema },
            required = new[] { "specimens" }
        });
        var logical = StructuredStorageFixture.InlineSchema(sourceSchema);
        var destination = await storage.AdoptAsync(services, Owner, "colored-specimens", logical,
            ["label", "edition"], "/specimens", pinProfileModel: true);
        var freshness = scenario is "initial" or "refresh" or "refresh-disabled";
        if (freshness)
        {
            var mappings = services.GetRequiredService<DataMaterializationService>();
            var draft = new DataMaterializationPreviewRequest(new(logical, new("/specimens", [new("label"), new("edition")])),
                Owner, destination.Destination.Address.Namespace);
            var preview = await mappings.PreviewAsync(draft, ct);
            Assert.IsNotNull(preview.Fingerprint, JsonSerializer.Serialize(preview.Diagnostics));
            var mapping = await mappings.PublishAsync(new("specimen-mapping", "Specimen mapping", "1.0.0", draft, preview.Fingerprint), ct);
            destination = new(destination.Destination, destination.EntitySetUid) { Materialization = mapping };
        }
        var prepared = Source("colored-specimens", fixture, JsonSerializer.SerializeToElement(new { dataset = "colors" }));
        var source = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(prepared with
        {
            Definition = prepared.Definition with
            {
                Dataset = prepared.Definition.Dataset! with
                {
                    Storage = null,
                    Structured = destination,
                    Lifecycle = new() { KeepHistory = true, HistoryRetention = TimeSpan.FromDays(1) }
                }
            }
        }, ct);

        if (freshness)
        {
            var destinationAddress = destination.Destination.Address;
            var store = await services.GetRequiredService<StoreService>().GetAsync(Owner, destinationAddress.Namespace, destinationAddress.Name, ct);
            await services.GetRequiredService<StoreProducerRegistry>().ConfigureAsync(destinationAddress, Guid.NewGuid(),
                new(new(new(Owner, source.Value.Namespace, source.Value.Kind, source.Value.Name), source.Value.Uid, source.Value.Generation),
                    new(destination.EntitySetUid), new(TimeSpan.FromMinutes(1), scenario != "refresh-disabled"),
                    destination.Materialization), store.ETag, ct);
        }
        DataSourceAcquisitionResource? initial = null;
        if (scenario != "initial")
        {
            await using var worker = await AwpTestWorker.StartAsync(factory);
            initial = await AcquireAsync(client, source.Value.Name);
        }

        var queryService = services.GetRequiredService<DataSourceQueryService>();
        var query = await queryService.EnsureDefaultAsync(Owner, new(source.Value.Name, Owner, source.Value.Namespace), source.Value.Uid, ct);
        Assert.IsNotNull(query);
        var queryTools = services.GetRequiredService<DataSourceQueryToolService>();
        var exposure = await queryTools.SetExposureAsync(query, true, null, ct);
        Assert.IsNotNull(exposure.Tool);
        var operation = new StoreOperationRequirement("query");
        var knowledge = services.GetRequiredService<KnowledgeDefinitionService>();
        var defined = await knowledge.CreateAsync(new("specimen-catalog",
            new("Specimen catalog", [new("specimens", "Specimens", true, new([operation]))]), Owner), ct);
        var address = new ScopedResourceAddress(Owner, defined.Value.Namespace, defined.Value.Kind, defined.Value.Name);
        var version = await knowledge.PublishAsync(address, "1.0.0", defined.ETag, ct);
        var unit = version.Value.Units.Single();
        var bindingService = services.GetRequiredService<KnowledgeBindingService>();
        var binding = await bindingService.CreateAsync(new("specimen-local", new(
            KnowledgeDefinitionService.Reference(version.Value), new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None),
            [new(unit.Uid, [operation], DataSource: new(new(Owner, source.Value.Namespace, source.Value.Kind, source.Value.Name),
                source.Value.Uid, source.Value.Generation), PublishedQueryTool: exposure.Tool)]), Owner), ct);
        var bindingAddress = new ScopedResourceAddress(Owner, binding.Value.Namespace, binding.Value.Kind, binding.Value.Name);
        var offerService = services.GetRequiredService<KnowledgeToolOfferService>();
        var proposal = await offerService.PreviewAsync(bindingAddress, ct);
        var reviewed = await offerService.PublishAsync(bindingAddress, new(proposal.Digest, [new(unit.Uid, operation)]), binding.ETag, ct);
        const string flowName = "read-specimen-collection";
        var midPage = scenario == "mid-page";
        var graph = CollectionGraph(binding.Value.Name, reviewed, midPage ? 2 : 1);
        var resource = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = FlowResourceKinds.Flow,
            Metadata = new() { Name = flowName },
            Definition = JsonSerializer.SerializeToElement(new DeclarativeFlowDefinition
            {
                DisplayName = "Read specimens",
                Version = "1.0.0",
                Publish = true,
                Activate = true,
                Spec = new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input)], []),
                Graph = graph
            }, JsonSerializerOptions.Web)
        };
        var flowService = services.GetRequiredService<FlowService>();
        var graphValidator = services.GetRequiredService<IFlowDefinitionValidator>();
        var catalog = services.GetRequiredService<FlowCollectionSourceCatalog>();
        var flowHandler = new FlowBootstrapResourceHandler(flowService, graphValidator, clock, catalog);
        var bootstrap = new BootstrapResourceOperationContext("retained-collection", AppContext.BaseDirectory, BootstrapProfileScope.Instance, null);
        var plan = await flowHandler.PlanAsync(resource, bootstrap, new BootstrapPlanningContext(), ct);
        Assert.AreEqual(BootstrapResourceDisposition.Create, plan.Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await flowHandler.ApplyAsync(resource, bootstrap, ct));

        if (scenario == "replacement")
        {
            var collection = graph.Steps.OfType<ForeachFlowStepDefinition>().Single();
            var inaccessible = await catalog.ValidateAsync(collection, ResourceScopeRef.Workspace(fixture.Context.WorkspaceId),
                ResourceNamespace.Default, ct);
            Assert.AreEqual("foreach_source_contract_unavailable", inaccessible?.Code);
            var choices = (await client.GetFromJsonAsync<FlowCollectionSourceChoice[]>("/api/flowCollectionSources", ct))!;
            var choice = choices.Single(item => item.Matches(collection.Source!, Owner, ResourceNamespace.Default));
            Assert.IsNotNull(FlowCollectionSourceContract.ItemSchema(choice.ResultSchema, collection.Source!.ArrayPath));
            var wrongArguments = collection with
            {
                Source = collection.Source with { Arguments = JsonSerializer.SerializeToElement("invalid") }
            };
            var invalidArguments = await catalog.ValidateAsync(wrongArguments, Owner, ResourceNamespace.Default, ct);
            Assert.AreEqual("foreach_source_arguments_invalid", invalidArguments?.Code);
            var versionUrl = $"/api/flows/{flowName}/versions/1.0.0?scopeRef=%2Finstance";
            var published = (await client.GetFromJsonAsync<FlowVersionResponse>(versionUrl, ct))!;
            var restored = published.Graph!.Steps.OfType<ForeachFlowStepDefinition>().Single().Source!;
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(collection.Source), JsonSerializer.SerializeToElement(restored)));
            Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await flowHandler.ApplyAsync(resource, bootstrap, ct));
            var replayed = (await client.GetFromJsonAsync<FlowVersionResponse>(versionUrl, ct))!;
            Assert.AreEqual(published.DefinitionHash, replayed.DefinitionHash);
            await VerifyDesignerBindingAsync(client, flowName, restored, ct);
            var invalid = graph with
            {
                Steps = graph.Steps.Select(step => step == collection ? collection with
                {
                    Source = collection.Source with { ArrayPath = ["missing"] }
                } : step).ToArray()
            };
            var errors = await graphValidator.ValidateAsync(invalid, new(true, new(fixture.Context.WorkspaceId), new(flowName))
            { OwnerScopeRef = Owner }, ct);
            Assert.IsTrue(errors.Issues.Any(issue => issue.Code == "foreach_source_array_missing" && issue.StepId == collection.Name));
            var malformed = resource with
            {
                Metadata = resource.Metadata with { Name = "invalid-specimen-collection" },
                Definition = JsonSerializer.SerializeToElement(new DeclarativeFlowDefinition
                {
                    DisplayName = "Invalid query binding",
                    Version = "1.0.0",
                    Publish = true,
                    Activate = true,
                    Spec = new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input)], []),
                    Graph = invalid
                }, JsonSerializerOptions.Web)
            };
            var rejected = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => flowHandler.ApplyAsync(malformed, bootstrap, ct));
            Assert.AreEqual("foreach_source_array_missing", rejected.Code);
            Assert.IsNull(await flowService.GetExactAsync(Owner, new(malformed.Metadata.Name), ct));
        }

        if (freshness || scenario == "steady")
        {
            if (initial is not null && freshness) clock.Advance(TimeSpan.FromMinutes(2));
            await using var worker = await AwpTestWorker.StartAsync(factory, clock: clock);
            await using var acquisitionWorker = freshness ? await AwpTestWorker.StartAsync(factory, clock: clock) : null;
            var before = gateway.Queries;
            var completed = await RunCollectionAsync();
            var acquisitions = await services.GetRequiredService<DataSourceAcquisitionService>()
                .ListAsync(source.Value.Namespace, source.Value.Name, Owner, ct);
            if (scenario == "refresh-disabled")
            {
                Assert.AreEqual(FlowRunStatus.Failed, completed.Status);
                Assert.AreEqual("knowledge_acquisition_disabled", completed.Error!.Code);
                Assert.HasCount(1, acquisitions);
                Assert.AreEqual(before, gateway.Queries);
                return;
            }
            Assert.AreEqual(FlowRunStatus.Succeeded, completed.Status, JsonSerializer.Serialize(completed.Error));
            var acquisition = acquisitions.OrderByDescending(item => item.CreatedAt).First();
            Assert.HasCount(scenario == "refresh" ? 2 : 1, acquisitions);
            if (scenario == "refresh") Assert.AreNotEqual(initial!.Uid, acquisition.Uid);
            Assert.AreEqual(DataSourceAcquisitionState.Succeeded, acquisition.State);
            var records = completed.Output!.Value.EnumerateArray().ToArray();
            Assert.HasCount(3, records);
            Assert.AreEqual(3, gateway.Queries - before, "Each page should make one provider query.");
            var documentService = services.GetRequiredService<DataSourceDocumentAccessService>();
            var admitted = await documentService.DescribeAsync(acquisition.Namespace, acquisition.Name, ct);
            var expected = await documentService.QueryAsync(admitted.Selection,
                new() { Profile = admitted.Selection.Contract.Profile, PageSize = 3, Query = Empty }, ct);
            CollectionAssert.AreEqual(expected.Page.Documents.Select(document => document.Value.GetRawText()).ToArray(),
                records.Select(record => record.GetRawText()).ToArray());
            return;
        }

        var a = initial!;
        var documents = services.GetRequiredService<DataSourceDocumentAccessService>();
        var description = await documents.DescribeAsync(a.Namespace, a.Name, ct);
        var ordinary = await documents.QueryAsync(description.Selection,
            new() { Profile = description.Selection.Contract.Profile, PageSize = 1, Query = Empty }, ct);
        Assert.IsNotNull(ordinary.NextCursor);
        var expectedA = await documents.QueryAsync(description.Selection,
            new() { Profile = description.Selection.Contract.Profile, PageSize = 3, Query = Empty }, ct);
        var orderedA = expectedA.Page.Documents.Select(document => document.Value.GetRawText()).ToArray();
        Assert.HasCount(3, orderedA);

        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = services.GetRequiredService<FlowRunService>();
        var assignments = services.GetRequiredService<RuntimeWorkerAssignmentService>();
        var scope = new FlowRunScope(fixture.Context.TenantId, new(fixture.Context.WorkspaceId), fixture.Context.PrincipalId)
        { LogicalScopeRef = Owner };
        string runId;
        ExecutionOriginEvidence? origin;
        string firstChild;
        DateTimeOffset? firstCompletedAt;
        var queriesBefore = gateway.Queries;
        await using (var first = await AwpTestWorker.StartAsync(factory, inner => new HoldCollectionPage(inner, paused, midPage)))
        {
            using var started = await client.PostAsJsonAsync($"/api/flows/{flowName}/runs",
                new CreateFlowRunRequest(Empty) { ExecutionScopeRef = Owner }, ct);
            Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync(ct));
            runId = (await started.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
            FlowRun prior;
            do
            {
                await Task.WhenAny(paused.Task, Task.Delay(25, ct));
                prior = (await runs.GetAsync(runId, scope, ct))!.Value;
                Assert.IsFalse(prior.Status.IsTerminal(), JsonSerializer.Serialize(prior.Error));
            }
            while (!paused.Task.IsCompleted);
            Assert.AreEqual(midPage ? 1 : 2, gateway.Queries - queriesBefore, "Read each requested page once before interruption.");
            origin = prior.VerifiedOrigin;
            Assert.IsNotNull(origin);
            Assert.AreEqual(fixture.Context.PrincipalId, origin.Identity.Uid);
            Assert.AreEqual(Owner, prior.Scope.AccessScopeRef);
            firstChild = prior.Steps.Single(step => step.StepName == "read").Process!.Units.Single().RunId;
            var completed = (await runs.GetAsync(firstChild, scope, ct))!.Value;
            Assert.AreEqual(FlowRunStatus.Succeeded, completed.Status);
            firstCompletedAt = completed.CompletedAt;
            var assignment = (await assignments.GetByTargetExactAsync(scope.ScopeRef, RuntimeAssignmentTargetKind.FlowRun, runId, ct))!.Value;
            await assignments.InterruptSupersededSessionsAsync(assignment.CurrentAttempt!.WorkerId, new(Guid.NewGuid()), ct);
        }

        if (scenario == "replacement" || midPage)
        {
            await using var publisher = await AwpTestWorker.StartAsync(factory);
            var b = await AcquireAsync(client, source.Value.Name);
            Assert.AreNotEqual(a.Uid, b.Uid);
            var head = await documents.ResolveAsync(description.Selection with
            { Mode = DataSourceDocumentSelectionModes.Latest, AcquisitionId = null, AcquisitionUid = null }, ct);
            Assert.AreEqual(b.Uid, head.AcquisitionUid);
            var current = await documents.QueryAsync(head.Selection,
                new() { Profile = head.Selection.Contract.Profile, PageSize = 3, Query = Empty }, ct);
            Assert.AreNotEqual(expectedA.PublicationId, current.PublicationId);
            Assert.AreNotEqual(expectedA.Page.Documents[0].Value.GetProperty("edition").GetString(),
                current.Page.Documents[0].Value.GetProperty("edition").GetString());
        }
        else if (scenario == "revoked")
            ((CollectionAccessPolicy)services.GetRequiredService<IResourceAccessPolicyService>()).DenyUse(binding.Value);
        else if (scenario == "withdrawn")
            await queryTools.SetExposureAsync(query, false, null, ct);
        clock.Advance(TimeSpan.FromMinutes(scenario == "expired" ? 21 : 5));

        var elapsed = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => documents.QueryAsync(description.Selection,
            new() { Profile = description.Selection.Contract.Profile, Cursor = ordinary.NextCursor }, ct));
        Assert.AreEqual("data_source_document_cursor_expired", elapsed.Code);

        queriesBefore = gateway.Queries;
        await Assert.ThrowsExactlyAsync<FlowRunNotFoundException>(() =>
            runs.ResumeCollectionAsync(runId, scope with { PrincipalId = Guid.NewGuid() }, ct));
        using var resumed = await client.PostAsync($"/api/flowRuns/{runId}/resume?scopeRef=%2Finstance", null, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, resumed.StatusCode, await resumed.Content.ReadAsStringAsync(ct));
        await using var replacement = await AwpTestWorker.StartAsync(factory, clock: clock);
        FlowRun result;
        do
        {
            await Task.Delay(25, ct);
            result = (await runs.GetAsync(runId, scope, ct))!.Value;
        }
        while (!result.Status.IsTerminal());
        Assert.IsTrue(ExecutionOriginEvidence.SameInvocation(origin, result.VerifiedOrigin));
        Assert.AreEqual(Owner, result.Scope.AccessScopeRef);
        Assert.AreEqual(fixture.Context.WorkspaceId, result.Scope.WorkspaceId.Value);
        if (scenario != "replacement" && !midPage)
        {
            Assert.AreEqual(FlowRunStatus.Failed, result.Status, JsonSerializer.Serialize(result.Error));
            Assert.AreEqual(scenario switch
            {
                "expired" => "foreach_source_lease_expired",
                "revoked" => "knowledge_collection_access_denied",
                _ => "knowledge_collection_offer_unavailable"
            }, result.Error!.Code);
            Assert.AreEqual(queriesBefore, gateway.Queries);
            return;
        }
        Assert.AreEqual(FlowRunStatus.Succeeded, result.Status, JsonSerializer.Serialize(result.Error));
        Assert.AreEqual(midPage ? 2 : 3, gateway.Queries - queriesBefore,
            "Replay admitted pages locally and seek the remaining page after cursor expiry.");
        CollectionAssert.AreEqual(orderedA, result.Output!.Value.EnumerateArray().Select(value => value.GetRawText()).ToArray());
        var units = result.Steps.Single(step => step.StepName == "read").Process!.Units.OrderBy(unit => unit.Ordinal).ToArray();
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, units.Select(unit => unit.Ordinal).ToArray());
        Assert.AreEqual(firstChild, units[0].RunId);
        var replay = (await runs.GetAsync(firstChild, scope, ct))!.Value;
        Assert.AreEqual(firstCompletedAt, replay.CompletedAt);
        if (midPage) return;

        var inputSchema = StructuredStorageFixture.Json("""
            {"type":"object","properties":{"knowledgeSourceId":{"type":"string"},"knowledgeSourceUid":{"type":"string"},
            "knowledgeSourceGeneration":{"type":"integer"},"inputs":{"type":"array"},"artifacts":{"type":"array"},
            "parameters":{"type":"object"},"caller":{"type":"object"},"correlationId":{"type":"string"},"projectionId":{"type":"string"}},
            "required":["knowledgeSourceId","knowledgeSourceUid","knowledgeSourceGeneration","inputs","artifacts","parameters","caller","correlationId","projectionId"]}
            """);
        var projectionGraph = graph with
        {
            InputSchema = inputSchema,
            OutputSchema = StructuredStorageFixture.Json("""{"type":"object","properties":{"artifacts":{"type":"array"}},"required":["artifacts"]}"""),
            Steps = graph.Steps.Select(step => step switch
            {
                InputFlowStepDefinition input => input with { Schema = inputSchema },
                OutputFlowStepDefinition output => output with
                {
                    OutputMapping = StructuredStorageFixture.Json("""
                        {"artifacts":[{"artifactId":"selection-evidence","kind":"inline","disposition":"publishable",
                        "mediaType":"application/json","contentBase64":"e30="}],"selection":"${transition.output}"}
                        """)
                },
                _ => step
            }).ToArray()
        };
        var flows = services.GetRequiredService<FlowService>();
        const string projectionFlow = "inspect-admitted-specimens";
        await flows.CreateExactAsync(Owner, new CreateFlowCommand(projectionFlow, null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input)], []),
            new Dictionary<string, string> { [FlowMetadataKeys.Contract] = KnowledgeFlowContracts.Projection }, projectionGraph), default, ct);
        await flows.PublishVersionExactAsync(Owner, new(projectionFlow), "1.0.0", true, ct);
        using var created = await client.PostAsJsonAsync("/api/projections", new CreateProjectionRequest("project-specimens", new()
        {
            DisplayName = "Project specimens",
            Output = new(fixture.Storage, new(Write: true)),
            ProjectionFlow = new() { Name = projectionFlow, ScopeRef = Owner },
            DataSources = [new() { Name = "input", DataSource = new(source.Value.Name, Owner) }]
        }, Owner), ct);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync(ct));
        using var projected = await client.PostAsJsonAsync("/api/projections/project-specimens/runs?scopeRef=%2Finstance",
            new StartKnowledgeProjectionRequest { AcquisitionIds = new Dictionary<string, string> { ["input"] = a.Name } }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, projected.StatusCode, await projected.Content.ReadAsStringAsync(ct));
        using (services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            await services.GetRequiredService<KnowledgeProjectionService>().RecoverPendingAsync(ct);
        var projection = (await client.GetFromJsonAsync<KnowledgeProjectionResource>(projected.Headers.Location, ct))!;
        var projectedRun = (await runs.GetExactAsync(ResourceScopeRef.Workspace(projection.WorkspaceId), projection.ProjectionFlowRunId, ct))?.Value;
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, projection.State,
            $"{projection.ErrorCode}: {projection.ErrorMessage} | {JsonSerializer.Serialize(projectedRun?.Error)}");
        Assert.IsNotNull(projectedRun);
        Assert.AreEqual(a.Uid, projection.Inputs.Single().AcquisitionUid);
        var selected = projectedRun.Output!.Value.GetProperty("selection").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(orderedA, selected.Select(value => value.GetRawText()).ToArray());

        async Task<FlowRun> RunCollectionAsync()
        {
            using var started = await client.PostAsJsonAsync($"/api/flows/{flowName}/runs",
                new CreateFlowRunRequest(Empty) { ExecutionScopeRef = Owner }, ct);
            Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync(ct));
            var id = (await started.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
            var runService = services.GetRequiredService<FlowRunService>();
            var executionScope = new FlowRunScope(fixture.Context.TenantId, new(fixture.Context.WorkspaceId), fixture.Context.PrincipalId)
            { LogicalScopeRef = Owner };
            FlowRun run;
            do
            {
                await Task.Delay(25, ct);
                run = (await runService.GetAsync(id, executionScope, ct))!.Value;
            }
            while (!run.Status.IsTerminal());
            return run;
        }

        async Task<Fixture> PrepareInputsAsync()
        {
            await using var worker = await AwpTestWorker.StartAsync(factory);
            return await PrepareAsync(services, declareAcquisitionOutput: false, operationResult: JsonSerializer.SerializeToElement(new
            {
                specimens = new[] { "red", "green", "blue" }.Select(label => new { label, edition = "${execution.flowRunId}" }).ToArray()
            }));
        }
    }

    private static async Task VerifyDesignerBindingAsync(HttpClient client, string name, FlowCollectionSource expected, CancellationToken ct)
    {
        var designer = new FlowDesignerBackend(new FlowApiClient(client));
        var target = new FlowDesignerTarget(ResourceNamespace.Default, name, Owner);
        var loaded = await designer.LoadAsync(target, ct);
        var draft = loaded.Resource;
        var saved = await designer.SaveDraftAsync(target,
            new(draft.DisplayName, draft.Description, draft.Configuration, draft.Definition), loaded.ETag!, ct);
        var reopened = await designer.LoadAsync(target, ct);
        Assert.AreEqual(saved.ETag, reopened.ETag);
        var validation = await designer.ValidateAsync(target, ct);
        Assert.IsTrue(validation.IsValid, JsonSerializer.Serialize(validation.Issues));
        var published = await designer.PublishAsync(target, new("1.0.1", Activate: false), ct);
        var snapshot = await designer.LoadAsync(target with { PublishedVersion = published.Version }, ct);
        Assert.IsTrue(snapshot.IsReadOnly);
        foreach (var graph in new[] { reopened.Resource.Definition, snapshot.Resource.Definition })
        {
            var binding = graph.Steps.OfType<ForeachFlowStepDefinition>().Single().Source;
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected), JsonSerializer.SerializeToElement(binding)));
        }
    }

    private static FlowGraphDefinition CollectionGraph(string binding, KnowledgeToolOfferPublication reviewed, int pageSize) => new()
    {
        EntryStep = "input",
        Steps = [new InputFlowStepDefinition { Name = "input" },
            new ForeachFlowStepDefinition
            {
                Name = "read",
                Source = new()
                {
                    Kind = "knowledge", Resource = new(binding, Owner, ResourceNamespace.Default),
                    Output = "specimens", Operation = reviewed.Operations.Single().Name, OutputRevision = reviewed.Digest,
                    Mode = FlowCollectionReadMode.Paged, Arguments = JsonSerializer.SerializeToElement(new { request = new { pageSize } }),
                    ArrayPath = ["result", "page", "documents"]
                }
            },
            new TransformFlowStepDefinition { Name = "inspect", Mapping = JsonSerializer.SerializeToElement("${input.value}") },
            new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success }],
        Transitions = [
            new("start", "input", "completed", "read") { TargetInput = "input" },
            new("process", "read", "process", "inspect") { TargetInput = "input" },
            new("return", "inspect", "completed", "read") { TargetInput = "result" },
            new("finish", "read", "completed", "completed")]
    };

    // The test uses an Instance-owned binding. Inject a single Use denial without changing the offer or retained publication.
    private sealed class CollectionAccessPolicy(ResourceAccessPolicyService policies) : IResourceAccessPolicyService
    {
        private volatile KnowledgeBindingResource? denied;
        public void DenyUse(KnowledgeBindingResource binding) => denied = binding;

        public Task<ResourceAccessDecision> EvaluateAsync(ResourceAccessIdentity resource, ResourceScopeRef consumer,
            ResourceAccessAction action, CancellationToken ct) =>
            action == ResourceAccessAction.Use && consumer == Owner && resource.Uid == denied?.Uid
                ? Task.FromResult(new ResourceAccessDecision(false, ResourceAccessDecisionReasons.GrantMissing))
                : policies.EvaluateAsync(resource, consumer, action, ct);

        public Task<IReadOnlyList<ResourceAccessPolicyResponse>> ListAsync(ResourceScopeRef owner, CancellationToken ct) =>
            policies.ListAsync(owner, ct);
        public Task<ResourceAccessPolicyResponse?> GetAsync(Guid uid, CancellationToken ct) => policies.GetAsync(uid, ct);
        public Task<ResourceAccessPolicyResponse> PutAsync(ResourceAccessPolicy policy, string? etag, CancellationToken ct) =>
            policies.PutAsync(policy, etag, ct);
        public Task DeleteAsync(Guid uid, string? etag, CancellationToken ct) => policies.DeleteAsync(uid, etag, ct);
    }

    private sealed class CollectionClock : TimeProvider
    {
        private long ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + TimeSpan.FromTicks(Interlocked.Read(ref ticks));
        public void Advance(TimeSpan value) => Interlocked.Add(ref ticks, value.Ticks);
    }
}
