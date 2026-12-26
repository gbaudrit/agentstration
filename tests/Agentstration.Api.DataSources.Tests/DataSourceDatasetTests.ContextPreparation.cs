using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ContextPreparationReacquiresAtSourceExpiryWhileOrdinaryQueriesReadRetainedData(bool postgres)
    {
        var clock = new NativeAccessClock(TimeProvider.System.GetUtcNow());
        var ttl = TimeSpan.FromMinutes(5);
        await using var factory = Factory().WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            // Control only the document reader's clock. AWP, leases and PostgreSQL use real time.
            services.AddSingleton(p => ActivatorUtilities.CreateInstance<DataSourceDocumentAccessService>(p, clock));
            // This scenario asserts the metrics journal independently of the Tool inspection events.
            services.RemoveAll<IToolExecutionEventSink>().AddSingleton(Moq.Mock.Of<IToolExecutionEventSink>());
        }).ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient(); SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, postgres, legacyCollections: false);
        var schema = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""{"type":"object","properties":{"dataset":{"type":"string"}}}"""));
        var design = await storage.AdoptAsync(factory.Services, Owner, "named-query-space", schema, ["dataset"]);
        var desired = Source("named-query-source", fixture, JsonSerializer.SerializeToElement(new { dataset = "alpha" }));
        desired = desired with
        {
            Definition = desired.Definition with
            {
                Dataset = desired.Definition.Dataset! with
                { Storage = null, Structured = design, Lifecycle = new() { TimeToLive = ttl, KeepHistory = true, HistoryRetention = TimeSpan.FromDays(1) } }
            }
        };
        var source = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired, default);
        var acquisition = await AcquireAsync(client, source.Value.Name);
        var selection = (await factory.Services.GetRequiredService<DataSourceDocumentAccessService>().DescribeAsync(default, acquisition.Name, default)).Selection;
        var query = new DataSourceQueryResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceQuery,
            ScopeRef = Owner,
            Metadata = new() { Name = "only-alpha" },
            Definition = new() { DisplayName = "Only alpha", Selection = selection, Query = StructuredStorageFixture.Json("""{"$filter":"dataset eq 'alpha'"}""") }
        };
        using var created = await client.PostAsJsonAsync("/api/datasourcequeries", query);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        query = (await created.Content.ReadFromJsonAsync<DataSourceQueryResource>())!;
        var service = factory.Services.GetRequiredService<DataSourceQueryService>();
        _ = await service.PublishAsync(Owner, query.Namespace, query.Name, "9.0.0", created.Headers.ETag!.ToString(), default);
        var reference = new DataSourceQueryReference { Query = new(query.Name, Owner, query.Namespace), QueryUid = query.Uid };
        var tools = factory.Services.GetRequiredService<DataSourceQueryToolService>();
        var dynamicTool = await tools.PublishAsync(reference, new("alpha-dynamic", "Alpha dynamic", "1.0.0"), default);


        var operation = new StoreOperationRequirement("query");
        var unit = new KnowledgeUnitBinding(Guid.NewGuid(), [operation],
            new(new(Owner, source.Value.Namespace, source.Value.Kind, source.Value.Name), source.Value.Uid, source.Value.Generation),
            PublishedQueryTool: dynamicTool);
        var binding = new KnowledgeBindingResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Binding,
            ScopeRef = Owner,
            Metadata = new() { Name = "context" },
            Definition = new(null!, new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None), [unit])
        };
        var contract = await factory.Services.GetRequiredService<IKnowledgeUnitOperationTools>().DescribeAsync(binding, unit, operation, default);
        Assert.IsNotNull(contract);
        var pinned = contract.Source;
        var tool = new RuntimeExecutionToolMaterial("notes_read", pinned.Address.Namespace, "notes_read", contract.Description,
            contract.CallerSchema, contract.OutputSchema, contract.RequiresApproval, pinned.Provider.Name, pinned.Provider.Namespace, pinned.ExternalId)
        {
            ScopeRef = pinned.Address.ScopeRef,
            Uid = pinned.Uid,
            Generation = pinned.Generation,
            ProviderScopeRef = pinned.Provider.ScopeRef,
            ProviderUid = pinned.ProviderUid,
            ProviderGeneration = pinned.ProviderGeneration,
            CanonicalToolId = pinned.Address.Name
        };
        var agent = new RuntimeExecutionAgentMaterial("agent-material", "agent", Guid.NewGuid(), "agent", 1, "revision", "hash", "handler",
            "Agent", "Agent", "Instructions", "default-reasoning", ResourceNamespace.Default, []);
        var context = fixture.Context;
        var origin = ExecutionOriginEvidence.User(context.PrincipalId, "run", LogicalContextKind.RuntimeRun);
        var gateway = factory.Services.GetRequiredService<IRuntimeWorkerOperationGateway>();
        var workspace = new WorkspaceId(context.WorkspaceId);
        var runtime = factory.Services.GetRequiredService<IRuntimeRunStore>();
        await runtime.CreateAsync(new()
        {
            Id = "run",
            Name = "run",
            WorkspaceId = workspace,
            Scope = RuntimeRunScope.Workspace(context.TenantId, workspace, context.PrincipalId) with { LogicalScopeRef = Owner },
            Properties = new() { Agent = new("agent", 1), Input = new() { Messages = [] }, Execution = new() },
            Status = new() { State = RuntimeRunState.Succeeded, CreatedAt = TimeProvider.System.GetUtcNow() }
        }, default);

        async Task<Guid> PrepareContributionAsync(Guid invocationId)
        {
            var request = new RuntimeGovernedToolRequest(agent, tool, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null,
                context.TenantId, new WorkspaceId(context.WorkspaceId), context.PrincipalId, "run", Empty, null)
            {
                ContextPreparation = new("provider", "sha256:test", tool, Empty, "", 65536),
                VerifiedOrigin = origin,
                DeferredInvocationId = invocationId,
                LogicalScopeRef = Owner
            };
            var result = await gateway.InvokeToolAsync(request, default);
            var response = JsonSerializer.Deserialize<DataSourceQueryExecutionResult>(result!.Value.GetString()!, JsonSerializerOptions.Web)!;
            Assert.HasCount(1, response.Result.Page.Documents);
            return response.Result.AcquisitionUid;
        }

        clock.Now = acquisition.CompletedAt!.Value.Add(ttl).AddTicks(-1);
        Assert.AreEqual(acquisition.Uid, await PrepareContributionAsync(Guid.NewGuid()));
        clock.Now = clock.Now.AddTicks(1);
        Assert.AreEqual(acquisition.Uid, (await RunNamedQueryToolAsync(client, dynamicTool)).Result.AcquisitionUid);

        var preparationId = Guid.NewGuid();
        var replacement = await PrepareContributionAsync(preparationId);
        Assert.AreNotEqual(acquisition.Uid, replacement);
        Assert.AreEqual(replacement, await PrepareContributionAsync(preparationId));
        var all = await factory.Services.GetRequiredService<DataSourceAcquisitionService>().ListAsync(source.Value.Namespace, source.Value.Name, Owner, default);
        Assert.HasCount(2, all);
        var refreshed = all.Single(item => item.Uid == replacement);
        Assert.AreEqual(origin.Identity, refreshed.VerifiedOrigin?.Identity);
        Assert.AreEqual(origin.Occurrence, refreshed.VerifiedOrigin?.Occurrence);
        var journal = await runtime.ListEventsExactAsync(ResourceScopeRef.Workspace(workspace.Value), "run", 0, default);
        var observations = journal.Select(entry => entry.CausalEvidence).OfType<ExecutionCausalEvidence>().ToArray();
        Assert.IsTrue(observations.Any(entry => entry.Kind == ExecutionCausalEvidenceKind.ReusedPreparation));
        CollectionAssert.AreEqual(new[] { refreshed.FlowRunId }, observations
            .Where(entry => entry.Kind == ExecutionCausalEvidenceKind.AttributedPreparation).Select(entry => entry.FlowRunId).Distinct().ToArray());
    }
}
