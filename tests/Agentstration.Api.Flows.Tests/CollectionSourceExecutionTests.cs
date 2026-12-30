using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Api.Tests;

[TestClass]
public sealed class CollectionSourceExecutionTests
{
    [TestMethod]
    [DataRow(false, true)]
    [DataRow(false, false)]
    [DataRow(true, false)]
    public async Task SourcePagesSurviveWorkerReplacementAndReuseResults(bool paged, bool mapped)
    {
        var path = Path.Combine(Path.GetTempPath(), "collection-source-" + Guid.NewGuid().ToString("N"));
        var source = new InstrumentedSource(paged);
        // Cold host initialization and publication must not spend the worker's execution budget.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("Data:Directory", path);
                builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
                AwpTestWorker.Configure(builder);
                builder.ConfigureServices(services => services.AddSingleton<IFlowCollectionSourceReader>(source));
            });
            using var client = factory.CreateClient();
            var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(token);
            using var activeScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(actor);
            var workspace = ResourceScopeRef.Workspace(actor.WorkspaceId);
            var scope = new FlowRunScope(actor.TenantId, new(actor.WorkspaceId), actor.PrincipalId);
            var flows = factory.Services.GetRequiredService<FlowService>();
            const string flowName = "read-measurements";
            var spec = new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input)], [], []);
            var graph = Graph(paged, mapped);
            var resource = await flows.CreateExactAsync(workspace, new(flowName, null, "1.0.0", true, spec, Graph: graph),
                ResourceNamespace.Default, token);
            await flows.PublishVersionExactAsync(workspace, resource.Value.Id, "1.0.0", true, token);

            token.ThrowIfCancellationRequested();
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var started = await client.PostAsJsonAsync($"/api/flows/{flowName}/runs",
                new CreateFlowRunRequest(JsonSerializer.SerializeToElement(new
                {
                    batch = "morning",
                    shades = new[] { new { shade = "red" }, new { shade = "green" }, new { shade = "blue" } }
                })), token);
            Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync(token));
            var body = await started.Content.ReadFromJsonAsync<JsonElement>(token);
            var runId = body.GetProperty("id").GetString()!;
            var runs = factory.Services.GetRequiredService<FlowRunService>();
            var assignments = factory.Services.GetRequiredService<RuntimeWorkerAssignmentService>();

            var priorCompletions = new Dictionary<string, DateTimeOffset?>();
            if (paged)
            {
                var responseLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await using (var worker = await AwpTestWorker.StartAsync(factory,
                    configureTransport: inner => new InterruptAfterPageAdmission(inner, responseLost), scenarioDeadline: token))
                {
                    await responseLost.Task.WaitAsync(token);
                    var paused = (await runs.GetAsync(runId, scope, token))!.Value;
                    var completedUnits = paused.Steps.Single(step => step.StepName == "read").Process!.Units.OrderBy(unit => unit.Ordinal).ToArray();
                    Assert.HasCount(2, completedUnits);
                    foreach (var unit in completedUnits)
                    {
                        var child = (await runs.GetAsync(unit.RunId, scope, token))!.Value;
                        Assert.AreEqual(FlowRunStatus.Succeeded, child.Status);
                        priorCompletions.Add(child.Id, child.CompletedAt);
                    }
                    var assignment = await assignments.GetByTargetExactAsync(workspace, RuntimeAssignmentTargetKind.FlowRun, runId, token);
                    Assert.IsNotNull(assignment);
                    Assert.AreEqual(RuntimeExecutionMaterialVersions.CollectionSources, assignment.Value.ExecutionMaterialVersion);
                    var attempt = assignment.Value.CurrentAttempt!;
                    await assignments.InterruptSupersededSessionsAsync(attempt.WorkerId, new(Guid.NewGuid()), token);
                }

                Assert.AreEqual("worker_lost", (await WaitForTerminalAsync()).Error?.Code);
                using var resumed = await client.PostAsync($"/api/flowRuns/{runId}/resume", null, token);
                Assert.AreEqual(HttpStatusCode.Accepted, resumed.StatusCode, await resumed.Content.ReadAsStringAsync(token));
            }

            await using var replacement = await AwpTestWorker.StartAsync(factory, scenarioDeadline: token);
            var completed = await WaitForTerminalAsync();
            Assert.AreEqual(FlowRunStatus.Succeeded, completed.Status, JsonSerializer.Serialize(completed.Error));
            CollectionAssert.AreEqual(new[] { "red", "green", "blue" }, completed.Output!.Value.EnumerateArray().Select(value => value.GetString()).ToArray());
            var admission = completed.Steps.Single(step => step.StepName == "read").Process!;
            Assert.IsTrue(admission.Closed);
            Assert.AreEqual(3, admission.TotalUnits);
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, admission.Units.Select(unit => unit.Ordinal).Order().ToArray());
            Assert.AreEqual(mapped ? 0 : 1, source.Admissions);
            Assert.AreEqual(mapped ? 0 : paged ? 3 : 1, source.Reads);
            var finalAssignment = await assignments.GetByTargetExactAsync(workspace, RuntimeAssignmentTargetKind.FlowRun, runId, token);
            Assert.AreEqual(mapped ? RuntimeExecutionMaterialVersions.CoordinatedProcesses : RuntimeExecutionMaterialVersions.CollectionSources,
                finalAssignment!.Value.ExecutionMaterialVersion);
            if (paged)
            {
                foreach (var unit in admission.Units.Where(unit => unit.Ordinal < 2))
                {
                    var child = (await runs.GetAsync(unit.RunId, scope, token))!.Value;
                    Assert.AreEqual(priorCompletions[child.Id], child.CompletedAt,
                        "A previously completed child retains its first execution.");
                }
            }

            async Task<FlowRun> WaitForTerminalAsync()
            {
                while (true)
                {
                    var value = (await runs.GetAsync(runId, scope, token))?.Value;
                    if (value?.Status.IsTerminal() == true) return value;
                    await Task.Delay(150, token);
                }
            }
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    private static FlowGraphDefinition Graph(bool paged, bool mapped) => new()
    {
        EntryStep = "input",
        Steps =
        [
            new InputFlowStepDefinition { Name = "input" },
            new ForeachFlowStepDefinition
            {
                Name = "read",
                MaximumConcurrency = 2,
                MaximumItems = 3,
                ItemsMapping = mapped ? JsonSerializer.SerializeToElement("${input.shades}") : null,
                Source = mapped ? null : new()
                {
                    Kind = "measurements",
                    Resource = new("daily"),
                    Output = "colors",
                    Mode = paged ? FlowCollectionReadMode.Paged : FlowCollectionReadMode.SingleRead,
                    ArrayPath = paged ? ["values"] : [],
                    Arguments = JsonSerializer.SerializeToElement(new { batch = "${input.batch}" })
                }
            },
            new TransformFlowStepDefinition { Name = "color", Mapping = JsonSerializer.SerializeToElement("${input.shade}") },
            new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success }
        ],
        Transitions =
        [
            new("read", "input", "completed", "read") { TargetInput = "input" },
            new("process", "read", "process", "color") { TargetInput = "input" },
            new("return", "color", "completed", "read") { TargetInput = "result" },
            new("done", "read", "completed", "completed")
        ]
    };

    private sealed class InstrumentedSource(bool paged) : IFlowCollectionSourceReader
    {
        private int admissions, reads;
        public int Admissions => Volatile.Read(ref admissions);
        public int Reads => Volatile.Read(ref reads);
        public string Kind => "measurements";
        public bool SupportsDurableContinuation(FlowCollectionSource binding) => paged;

        public Task<FlowCollectionSourceLease> AdmitAsync(FlowCollectionSourceContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref admissions);
            Assert.AreEqual("morning", context.Arguments.GetProperty("batch").GetString());
            return Task.FromResult(new FlowCollectionSourceLease("first-measurement", null, TimeProvider.System.GetUtcNow().AddMinutes(10)));
        }

        public Task AuthorizeAsync(FlowCollectionSourceContext context, FlowCollectionSourceLease lease, CancellationToken cancellationToken)
        {
            Assert.AreEqual("first-measurement", lease.Identity);
            return Task.CompletedTask;
        }

        public Task<FlowCollectionSourcePage> ReadAsync(FlowCollectionSourceContext context, FlowCollectionSourceLease lease,
            string? position, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref reads);
            if (!paged)
                return Task.FromResult(new FlowCollectionSourcePage(JsonSerializer.SerializeToElement(
                    new[] { new { shade = "red" }, new { shade = "green" }, new { shade = "blue" } }), null));
            return Task.FromResult(position switch
            {
                null => new FlowCollectionSourcePage(JsonSerializer.SerializeToElement(new { values = new[] { new { shade = "red" }, new { shade = "green" } } }), "gap"),
                "gap" => new FlowCollectionSourcePage(JsonSerializer.SerializeToElement(new { values = Array.Empty<object>() }), "tail"),
                "tail" => new FlowCollectionSourcePage(JsonSerializer.SerializeToElement(new { values = new[] { new { shade = "blue" } } }), null),
                _ => throw new InvalidOperationException("Unexpected source position.")
            });
        }
    }

    private sealed class InterruptAfterPageAdmission(HttpMessageHandler inner, TaskCompletionSource held) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (request.RequestUri?.AbsolutePath != AwpProtocol.ReadCollectionPagePath || !response.IsSuccessStatusCode
                || request.Content is null)
                return response;
            using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            if (json.RootElement.GetProperty("payload").GetProperty("pageIndex").GetInt32() != 2)
                return response;
            response.Dispose();
            held.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The withheld page acknowledgement must not reach the interrupted Worker.");
        }
    }
}
