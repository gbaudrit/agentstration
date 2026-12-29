using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Agents.Contracts;
using Agentstration.Awp.Abstractions;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Declarative;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Api.Tests;

[TestClass]
public sealed class FlowAgentConstraintExecutionTests
{
    [TestMethod]
    public async Task ValidatingHandoffsAndListingConstraintsDoesNotCreateAnAgentRevision()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true");
        });
        using var client = factory.CreateClient();
        var template = (await client.GetFromJsonAsync<AgentResource>("/api/agents/sql-expert", ct))!;
        var services = factory.Services;
        var actor = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        var workspace = await services.GetRequiredService<IOperationalTopologyProvisioner>().GetInstanceOperationsWorkspaceAsync(ct);
        var scopes = services.GetRequiredService<IRequestContextScopeFactory>();
        using var scope = scopes.PushInstance(new(actor.PrincipalId, workspace.TenantId, workspace.Id));
        var owner = ResourceScopeRef.Instance;
        var agents = services.GetRequiredService<AgentManagementService>();
        var resource = (await agents.PutAgentAsync(new AgentResource
        {
            ApiVersion = template.ApiVersion, Kind = template.Kind, ScopeRef = owner,
            Metadata = new() { Name = "draft-handoff-author" },
            Definition = template.Definition with { Tools = [], OutputSchema = JsonSerializer.SerializeToElement(new { type = "string" }) }
        }, null, true, ct)).Value;
        var queries = services.GetRequiredService<IAgentResourceQueries>();
        async Task<Guid?> RevisionAsync()
        {
            using var system = scopes.PushSystem();
            return (await queries.FindRevisionAsync(resource.Uid, resource.Generation, ct))?.Value.Uid;
        }

        var resolver = services.GetRequiredService<IFlowAgentReferenceResolver>();
        var reference = new FlowResourceReference(resource.Name, Version: resource.Generation, ScopeRef: owner);
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "writer", Agent = reference },
                new ToolFlowStepDefinition { Name = "publish", Tool = new("publish") },
                new OutputFlowStepDefinition { Name = "end" }
            ],
            Transitions =
            [
                new("start", "input", "completed", "writer"), new("next", "writer", "success", "publish"),
                new("fail", "writer", "error", "end"), new("finish", "publish", "success", "end"),
                new("failed", "publish", "error", "end")
            ]
        };
        var context = new FlowValidationContext(true, new(workspace.Id), new FlowId("preview")) { OwnerScopeRef = owner };
        Assert.IsNull(await RevisionAsync());
        foreach (var type in new[] { "integer", "string", "string" })
        {
            var result = await new FlowGraphValidator(new HandoffTool(type), constraintAgents: resolver).ValidateAsync(graph, context, ct);
            if (type == "integer") Assert.AreEqual("flow_agent_tool_contract_incompatible", result.Issues.Single().Code);
            else Assert.IsTrue(result.IsValid);
            Assert.IsNull(await RevisionAsync(), "Draft validation must not pin an Agent revision.");
        }
        await resolver.GetConstraintToolsAsync(owner, resource.Namespace, reference, ct);
        Assert.IsNull(await RevisionAsync(), "Previewing eligible Tools must not pin an Agent revision.");
        var pinned = await resolver.ResolveAsync(owner, resource.Namespace, new(FlowTargetKind.Agent, resource.Name, ScopeRef: owner), ct);
        Assert.IsNotNull(pinned.RevisionUid);
        Assert.AreEqual(pinned.RevisionUid, await RevisionAsync());
        var exact = reference with { ResourceUid = pinned.ResourceUid, RevisionUid = pinned.RevisionUid, DefinitionHash = pinned.DefinitionHash };
        var schema = await resolver.PreviewOutputSchemaAsync(owner, resource.Namespace, exact, ct);
        Assert.AreEqual("string", schema?.GetProperty("type").GetString());
        var stale = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            resolver.PreviewOutputSchemaAsync(owner, resource.Namespace, exact with { RevisionUid = Guid.NewGuid() }, ct));
        Assert.AreEqual("agent_constraint_revision_required", stale.Code);
        var missing = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            resolver.PreviewOutputSchemaAsync(owner, resource.Namespace, reference with { Version = resource.Generation + 1 }, ct));
        Assert.AreEqual("agent_version_not_found", missing.Code);
        Assert.AreEqual(pinned.RevisionUid, await RevisionAsync());
    }

    private sealed class HandoffTool(string type) : IFlowResourceReferenceResolver
    {
        public Task<bool> ExistsAsync(string resourceId, ResourceNamespace? @namespace, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<ResolvedFlowTool?> ResolveToolAsync(WorkspaceId workspaceId, ResourceNamespace ownerNamespace,
            FlowToolReference reference, CancellationToken cancellationToken) => Task.FromResult<ResolvedFlowTool?>(new(
                reference.ResourceId, ownerNamespace,
                JsonSerializer.SerializeToElement(new { type = "object", properties = new { title = new { type } } }),
                null, true, true, false));
    }

    [TestMethod]
    [DataRow(1, null, null, false, false, FlowRunStatus.Succeeded)]
    [DataRow(1, null, "review", false, false, FlowRunStatus.Succeeded)]
    [DataRow(1, null, "tool", false, false, FlowRunStatus.Succeeded)]
    [DataRow(1, null, null, true, false, FlowRunStatus.Succeeded)]
    [DataRow(1, "Use the fixture twice before answering.", null, false, false, FlowRunStatus.Succeeded)]
    [DataRow(0, null, null, false, false, FlowRunStatus.Failed)]
    [DataRow(1, null, "review", false, true, FlowRunStatus.Succeeded)]
    [DataRow(0, null, null, false, true, FlowRunStatus.Failed)]
    public async Task BootstrapRunsAnAgentWithAReviewableConstraint(int retries, string? correction, string? interruption,
        bool emptyFirstAnswer, bool outputContract, FlowRunStatus expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        const string operation = "test.classify";
        var tool = new CountingTool(operation);
        var model = new CorrectionModel(correction, operation, emptyFirstAnswer, outputContract);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            AwpTestWorker.Configure(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientResolver>();
                services.AddSingleton<IChatClientResolver>(model);
                services.AddSingleton<IInternalMcpToolDefinitionProvider>(tool);
                services.AddSingleton<IInternalMcpToolHandler>(tool);
            });
        });
        using var client = factory.CreateClient();
        var template = (await client.GetFromJsonAsync<AgentResource>("/api/agents/sql-expert", ct))!;
        var services = factory.Services;
        var owner = ResourceScopeRef.Instance;
        client.DefaultRequestHeaders.Add("X-Agentstration-Context", owner.Value);
        var bootstrap = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        var workspace = await services.GetRequiredService<IOperationalTopologyProvisioner>().GetInstanceOperationsWorkspaceAsync(ct);
        using var scope = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(new(bootstrap.PrincipalId, workspace.TenantId, workspace.Id));
        var toolName = AgentstrationToolProvider.ToolResourceName(operation);
        using var authored = await client.PutAsJsonAsync("/api/agents/constrained-classifier", new AgentResourceRequest
        {
            ApiVersion = template.ApiVersion,
            Kind = template.Kind,
            Metadata = new() { Name = "constrained-classifier" },
            ScopeRef = owner,
            Definition = template.Definition with
            {
                DisplayName = "Constrained classifier",
                Tools = outputContract ? [] : [new(toolName, owner)],
                OutputSchema = outputContract ? JsonSerializer.Deserialize<JsonElement>("""
                    {"type":"object","properties":{"value":{"type":"integer"}},"required":["value"],"additionalProperties":false}
                    """) : null
            }
        }, ct);
        Assert.AreEqual(HttpStatusCode.OK, authored.StatusCode, await authored.Content.ReadAsStringAsync(ct));

        const string flow = "tool-constraint-witness";
        FlowAgentConstraint rule = outputContract ? new FlowOutputContractConstraint { Id = "valid-result", Retries = retries }
            : new FlowToolCallsConstraint
            {
                Id = "uses-tool",
                Tool = toolName,
                Operator = FlowToolCallOperator.Exactly,
                CountMode = FlowToolCallCountMode.Successful,
                Count = 2,
                Correction = correction,
                Retries = retries
            };
        var resource = ConstraintResource(flow, new("constrained-classifier", ScopeRef: owner), rule);
        if (correction is not null)
            resource = ResourceManifestSerializer.FromYaml<BootstrapResourceDocument>(ResourceManifestSerializer.ToYaml(resource));
        var handler = new FlowBootstrapResourceHandler(services.GetRequiredService<FlowService>(),
            services.GetRequiredService<IFlowDefinitionValidator>(), TimeProvider.System);
        var profile = new BootstrapResourceOperationContext("tool-constraint", AppContext.BaseDirectory, BootstrapProfileScope.Instance, null);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(resource, profile, ct));
        var version = await client.GetFromJsonAsync<FlowVersionResponse>($"/api/flows/{flow}/versions/1.0.0?scopeRef=%2Finstance", ct);
        var published = version!.Graph!.Steps.OfType<AgentFlowStepDefinition>().Single();
        Assert.IsNotNull(published.Agent.RevisionUid);
        if (rule is FlowToolCallsConstraint authoredRule)
        {
            using var choices = await client.PostAsJsonAsync("/api/flows/agent-constraint-tools",
                new FlowAgentConstraintChoicesRequest(published.Agent, version.Namespace), ct);
            choices.EnsureSuccessStatusCode();
            var eligible = (await choices.Content.ReadFromJsonAsync<FlowAgentConstraintTool[]>(ct))!.Single();
            Assert.AreEqual(toolName, eligible.Id);
            Assert.AreEqual(authoredRule with { ToolUid = eligible.Uid, ToolGeneration = eligible.Generation }, published.Constraints!.Single());
        }
        else Assert.AreEqual(rule, published.Constraints!.Single());

        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var worker = await AwpTestWorker.StartAsync(factory, configureTransport: interruption is not null
            ? transport => new HoldAcknowledgement(transport, paused, interruption) : null);
        using var started = await client.PostAsJsonAsync($"/api/flows/{flow}/runs",
            new CreateFlowRunRequest(JsonSerializer.SerializeToElement(new { text = "sample" })) { ExecutionScopeRef = owner }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync(ct));
        var id = (await started.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        var runs = services.GetRequiredService<FlowRunService>();
        var execution = new FlowRunScope(workspace.TenantId, new(workspace.Id), bootstrap.PrincipalId) { LogicalScopeRef = owner };
        if (interruption is not null)
        {
            await paused.Task.WaitAsync(ct);
            Assert.AreEqual(outputContract ? 0 : 1, tool.Calls);
            var assignments = services.GetRequiredService<RuntimeWorkerAssignmentService>();
            var assignment = (await assignments.GetByTargetExactAsync(execution.ScopeRef, RuntimeAssignmentTargetKind.FlowRun, id, ct))!.Value;
            Assert.AreEqual(outputContract ? RuntimeExecutionMaterialVersions.OutputContractConstraints
                : RuntimeExecutionMaterialVersions.AgentConstraints, assignment.ExecutionMaterialVersion);
            var older = outputContract ? RuntimeExecutionMaterialVersions.AgentConstraints : RuntimeExecutionMaterialVersions.CollectionSources;
            var materials = services.GetRequiredService<IRuntimeExecutionMaterialResolver>();
            var refused = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
                materials.ResolveAsync(assignment with { ExecutionMaterialVersion = older }, ct));
            Assert.AreEqual("agent_constraint_requires_durable_input", refused.Code);
            StringAssert.Contains(refused.Message, "compatible Worker material");
            await assignments.InterruptSupersededSessionsAsync(assignment.CurrentAttempt!.WorkerId, new(Guid.NewGuid()), ct);
            await worker.DisposeAsync();
            using var resumed = await client.PostAsync($"/api/flowRuns/{id}/resume?scopeRef=%2Finstance", null, ct);
            Assert.AreEqual(HttpStatusCode.Accepted, resumed.StatusCode, await resumed.Content.ReadAsStringAsync(ct));
        }
        await using var replacement = interruption is not null ? await AwpTestWorker.StartAsync(factory) : null;
        FlowRun result;
        do
        {
            await Task.Delay(30, ct);
            result = (await runs.GetAsync(id, execution, ct))!.Value;
        }
        while (!result.Status.IsTerminal());
        Assert.AreEqual(expected, result.Status, $"Calls: {tool.Calls}, Corrected: {model.Corrected}. {JsonSerializer.Serialize(result.Error)}");
        if (outputContract)
        {
            Assert.AreEqual(retries == 0 ? 1 : 2, model.OutputRequests);
            Assert.AreEqual(0, tool.Calls);
            if (expected == FlowRunStatus.Succeeded) Assert.AreEqual(4, result.Output!.Value.GetProperty("value").GetInt32());
            else Assert.AreEqual("data_contract_violation", result.Steps.Single(step => step.StepName == "classify").Error?.Code);
            return;
        }
        if (expected == FlowRunStatus.Failed)
        {
            Assert.AreEqual("agent_constraint_tool_count_unsatisfied", result.Steps.Single(step => step.StepName == "classify").Error?.Code);
            Assert.IsTrue(result.Steps.Any(step => step.StepName == "error"));
        }
        Assert.AreEqual(retries == 0 ? 1 : 2, tool.Calls);
        Assert.AreEqual(retries != 0, model.Corrected);
        Assert.AreEqual(retries == 0 ? 1 : 2, model.ToolRequests,
            "The resumed Worker must replay the first provider response and dispatch each logical call once.");
    }

    [TestMethod]
    public async Task BootstrapRejectsUnknownConstraintAndUnexposedToolWithoutPublishing()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        var agent = await client.GetFromJsonAsync<AgentResource>("/api/agents/sql-expert", ct);
        var services = factory.Services;
        var actor = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        using var scope = services.GetRequiredService<IRequestContextScopeFactory>().Push(actor);
        var owner = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var flows = services.GetRequiredService<FlowService>();
        var handler = new FlowBootstrapResourceHandler(flows, services.GetRequiredService<IFlowDefinitionValidator>(), TimeProvider.System);
        var profile = new BootstrapResourceOperationContext("tool-constraint", AppContext.BaseDirectory, BootstrapProfileScope.Workspace,
            new(actor.TenantId, actor.WorkspaceId));
        const string flow = "unsupported-constraint";
        var missing = ConstraintResource(flow, new(agent!.Metadata.Name), new FlowToolCallsConstraint
        {
            Id = "required-source",
            Tool = "unexposed",
            Operator = FlowToolCallOperator.AtLeast,
            CountMode = FlowToolCallCountMode.Dispatched,
            Count = 1
        });
        var unknown = missing with
        {
            Definition = JsonSerializer.Deserialize<JsonElement>(missing.Definition.GetRawText()
                .Replace("toolCalls", "unsupportedRule", StringComparison.Ordinal))
        };
        var invalid = await Assert.ThrowsExactlyAsync<JsonException>(() => handler.PlanAsync(unknown, profile, new(), ct));
        StringAssert.Contains(invalid.Message, "unsupportedRule");
        StringAssert.Contains(invalid.Path!, "constraints");
        Assert.IsNull(await flows.GetExactAsync(owner, new(flow), ct));

        var unavailable = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => handler.ApplyAsync(missing, profile, ct));
        Assert.AreEqual("agent_constraint_tool_unavailable", unavailable.Code);
        StringAssert.Contains(unavailable.Message, "required-source");
        Assert.IsNull(await flows.GetVersionExactAsync(owner, new(flow), "1.0.0", ct));
    }

    [TestMethod]
    public async Task DesignerReportsUnavailableCatalogAsAConstraintDiagnostic()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services => services.AddSingleton<IToolCatalog>(new UnavailableCatalog()));
        });
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/flows/agent-constraint-tools",
            new FlowAgentConstraintChoicesRequest(new("sql-expert"), ResourceNamespace.Default));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("agent_constraint_tool_unavailable", problem.GetProperty("title").GetString());
        StringAssert.Contains(problem.GetProperty("detail").GetString()!, "Select a revision");
    }

    [TestMethod]
    public async Task DesignerAndBootstrapRequireOneExactSynchronousExposure()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var selected = new TestTool("one", "verify");
        var catalog = new TestCatalog([selected, new TestTool("two", "verify"),
            new TestTool("approval", "confirm", RequiresApproval: true),
            new TestTool("async", "later", Execution: new(true, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)))]);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services => services.AddSingleton<IToolCatalog>(catalog));
        });
        using var client = factory.CreateClient();
        var agent = new FlowResourceReference("sql-expert");
        using var response = await client.PostAsJsonAsync("/api/flows/agent-constraint-tools",
            new FlowAgentConstraintChoicesRequest(agent, ResourceNamespace.Default), ct);
        response.EnsureSuccessStatusCode();
        var choices = (await response.Content.ReadFromJsonAsync<FlowAgentConstraintTool[]>(ct))!;
        CollectionAssert.AreEquivalent(new[] { "one", "two" }, choices.Select(tool => tool.Id).ToArray());

        var services = factory.Services;
        var actor = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        using var scope = services.GetRequiredService<IRequestContextScopeFactory>().Push(actor);
        var owner = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var validator = services.GetRequiredService<IFlowDefinitionValidator>();
        var flows = services.GetRequiredService<FlowService>();
        var handler = new FlowBootstrapResourceHandler(flows, validator, TimeProvider.System);
        var profile = new BootstrapResourceOperationContext("tool-constraint", AppContext.BaseDirectory, BootstrapProfileScope.Workspace,
            new(actor.TenantId, actor.WorkspaceId));
        var rule = new FlowToolCallsConstraint
        {
            Id = "uses-tool",
            Tool = selected.Name,
            Operator = FlowToolCallOperator.Exactly,
            CountMode = FlowToolCallCountMode.Successful,
            Count = 2
        };
        var pinned = rule with { ToolUid = selected.Uid, ToolGeneration = selected.Generation };
        foreach (var (name, invalid) in new[]
        {
            ("ambiguous", rule), ("stale", pinned with { ToolGeneration = 2 }),
            ("replaced", pinned with { ToolUid = Guid.NewGuid() }), ("approval", rule with { Tool = "approval" })
        })
        {
            var resource = ConstraintResource(name, agent, invalid);
            var graph = resource.Definition.Deserialize<DeclarativeFlowDefinition>(JsonSerializerOptions.Web)!.Graph!;
            var validation = await validator.ValidateAsync(graph, new(OwnerFlowId: new(name)) { OwnerScopeRef = owner }, ct);
            Assert.IsTrue(validation.Issues.Any(issue => issue.Code == "agent_constraint_tool_unavailable"), name);
            var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => handler.ApplyAsync(resource, profile, ct));
            Assert.AreEqual("agent_constraint_tool_unavailable", error.Code, name);
            Assert.IsNull(await flows.GetVersionExactAsync(owner, new(name), "1.0.0", ct));
        }

        const string exact = "exact-exposure";
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(ConstraintResource(exact, agent, pinned), profile, ct));
        var version = await flows.GetVersionExactAsync(owner, new(exact), "1.0.0", ct);
        Assert.AreEqual(pinned with { Tool = selected.Id }, version!.Value.Graph!.Steps.OfType<AgentFlowStepDefinition>().Single().Constraints!.Single());
    }

    private sealed record TestTool(string Id, string Name, bool RequiresApproval = false, RuntimeToolExecutionPolicy? Execution = null) : IAgentTool
    {
        public Guid? Uid { get; } = Guid.NewGuid();
        public long? Generation => 1;
        public string? Description => null;
        public string? ProviderId => null;
        public string? ExternalId => null;
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new { });
        public JsonElement? OutputSchema => null;
    }

    private sealed class TestCatalog(IReadOnlyCollection<IAgentTool> tools) : IToolCatalog
    {
        public ValueTask<IReadOnlyCollection<IAgentTool>> ResolveAsync(IEnumerable<string> toolIds, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(tools);
    }

    private sealed class UnavailableCatalog : IToolCatalog
    {
        public ValueTask<IReadOnlyCollection<IAgentTool>> ResolveAsync(IEnumerable<string> toolIds, CancellationToken cancellationToken = default)
            => throw new ToolResolutionException("tool_stale", "The Tool no longer matches the Agent revision.");
    }

    private static BootstrapResourceDocument ConstraintResource(string flow, FlowResourceReference agent, FlowAgentConstraint rule)
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps = [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "classify", Agent = agent, Constraints = [rule] },
                new OutputFlowStepDefinition { Name = "done", Outcome = FlowOutputOutcome.Success },
                new OutputFlowStepDefinition { Name = "error", Outcome = FlowOutputOutcome.Error }],
            Transitions = [
                new("start", "input", "completed", "classify"),
                new("success", "classify", "success", "done"),
                new("failure", "classify", "error", "error")]
        };
        return new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = FlowResourceKinds.Flow,
            Metadata = new() { Name = flow },
            Definition = JsonSerializer.SerializeToElement(new DeclarativeFlowDefinition
            {
                DisplayName = "Tool constraint witness",
                Version = "1.0.0",
                Publish = true,
                Activate = true,
                Spec = new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input)], []),
                Graph = graph
            }, JsonSerializerOptions.Web)
        };
    }

    private sealed class HoldAcknowledgement(HttpMessageHandler inner, TaskCompletionSource paused, string interruption) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri?.AbsolutePath;
            var hold = interruption == "tool" && path == AwpProtocol.InvokeToolPath;
            if (interruption == "review" && path == AwpProtocol.ReviewAgentConstraintsPath && request.Content is not null)
            {
                using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                hold = body.RootElement.GetProperty("payload").TryGetProperty("candidate", out var candidate)
                    && candidate.ValueKind == JsonValueKind.String;
            }
            var response = await base.SendAsync(request, ct);
            if (!hold || !response.IsSuccessStatusCode) return response;
            response.Dispose();
            paused.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The interrupted Worker cannot receive this acknowledgement.");
        }
    }

    private sealed class CountingTool(string operation) : IInternalMcpToolHandler
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public InternalMcpToolDefinition Definition { get; } = new(operation, "Fixture classifier", null,
            JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}"""),
            JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}"""));
        public Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken ct) =>
            Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { call = Interlocked.Increment(ref calls) }));
    }

    private sealed class CorrectionModel(string? custom, string operation, bool emptyFirstAnswer, bool outputContract) : IChatClientResolver, IChatClient
    {
        private int toolRequests;
        private int outputRequests;
        public int ToolRequests => Volatile.Read(ref toolRequests);
        public int OutputRequests => Volatile.Read(ref outputRequests);
        public bool Corrected { get; private set; }
        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken ct = default) =>
            ValueTask.FromResult<IChatClient>(this);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var history = messages.ToArray();
            if (outputContract)
            {
                var attempt = Interlocked.Increment(ref outputRequests);
                var corrected = history.Any(message => message.Role == ChatRole.User
                    && message.Text.Contains("json_schema_instance_additional_property", StringComparison.Ordinal));
                Assert.AreEqual(attempt > 1, corrected, "The replacement Worker must continue with the recorded diagnostic.");
                var answer = corrected ? """{"value":4}""" : """{"value":4,"extra":true}""";
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)) { FinishReason = ChatFinishReason.Stop });
            }
            Corrected |= history.Any(message => message.Role == ChatRole.User && (custom is null
                ? message.Text.Contains("Complete the required Tool calls", StringComparison.Ordinal) : message.Text == custom));
            var count = history.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Count();
            if (!Corrected && count > 0 || count >= 2)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    emptyFirstAnswer && !Corrected ? "" : "classified"))
                { FinishReason = ChatFinishReason.Stop });
            var tool = options!.Tools!.OfType<AIFunctionDeclaration>().Single(option => option.Name == operation);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent($"call-{Interlocked.Increment(ref toolRequests)}", tool.Name, new Dictionary<string, object?>())]))
            { FinishReason = ChatFinishReason.ToolCalls });
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type type, object? key = null) => type.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
