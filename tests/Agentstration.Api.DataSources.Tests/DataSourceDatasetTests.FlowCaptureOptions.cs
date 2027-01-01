using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task PublishedAndDraftFlowRunsCaptureOnlyTheirOptedInModelInputLanes()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = limit.Token;
        await using var factory = Factory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IChatClientResolver, NantesFixtureModel>());
                services.AddSingleton<IHttpMessageHandlerBuilderFilter, FrozenRssTransport>();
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

        var agent = await NantesAgentAsync(services, "capture-rss-agent", ct, http: true);
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","required":["prompt"],"properties":{"prompt":{"type":"string"}}}"""),
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition
                {
                    Name = "agent",
                    Agent = new(agent.Name, agent.Generation.ToString(CultureInfo.InvariantCulture), ScopeRef: Owner),
                    InputMapping = JsonSerializer.SerializeToElement("${input.prompt}")
                },
                new OutputFlowStepDefinition
                {
                    Name = "output",
                    OutputMapping = JsonSerializer.SerializeToElement("${steps.agent.output}")
                },
                new OutputFlowStepDefinition { Name = "error", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-output", "agent", "success", "output"),
                new("agent-error", "agent", "error", "error")
            ]
        };
        const string flowName = "capture-option-matrix";
        const string version = "1.0.0";
        var flows = services.GetRequiredService<FlowService>();
        var flow = await flows.CreateExactAsync(Owner, new(flowName, null, version, true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []), Graph: graph),
            ResourceNamespace.Default, ct);
        await flows.PublishVersionExactAsync(Owner, flow.Value.Id, version, true, ct);
        var drafts = services.GetRequiredService<FlowDraftService>();
        await drafts.CreateFromVersionExactAsync(new(workspace.Id), Owner, flow.Value.Id, version, "fixture", ct);
        var validation = await drafts.ValidateExactAsync(new(workspace.Id), Owner, flow.Value.Id, ct);
        Assert.IsTrue(validation.IsValid, string.Join(Environment.NewLine, validation.Issues.Select(issue => issue.Message)));

        var runs = services.GetRequiredService<FlowRunService>();
        (bool Before, bool Prompt, bool Tools)[] options =
        [
            (false, true, true), (true, false, false), (true, true, false), (true, false, true), (true, true, true)
        ];
        foreach (var draft in new[] { false, true })
        {
            foreach (var (before, prompt, tools) in options)
            {
                var path = $"/api/flows/{flowName}/{(draft ? "draft/" : "")}runs";
                using var response = await client.PostAsJsonAsync(path, new CreateFlowRunRequest(
                    JsonSerializer.SerializeToElement(new { prompt = NantesQuestion }), draft ? null : version)
                {
                    PersistModelInputBeforeReplacement = before,
                    PersistModelPrompt = prompt,
                    PersistToolResponses = tools
                }, ct);
                Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
                var run = (await response.Content.ReadFromJsonAsync<FlowRun>(ct))!;
                while (!run.Status.IsTerminal())
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                    run = (await runs.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
                }
                Assert.AreEqual(FlowRunStatus.Succeeded, run.Status, JsonSerializer.Serialize(run.Error));
                Assert.AreEqual(before, run.PersistModelInputBeforeReplacement);
                Assert.AreEqual(prompt, run.PersistModelPrompt);
                Assert.AreEqual(tools, run.PersistToolResponses);
                var events = await runs.ListEventsAsync(run.Scope, run.Id, 0, ct);
                var call = events.Select(FlowModelCall.Read).OfType<FlowModelCall>().Single(item => item.ReceivedToolResults);
                Assert.AreEqual(prompt, call.HasPrompt);
                Assert.AreEqual(tools, call.HasToolInput);
                var comparePath = $"/api/tool-governance/flow/{run.Id}/model-calls/{call.Id:D}/comparison?scopeRef=/instance";
                using var reply = await client.GetAsync(comparePath, ct);
                if (!before || !(prompt || tools))
                {
                    Assert.IsNull(call.RetainedReplacementCount);
                    Assert.AreEqual(HttpStatusCode.NotFound, reply.StatusCode);
                    continue;
                }
                Assert.AreEqual(HttpStatusCode.OK, reply.StatusCode, await reply.Content.ReadAsStringAsync(ct));
                var comparison = (await reply.Content.ReadFromJsonAsync<ModelInputComparison>(ct))!;
                Assert.AreEqual(call.Id, comparison.ModelCallId);
                Assert.AreEqual(prompt, comparison.Parts.Any(part => part.ToolCallId is null));
                Assert.AreEqual(tools, comparison.Parts.Any(part => part.ToolCallId is not null));
            }
        }
    }
}
