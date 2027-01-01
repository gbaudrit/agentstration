using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task WorkspaceAgentAndFlowPublishIndependentSealedReceiptsWithoutADataSource()
    {
        StructuredStorageFixture.RequirePostgreSql();
        var model = new KnowledgeToolsetProbeModel();
        await using var factory = Factory().WithWebHostBuilder(b =>
        {
            b.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" }));
            b.ConfigureServices(services =>
            {
                services.RemoveAll<IChatClientResolver>();
                services.AddSingleton<IChatClientResolver>(model);
            });
        });
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var services = factory.Services;
        var context = await GetBootstrapContextAsync(factory);
        var workspace = ResourceScopeRef.Workspace(context.WorkspaceId);
        using var caller = services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, workspace);
        await using var storage = await StructuredStorageFixture.StartAsync(services, client, workspace, true, legacyCollections: false);
        var schema = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""{"type":"object","required":["title"],"properties":{"title":{"type":"string"}}}"""));
        var design = await storage.AdoptAsync(services, workspace, "direct-store", schema, ["title"]);
        var publisher = services.GetRequiredService<IStoreIngestionToolPublisher>();
        var tool = await publisher.PublishAsync(design.Destination, new("direct-publish", "Ingest", "1.0.0", design, false), default);
        var flows = services.GetRequiredService<FlowService>();
        var flow = await flows.CreateExactAsync(workspace, new CreateFlowCommand("ingest-consumer", null, "1.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []), Graph: new()
            {
                EntryStep = "input",
                InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }),
                Steps = [new InputFlowStepDefinition { Name = "input" },
                    new ToolFlowStepDefinition { Name = "invoke", Tool = new(tool.Name, ScopeRef: workspace),
                        ArgumentsMapping = JsonSerializer.SerializeToElement(new { data = new { title = "flow-private" }, idempotencyKey = "write-1" }) },
                    new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.invoke.output}") }],
                Transitions = [new("input-tool", "input", "completed", "invoke"), new("tool-output", "invoke", "success", "output")]
            }), default, default);
        await flows.PublishVersionExactAsync(workspace, flow.Value.Id, "1.0.0", true, default);
        using var response = await client.PostAsJsonAsync($"/api/flows/ingest-consumer/runs?scopeRef={Uri.EscapeDataString(workspace.Value)}",
            new CreateFlowRunRequest(Empty, "1.0.0") { DefinitionScopeRef = workspace, ExecutionScopeRef = workspace });
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        var run = (await response.Content.ReadFromJsonAsync<FlowRun>())!;
        for (var i = 0; i < 600 && run.Status is FlowRunStatus.Pending or FlowRunStatus.Running; i++)
        {
            await Task.Delay(20);
            run = (await client.GetFromJsonAsync<FlowRun>($"/api/flowRuns/{run.Id}"))!;
        }
        Assert.AreEqual(FlowRunStatus.Succeeded, run.Status);
        var agent = await CreateDeferredKnowledgeAgentAsync(services, "direct-writer", [tool], default, owner: workspace);
        var input = "Invoke the assigned Tool.\n" + KnowledgeToolsetProbeModel.ContentProbePrefix
            + JsonSerializer.Serialize(new { data = new { title = "agent-private" }, idempotencyKey = "write-1" });
        var agentRun = await RunKnowledgeAgentAsync(factory, agent, input, workspace);
        var deliveredAgentRun = await client.GetFromJsonAsync<RuntimeRun>(
            $"/api/runtime/runs/{agentRun.Id}?scopeRef={Uri.EscapeDataString(workspace.Value)}");
        Assert.IsNotNull(deliveredAgentRun);
        var agentOutput = JsonSerializer.Deserialize<JsonElement>(deliveredAgentRun.Status.Response!);
        var flowOutput = run.Output!.Value;
        var ingestion = services.GetRequiredService<IStructuredIngestion>();
        var plan = await ingestion.AdmitAsync(design, new(workspace, ResourceNamespace.Default,
            ToolResourceKinds.ToolDefinition, "direct-publish"), default);
        foreach (var (output, kind, value) in new[]
        {
            (agentOutput, ToolDefinitionCallerKind.Agent, "agent-private"),
            (flowOutput, ToolDefinitionCallerKind.Flow, "flow-private")
        })
        {
            Assert.AreEqual(design.Destination.Uid, output.GetProperty("storeUid").GetGuid());
            Assert.AreEqual(design.Destination.ModelRevisionUid, output.GetProperty("modelRevisionUid").GetGuid());
            Assert.AreEqual(design.EntitySetUid, output.GetProperty("entitySetUid").GetGuid());
            var producer = output.GetProperty("producer");
            Assert.AreEqual((int)kind, producer.GetProperty("callerKind").GetInt32());
            Assert.AreEqual(context.WorkspaceId, producer.GetProperty("workspaceId").GetGuid());
            Assert.IsFalse(string.IsNullOrEmpty(producer.GetProperty("runId").GetString()));
            Assert.IsFalse(string.IsNullOrEmpty(producer.GetProperty("callerId").GetString()));
            Assert.IsFalse(output.GetRawText().Contains(value, StringComparison.Ordinal));
            var receipt = output.GetProperty("receipt").Deserialize<StructuredIngestionReceipt>(JsonSerializerOptions.Web)!;
            Assert.AreEqual(1, receipt.Count);
            var retained = (await ingestion.RetainAsync(plan, receipt, default)).Store!;
            Assert.AreEqual(receipt.Digest, retained.PublicationDigest);
            Assert.AreEqual(receipt.MappingDigest, retained.MappingDigest);
            Assert.AreEqual(receipt.Members.Single().Id, retained.Members.Single().Id);

            using var replay = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { title = value }));
            var retry = await ingestion.PrepareAsync(plan, receipt.PublicationId, "application/json", replay,
                DateTimeOffset.UtcNow.AddMinutes(2), default);
            Assert.AreEqual(receipt.Digest, retry.Digest);
            CollectionAssert.AreEqual(receipt.Members.ToArray(), retry.Members.ToArray());
            using var changed = new MemoryStream("""{"title":"changed"}"""u8.ToArray());
            var conflict = await Assert.ThrowsAsync<StoreException>(() => ingestion.PrepareAsync(plan, receipt.PublicationId,
                "application/json", changed, DateTimeOffset.UtcNow.AddMinutes(2), default));
            Assert.AreEqual("store_provider_idempotency_conflict", conflict.Code);
        }
        Assert.AreNotEqual(flowOutput.GetProperty("receipt").GetProperty("publicationId").GetString(),
            agentOutput.GetProperty("receipt").GetProperty("publicationId").GetString());
    }
}
