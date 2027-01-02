using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class RuntimeWorkerOperationGatewayTests
{
    [TestMethod]
    public async Task ArtifactAccessAfterStepAdmissionRevalidatesTheOriginalDelegation()
    {
        var scope = new FlowRunScope(Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid());
        var token = new ExecutionDelegationEvidence(Guid.NewGuid(), scope.WorkspaceId.Value, [AuthorizationPermissions.RunsExecute]);
        var graph = new FlowGraphDefinition { EntryStep = "files", Steps = [new ForeachArtifactsFlowStepDefinition { Name = "files" }] };
        var flow = new FlowRun
        {
            Id = "run",
            Scope = scope,
            WorkspaceId = scope.WorkspaceId,
            FlowId = new("processing"),
            FlowVersion = "1.0.0",
            VerifiedOrigin = ExecutionOriginEvidence.User(scope.PrincipalId, "run", LogicalContextKind.FlowRun) with { Delegation = token },
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = DateTimeOffset.UnixEpoch,
            DefinitionSnapshot = new(scope.ScopeRef, new("processing"), "1.0.0", null, null!,
                new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, graph)
        };
        var repository = new Mock<IFlowRepository>();
        repository.Setup(value => value.GetRunExactAsync(scope.ScopeRef, flow.Id, default))
            .ReturnsAsync(new StoredFlowRun(flow, "v1", DateTimeOffset.UnixEpoch));
        var identities = new Mock<IIdentityStore>();
        identities.Setup(value => value.GetPrincipalAsync(scope.PrincipalId, default)).ReturnsAsync(
            new Principal(scope.PrincipalId, PrincipalKind.Human, "Caller", null, PrincipalStatus.Active, DateTimeOffset.UnixEpoch));
        var tokens = new Mock<IPersonalAccessTokenStore>();
        tokens.Setup(value => value.GetCredentialAsync(token.TokenUid, default)).ReturnsAsync((PersonalAccessTokenCredential?)null);
        var context = new CurrentRequestContext();
        var execution = new WorkspaceFlowRunExecutionScope(identities.Object, null!, null!, context, new(tokens.Object, TimeProvider.System));
        var gateway = new RuntimeWorkerOperationGateway(null!, null!, null!, null!, repository.Object, null!, null!, null!, null!,
            TimeProvider.System, context, NullLogger<RuntimeWorkerOperationGateway>.Instance, flowScopes: execution);

        var refusal = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            gateway.ProcessArtifactAsync(scope.ScopeRef, scope.WorkspaceId, flow.Id, "files", 0, "open", flow.Input, default));
        Assert.AreEqual("flow_run_authorization_denied", refusal.Code);
        tokens.Verify(value => value.GetCredentialAsync(token.TokenUid, default), Times.Once);
        Assert.AreEqual(ControlPlaneAccessMode.Unavailable, context.AccessMode);
    }

    [TestMethod]
    public async Task PreparationReceivesTheTriggerOriginAndRechecksTheDelegationWhenResumed()
    {
        var scope = new FlowRunScope(Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid());
        var delegation = new ExecutionDelegationEvidence(Guid.NewGuid(), scope.WorkspaceId.Value, [AuthorizationPermissions.RunsExecute]);
        var origin = new ExecutionOriginEvidence(new(InitiatorKind.Trigger, Guid.NewGuid()), new(InitiatorKind.Trigger, Guid.NewGuid()), [], delegation);
        var contexts = new CurrentRequestContext();
        var input = JsonSerializer.SerializeToElement(new { });
        var pipeline = new Mock<IToolExecutionPipeline>();
        RequestContext? captured = null;
        pipeline.Setup(value => value.ExecuteAsync(It.IsAny<ToolExecutionContext>(), default))
            .Callback<ToolExecutionContext, CancellationToken>((_, _) => captured = contexts.Current)
            .ReturnsAsync((JsonElement?)JsonSerializer.SerializeToElement(new { text = "ready" }));
        var gateway = new RuntimeWorkerOperationGateway(null!, pipeline.Object, null!, null!, null!, null!, null!, null!, null!,
            TimeProvider.System, contexts, NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var tool = new RuntimeExecutionToolMaterial("catalog-tool", ResourceNamespace.Default, "Catalog Tool", null,
            input, null, false, "provider", ResourceNamespace.Default, "external");
        var request = new RuntimeGovernedToolRequest(Agent(), tool, Guid.NewGuid(), Guid.Empty, Guid.Empty, null, scope.TenantId,
            scope.WorkspaceId, scope.PrincipalId, "runtime-run", input, null)
        {
            ContextPreparation = new("provider", "sha256:digest", tool, input, "/text", 100),
            VerifiedOrigin = origin,
            Delegation = delegation
        };
        _ = await gateway.InvokeToolAsync(request, default);
        Assert.IsNotNull(captured);
        Assert.AreEqual(origin, captured.VerifiedOrigin);
        Assert.AreEqual(delegation.TokenUid, captured.Restriction?.PersonalAccessTokenId);
        Assert.AreEqual(ControlPlaneAccessMode.Unavailable, contexts.AccessMode);

        var credential = new PersonalAccessToken(delegation.TokenUid, scope.PrincipalId, scope.WorkspaceId.Value, "test", "test",
            delegation.PermissionCeiling, DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue, null, null);
        var tokens = new Mock<IPersonalAccessTokenStore>();
        tokens.Setup(value => value.GetCredentialAsync(credential.Id, default))
            .ReturnsAsync(() => new PersonalAccessTokenCredential(credential, []));
        var identities = new Mock<IIdentityStore>();
        identities.Setup(value => value.GetPrincipalAsync(scope.PrincipalId, default)).ReturnsAsync(
            new Principal(scope.PrincipalId, PrincipalKind.Human, "Caller", null, PrincipalStatus.Active, DateTimeOffset.UnixEpoch));
        identities.Setup(value => value.GetTenantAsync(scope.TenantId, default)).ReturnsAsync(
            new Tenant(scope.TenantId, "test", "Test", TenantStatus.Active, DateTimeOffset.UnixEpoch));
        var platform = new Mock<IPlatformAuthorizationService>();
        platform.Setup(value => value.IsPlatformAdministratorAsync(scope.PrincipalId, default)).ReturnsAsync(true);
        var policy = new PermissionAuthorizationService(identities.Object, platform.Object, tokens.Object, TimeProvider.System);
        Assert.IsTrue((await policy.GetPermissionsAsync(captured, default)).SetEquals(delegation.PermissionCeiling));
        credential = credential with { RevokedAt = DateTimeOffset.UnixEpoch };
        var resumed = RequestContext.Resume(captured.PrincipalId, captured.TenantId, captured.WorkspaceId, captured.VerifiedOrigin);
        Assert.IsEmpty(await policy.GetPermissionsAsync(resumed, default));
    }

    [TestMethod]
    public async Task ModelInvocationRunsInsideAssignedWorkspaceContext()
    {
        var tenantId = Guid.NewGuid();
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var principalId = Guid.NewGuid();
        var scopes = new RecordingRequestContextScopes();
        var resolver = new ContextAssertingChatClientResolver(scopes, tenantId, workspaceId.Value, principalId);
        var gateway = new RuntimeWorkerOperationGateway(
            resolver, null!, null!, null!, null!, null!, null!, null!, null!, TimeProvider.System, scopes,
            NullLogger<RuntimeWorkerOperationGateway>.Instance);

        var response = await gateway.InvokeModelAsync(new RuntimeGovernedModelRequest(
            Agent(),
            [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("Hello")])],
            [new("handoff_to_reviewer", "Transfer to the reviewer.",
                System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }))],
            new RuntimeExecutionOptions(),
            tenantId,
            workspaceId,
            principalId), default);

        Assert.AreEqual("OK", Assert.IsInstanceOfType<RuntimeGovernedModelText>(response.Contents.Single()).Text);
        Assert.AreEqual("handoff_to_reviewer",
            Assert.IsInstanceOfType<AIFunctionDeclaration>(resolver.LastOptions?.Tools?.Single()).Name);
        Assert.AreEqual(ControlPlaneAccessMode.Unavailable, scopes.AccessMode);
    }

    [TestMethod]
    [DataRow(null, "Tool default", false)]
    [DataRow("Flow custom text", "Flow custom text", false)]
    [DataRow("Flow custom text", null, true)]
    public async Task DirectToolHandoffSuppliesEffectiveInstructionsToTheModel(string? personalization, string? expected, bool conditional)
    {
        var tenant = Guid.NewGuid();
        var workspace = new WorkspaceId(Guid.NewGuid());
        var principal = Guid.NewGuid();
        var scopes = new RecordingRequestContextScopes();
        var resolver = new ContextAssertingChatClientResolver(scopes, tenant, workspace.Value, principal);
        var gateway = new RuntimeWorkerOperationGateway(resolver, null!, null!, null!, null!, null!, null!, null!, null!,
            TimeProvider.System, scopes, NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "agent",
            Steps =
            [
                new AgentFlowStepDefinition { Name = "agent", Agent = new("agent") },
                new ToolFlowStepDefinition
                {
                    Name = "tool",
                    Tool = new("tool") { InputSchema = schema, UpstreamAgentInstructions = "Tool default" },
                    ArgumentsMapping = JsonSerializer.SerializeToElement("${transition.output}"),
                    UpstreamAgentInstructionsOverride = personalization
                }
            ],
            Transitions = [new("handoff", "agent", "success", "tool", conditional ? "true" : null)]
        };
        var contract = FlowDataContracts.AgentOutput(graph, "agent", "run", "agent:fixture", null, null, null);
        var instructions = RuntimeExecutionMaterialResolver.UpstreamAgentInstructions(graph);
        await gateway.InvokeModelAsync(new(Agent() with
        { Instructions = FlowDataContracts.AgentInstructions("Prepare a title.", null, contract, null) },
            [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("Hello")])], [],
            new RuntimeExecutionOptions(), tenant, workspace, principal)
        { UpstreamAgentInstructions = instructions.GetValueOrDefault("agent") }, default);

        var prompt = resolver.LastOptions?.Instructions ?? string.Empty;
        if (expected is not null)
        {
            StringAssert.Contains(prompt, expected);
            StringAssert.Contains(prompt, "Output data contract for this invocation");
        }
        else
            Assert.DoesNotContain("Instructions for preparing the next Flow Tool's input", prompt);
        if (personalization is not null) Assert.DoesNotContain("Tool default", prompt);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RoutedAgentReceivesOnlyTheExecutingStepsToolContractAndGuidance(bool secondIsStatic)
    {
        var scope = new FlowRunScope(Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid());
        var scopes = new RecordingRequestContextScopes();
        var resolver = new ContextAssertingChatClientResolver(scopes, scope.TenantId, scope.WorkspaceId.Value, scope.PrincipalId);
        var gateway = new RuntimeWorkerOperationGateway(resolver, null!, null!, null!, null!, null!, null!, null!, null!,
            TimeProvider.System, scopes, NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var first = JsonSerializer.SerializeToElement(new { type = "object", properties = new { title = new { type = "string" } } });
        var second = JsonSerializer.SerializeToElement(new { type = "object", properties = new { count = new { type = "integer" } } });
        var selected = new FlowResourceReference("${steps.router.output.selectedAgent}");
        var mapping = JsonSerializer.SerializeToElement("${transition.output}");
        var graph = new FlowGraphDefinition
        {
            EntryStep = "router",
            Steps =
            [
                new RouterFlowStepDefinition { Name = "router", Candidates = [new("sql", new("sql-expert"))] },
                new AgentFlowStepDefinition { Name = "dynamic-agent", Agent = selected },
                new ToolFlowStepDefinition { Name = "publish", ArgumentsMapping = mapping,
                    Tool = new("publish") { InputSchema = first, UpstreamAgentInstructions = "Prepare the title." } },
                new AgentFlowStepDefinition { Name = "same-agent", Agent = secondIsStatic ? new("sql-expert") : selected },
                new ToolFlowStepDefinition { Name = "report", ArgumentsMapping = mapping,
                    Tool = new("report") { InputSchema = second, UpstreamAgentInstructions = "Report the count." } }
            ],
            Transitions =
            [
                new("route", "router", "selected", "dynamic-agent"),
                new("first", "dynamic-agent", "success", "publish"),
                new("next", "publish", "success", "same-agent"),
                new("second", "same-agent", "success", "report")
            ]
        };
        var run = new FlowRun
        {
            Id = "run",
            Scope = scope,
            FlowId = new("routed"),
            FlowVersion = "1.0.0",
            CreatedAt = DateTimeOffset.UnixEpoch,
            Input = JsonSerializer.SerializeToElement("SQL"),
            DefinitionSnapshot = new(scope.ScopeRef, new("routed"), "1.0.0", null,
                new DirectFlowDefinition(new(FlowTargetKind.Agent, "unused")), new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, graph),
            Steps = [new() { StepName = "router", StepType = "router", Status = FlowStepRunStatus.Succeeded,
                Output = JsonSerializer.SerializeToElement(new { selectedRoute = "sql", selectedAgent = "sql-expert" }) }]
        };
        var agent = Agent() with { AgentName = "sql-expert" };
        var agents = RuntimeExecutionMaterialResolver.ExecutionAgentReferences(run.DefinitionSnapshot)
            .Select(reference => agent with { ParticipantId = reference.ParticipantId }).ToArray();
        var participants = RuntimeExecutionMaterialResolver.ContextParticipants(run, agents);
        var guidance = RuntimeExecutionMaterialResolver.UpstreamAgentInstructions(graph);
        foreach (var (step, expected, other, instructions, excluded) in new[]
        {
            ("dynamic-agent", first, second, "Prepare the title.", "Report the count."),
            ("same-agent", second, first, "Report the count.", "Prepare the title.")
        })
        {
            var participant = secondIsStatic && step == "same-agent" ? step : "Agent:sql-expert";
            Assert.IsTrue(participants.ContainsKey(step), $"Missing participant for {step}");
            Assert.AreEqual(participant, participants[step].Single());
            var material = RuntimeExecutionMaterialResolver.WithFlowInstructions(run,
                agents.Single(value => value.ParticipantId == participant), participants);
            Assert.AreEqual(participant, material.ParticipantId);
            var contract = material.RoutedModelOutputContracts?.GetValueOrDefault(step)?.Contract ?? material.ModelOutputContract?.Contract;
            Assert.IsNotNull(contract?.Schema);
            Assert.IsTrue(JsonElement.DeepEquals(expected, contract.Schema.Value));
            Assert.IsFalse(JsonElement.DeepEquals(other, contract.Schema.Value));
            var request = new RuntimeGovernedModelRequest(material,
                [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("Hello")])], [],
                new RuntimeExecutionOptions(), scope.TenantId, scope.WorkspaceId, scope.PrincipalId)
            { StepName = step, UpstreamAgentInstructions = guidance[step] };
            if (step == "dynamic-agent")
                await gateway.InvokeModelAsync(request, default);
            else
                await foreach (var _ in gateway.StreamModelAsync(request, default)) { }
            var prompt = resolver.LastOptions?.Instructions ?? string.Empty;
            StringAssert.Contains(prompt, instructions);
            StringAssert.Contains(prompt, expected.GetRawText());
            Assert.DoesNotContain(other.GetRawText(), prompt);
            Assert.DoesNotContain(excluded, prompt);
        }
    }

    [TestMethod]
    public async Task ModelStreamingKeepsAssignedWorkspaceContextUntilEnumerationCompletes()
    {
        var tenantId = Guid.NewGuid();
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var principalId = Guid.NewGuid();
        var scopes = new RecordingRequestContextScopes();
        var resolver = new ContextAssertingChatClientResolver(scopes, tenantId, workspaceId.Value, principalId);
        var gateway = new RuntimeWorkerOperationGateway(
            resolver, null!, null!, null!, null!, null!, null!, null!, null!, TimeProvider.System, scopes,
            NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var updates = new List<RuntimeGovernedModelUpdate>();

        await foreach (var update in gateway.StreamModelAsync(new RuntimeGovernedModelRequest(
            Agent(),
            [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("Hello")])],
            [],
            new RuntimeExecutionOptions(),
            tenantId,
            workspaceId,
            principalId), default))
        {
            Assert.AreEqual(ControlPlaneAccessMode.Workspace, scopes.AccessMode);
            updates.Add(update);
        }

        Assert.HasCount(2, updates);
        Assert.AreEqual("O", Assert.IsInstanceOfType<RuntimeGovernedModelText>(updates[0].Contents.Single()).Text);
        Assert.AreEqual(2, updates[1].InputTokens);
        Assert.AreEqual(1, updates[1].OutputTokens);
        Assert.AreEqual(ControlPlaneAccessMode.Unavailable, scopes.AccessMode);
    }

    [TestMethod]
    public async Task ModelInvocationUsesPinnedInstanceModelProfileScope()
    {
        var scopes = new RecordingRequestContextScopes();
        var resolver = new AccessModeAssertingChatClientResolver(scopes, ControlPlaneAccessMode.System);
        var gateway = new RuntimeWorkerOperationGateway(
            resolver, null!, null!, null!, null!, null!, null!, null!, null!, TimeProvider.System, scopes,
            NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var agent = Agent() with { ModelProfileScopeRef = ResourceScopeRef.Instance };

        var response = await gateway.InvokeModelAsync(new RuntimeGovernedModelRequest(
            agent,
            [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("Hello")])],
            [],
            new RuntimeExecutionOptions(),
            Guid.NewGuid(),
            new WorkspaceId(Guid.NewGuid()),
            Guid.NewGuid()), default);

        Assert.AreEqual("OK", Assert.IsInstanceOfType<RuntimeGovernedModelText>(response.Contents.Single()).Text);
        Assert.AreEqual(ResourceScopeRef.Instance, resolver.RequestedScope);
        Assert.AreEqual(ControlPlaneAccessMode.Unavailable, scopes.AccessMode);
    }

    [TestMethod]
    [DataRow(ResourceScopeKind.Instance, ControlPlaneAccessMode.Instance)]
    [DataRow(ResourceScopeKind.Tenant, ControlPlaneAccessMode.TenantAdministration)]
    [DataRow(ResourceScopeKind.Workspace, ControlPlaneAccessMode.Workspace)]
    public void FlowExecutionPreservesLogicalAndOperationalContextsAndRestoresWorkerScope(
        ResourceScopeKind kind, ControlPlaneAccessMode expectedMode)
    {
        var context = new CurrentRequestContext();
        var scope = new FlowRunScope(Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid());
        scope = scope with
        {
            LogicalScopeRef = kind switch
            {
                ResourceScopeKind.Instance => ResourceScopeRef.Instance,
                ResourceScopeKind.Tenant => ResourceScopeRef.Tenant(scope.TenantId),
                _ => ResourceScopeRef.Workspace(scope.WorkspaceId.Value)
            }
        };
        var execution = new WorkspaceFlowRunExecutionScope(null!, null!, null!, context);
        using var worker = context.PushSystem();
        using (execution.Enter(scope))
        {
            Assert.AreEqual(expectedMode, context.AccessMode);
            Assert.AreEqual(scope.WorkspaceId.Value, context.Current.WorkspaceId);
            Assert.AreEqual(scope.TenantId, context.Current.TenantId);
            Assert.AreEqual(scope.PrincipalId, context.Current.PrincipalId);
            Assert.AreEqual(scope, execution.Current);
        }
        Assert.AreEqual(ControlPlaneAccessMode.System, context.AccessMode);
        Assert.IsNull(execution.Current);
        Assert.ThrowsExactly<InvalidOperationException>(() => { _ = context.Current; });
    }

    [TestMethod]
    [DataRow(false, "{\"request\":{\"request\":{}}}", "$.request.request")]
    [DataRow(true, "{\"request\":{\"request\":{},\"pageSize\":1}}", "$.request.request")]
    [DataRow(true, "{\"request\":{\"request\":{\"unknown\":1}}}", "$.request.unknown")]
    [DataRow(true, "{\"request\":{\"request\":{\"request\":{}}}}", "$.request.request")]
    [DataRow(false, "{\"pageSize\":1}", "$.pageSize")]
    [DataRow(true, "{\"pageSize\":1,\"request\":{\"pageSize\":2}}", "$.pageSize")]
    [DataRow(true, "{\"pageSize\":1,\"pageSize\":2}", "$.pageSize")]
    [DataRow(true, "{\"pageSize\":1,\"unknown\":2}", "$.pageSize")]
    [DataRow(true, "{\"query\":{}}", "$.query")]
    [DataRow(true, "{\"cursor\":\"p_test\"}", "$.request.cursor")]
    public void QueryEnvelopeCompatibilityStillRejectsInvalidToolArguments(bool knowledgeQuery, string json, string expectedPath)
    {
        using var gateway = new RuntimeWorkerOperationGateway(null!, null!, null!, null!, null!, null!, null!, null!, null!,
            TimeProvider.System, new RecordingRequestContextScopes(), NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"request":{"type":"object","properties":{"pageSize":{"type":"integer"}},
            "additionalProperties":false}},"additionalProperties":false}
            """);
        var tool = new RuntimeExecutionToolMaterial("query", ResourceNamespace.Default, "query", null, schema, null, false,
            "provider", ResourceNamespace.Default, "external")
        { Continuation = knowledgeQuery ? RuntimeToolContinuations.KnowledgeQuery : null };

        var error = Assert.ThrowsExactly<RuntimeGovernedOperationException>(() =>
            gateway.ValidateDeferredToolArguments(tool, JsonSerializer.Deserialize<JsonElement>(json)));

        Assert.AreEqual("tool_argument_unknown", error.Code);
        Assert.AreEqual(expectedPath, error.ContractFailure?.Path);
    }

    [TestMethod]
    [DataRow("/text", true)]
    [DataRow("/missing", false)]
    public async Task RequiredContextProjectsTheGovernedResultAndDisablesOrdinaryCapture(string outputPath, bool present)
    {
        var pipeline = new RecordingToolPipeline { Result = JsonSerializer.SerializeToElement(new { text = "Required context", locator = "protected" }) };
        var gateway = new RuntimeWorkerOperationGateway(null!, pipeline, null!, null!, null!, null!, null!, null!, null!,
            TimeProvider.System, new RecordingRequestContextScopes(), NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var input = JsonSerializer.SerializeToElement(new { });
        var tool = new RuntimeExecutionToolMaterial("catalog-tool", ResourceNamespace.Default, "Catalog Tool", null,
            input, null, false, "provider", ResourceNamespace.Default, "external");
        var request = new RuntimeGovernedToolRequest(Agent(), tool, Guid.NewGuid(), Guid.Empty, Guid.Empty, null, Guid.NewGuid(),
            new WorkspaceId(Guid.NewGuid()), Guid.NewGuid(), "runtime-run", input, null)
        {
            ContextPreparation = new("provider", "sha256:digest", tool, input, outputPath, 100),
            PersistArguments = true,
            PersistResponse = true
        };

        if (present)
            Assert.AreEqual("Required context", (await gateway.InvokeToolAsync(request, default))?.GetString());
        else
            Assert.AreEqual("required_context_unavailable",
                (await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => gateway.InvokeToolAsync(request, default))).Code);

        var invocation = pipeline.Invocations.Single();
        Assert.AreEqual(false, invocation.PersistArguments);
        Assert.AreEqual(false, invocation.PersistResponse);
    }

    [TestMethod]
    public async Task ToolCallsReusingAProviderIdInTheSameTurnHaveDistinctInvocationIds()
    {
        var pipeline = new RecordingToolPipeline();
        var gateway = new RuntimeWorkerOperationGateway(null!, pipeline, null!, null!, null!, null!, null!, null!, null!,
            TimeProvider.System, new RecordingRequestContextScopes(), NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var tool = new RuntimeExecutionToolMaterial("catalog-tool", ResourceNamespace.Default, "Catalog Tool", null,
            JsonSerializer.SerializeToElement(new { }), null, false, "provider", ResourceNamespace.Default, "external");
        var first = new RuntimeGovernedToolRequest(Agent(), tool, RuntimeToolCallIdentity.FromModelCallId("call-0"),
            Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid(),
            "runtime-run", JsonSerializer.SerializeToElement(new { value = "first" }), null)
        {
            InvocationRequestId = Guid.NewGuid()
        };
        var second = first with
        {
            InvocationRequestId = Guid.NewGuid(),
            Arguments = JsonSerializer.SerializeToElement(new { value = "second" })
        };

        await gateway.InvokeToolAsync(first, default);
        await gateway.InvokeToolAsync(second, default);
        await gateway.InvokeToolAsync(second, default);

        var attempts = pipeline.Invocations;
        Assert.HasCount(3, attempts);
        Assert.IsTrue(attempts.All(attempt => attempt.ToolCallId == first.ToolCallId.ToString("D")));
        Assert.AreNotEqual(attempts[0].InvocationId, attempts[1].InvocationId);
        Assert.AreEqual(attempts[1].InvocationId, attempts[2].InvocationId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ToolFailureIsLoggedWithCorrelationAndWithoutArgumentsOrInnerException(bool paginated)
    {
        var logger = new RecordingLogger();
        var scopes = new RecordingRequestContextScopes();
        var gateway = new RuntimeWorkerOperationGateway(null!, new FailingToolPipeline(), null!, null!, null!,
            null!, null!, null!, null!, TimeProvider.System, scopes, logger);
        var tool = new RuntimeExecutionToolMaterial("catalog-tool", ResourceNamespace.Default, "Catalog Tool", null,
            JsonSerializer.SerializeToElement(new { }), null, false, "provider", ResourceNamespace.Default, "external")
        { Continuation = paginated ? new(1, "/after", "/next") { LifetimeSeconds = 120 } : null };
        var request = new RuntimeGovernedToolRequest(Agent(), tool, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            null, Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid(), "runtime-run",
            JsonSerializer.SerializeToElement(new { credential = "private-tool-argument" }), null);

        var error = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => gateway.InvokeToolAsync(request, default));

        Assert.AreEqual("tool_definition_timed_out", error.Code);
        Assert.AreEqual(LogLevel.Warning, logger.Level);
        Assert.AreEqual("tool_definition_timed_out", logger.Properties["ErrorCode"]);
        Assert.AreEqual(paginated ? "tool_definition_timed_out" : "Acquisition exceeded its timeout.", logger.Properties["ErrorDetail"]);
        Assert.AreEqual(paginated ? "The paginated Tool invocation failed." : "Acquisition exceeded its timeout.", error.Message);
        Assert.AreEqual(request.RunId, logger.Properties["RunId"]);
        Assert.AreEqual(request.ToolCallId, logger.Properties["ToolCallId"]);
        Assert.AreEqual(request.TurnAttemptId, logger.Properties["TurnAttemptId"]);
        Assert.AreEqual(request.ExecutionScopeRef.Value, logger.Properties["ExecutionScopeRef"]);
        Assert.AreEqual(tool.Id, logger.Properties["ToolId"]);
        Assert.IsFalse(logger.Message.Contains("private-tool-argument", StringComparison.Ordinal));
        Assert.IsFalse(logger.Message.Contains("private-inner-detail", StringComparison.Ordinal));
        Assert.IsNull(logger.Exception);
    }

    [TestMethod]
    [DataRow("\"\"", "tool_argument_minimum_length")]
    [DataRow("42", "tool_argument_type_invalid")]
    public async Task InvalidKnowledgeSelectorsProduceGovernedContractFailures(string selectorJson, string code)
    {
        var scopes = new RecordingRequestContextScopes();
        var gateway = new RuntimeWorkerOperationGateway(null!, new ValidatingKnowledgePipeline(), null!, null!, null!,
            null!, null!, null!, null!, TimeProvider.System, scopes, NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var tool = new RuntimeExecutionToolMaterial("status-tool", ResourceNamespace.Default, "Knowledge status", null,
            KnowledgeAccessSchemas.Envelope(KnowledgeSourceOperation.GetStatus), null, false, "provider", ResourceNamespace.Default, "external");
        var arguments = JsonSerializer.SerializeToElement(new
        {
            source = new { name = "private-source-name", @namespace = "default", scopeRef = "/instance", uid = Guid.NewGuid() },
            request = new { snapshotId = JsonSerializer.Deserialize<JsonElement>(selectorJson) }
        });
        var request = new RuntimeGovernedToolRequest(Agent(), tool, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            null, Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid(), "runtime-run", arguments, null);

        var failure = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => gateway.InvokeToolAsync(request, default));

        Assert.AreEqual(code, failure.Code);
        Assert.AreEqual("$.request.snapshotId", failure.ContractFailure?.Path);
        Assert.AreEqual("tool-input", failure.ContractFailure?.Boundary);
        Assert.DoesNotContain("private-source-name", JsonSerializer.Serialize(failure.ContractFailure));
        Assert.AreEqual(ControlPlaneAccessMode.Unavailable, scopes.AccessMode);
    }

    private sealed class RecordingToolPipeline : IToolExecutionPipeline
    {
        public List<ToolExecutionContext> Invocations { get; } = [];
        public JsonElement? Result { get; init; }

        public ValueTask ValidateAsync(ToolExecutionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask<JsonElement?> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            Invocations.Add(context);
            return ValueTask.FromResult(Result);
        }
    }

    private sealed class ValidatingKnowledgePipeline : IToolExecutionPipeline
    {
        public ValueTask<JsonElement?> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken = default)
        {
            ToolInputSchemaValidator.Validate(KnowledgeAccessSchemas.Envelope(KnowledgeSourceOperation.GetStatus), context.Arguments!.Value);
            return ValueTask.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { state = "ready" }));
        }
    }

    private sealed class FailingToolPipeline : IToolExecutionPipeline
    {
        public ValueTask<JsonElement?> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<JsonElement?>(new ToolDefinitionInvocationException("tool_definition_timed_out",
                "Acquisition exceeded its timeout.", new InvalidOperationException("private-inner-detail")));
    }

    private sealed class RecordingLogger : ILogger<RuntimeWorkerOperationGateway>
    {
        public LogLevel Level { get; private set; }
        public string Message { get; private set; } = "";
        public Exception? Exception { get; private set; }
        public Dictionary<string, object?> Properties { get; private set; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Level = logLevel;
            Message = formatter(state, exception);
            Exception = exception;
            Properties = ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(pair => pair.Key, pair => pair.Value);
        }
    }

    private static RuntimeExecutionAgentMaterial Agent() => new(
        "agent-material", "agent", Guid.NewGuid(), "agent", 1, "revision", "hash", "handler",
        "Agent", "Agent", "Instructions", "default-reasoning", ResourceNamespace.Default, []);

    private sealed class ContextAssertingChatClientResolver(
        ICurrentRequestContext context,
        Guid tenantId,
        Guid workspaceId,
        Guid principalId) : IChatClientResolver
    {
        public ChatOptions? LastOptions { get; private set; }

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ResolveAsync(ResourceNamespace.Default, modelProfileName, cancellationToken);

        public ValueTask<IChatClient> ResolveAsync(
            ResourceNamespace @namespace,
            string modelProfileName,
            CancellationToken cancellationToken = default)
        {
            Assert.AreEqual(ControlPlaneAccessMode.Workspace, context.AccessMode);
            Assert.AreEqual(tenantId, context.Current.TenantId);
            Assert.AreEqual(workspaceId, context.Current.WorkspaceId);
            Assert.AreEqual(principalId, context.Current.PrincipalId);
            return ValueTask.FromResult<IChatClient>(new StubChatClient(options => LastOptions = options));
        }
    }

    private sealed class AccessModeAssertingChatClientResolver(
        ICurrentRequestContext context,
        ControlPlaneAccessMode expectedMode) : IChatClientResolver
    {
        public ResourceScopeRef? RequestedScope { get; private set; }

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ResolveAsync(ResourceNamespace.Default, modelProfileName, cancellationToken);

        public ValueTask<IChatClient> ResolveAsync(
            ResourceNamespace @namespace,
            string modelProfileName,
            CancellationToken cancellationToken = default)
        {
            Assert.AreEqual(expectedMode, context.AccessMode);
            return ValueTask.FromResult<IChatClient>(new StubChatClient(_ => { }));
        }

        public ValueTask<IChatClient> ResolveAsync(
            ResourceScopeRef profileScopeRef,
            ResourceNamespace @namespace,
            string modelProfileName,
            CancellationToken cancellationToken = default)
        {
            RequestedScope = profileScopeRef;
            return ResolveAsync(@namespace, modelProfileName, cancellationToken);
        }
    }

    private sealed class StubChatClient(Action<ChatOptions?> captureOptions) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            captureOptions(options);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "OK")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            captureOptions(options);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent("O")])
            {
                ModelId = "model"
            };
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant,
                [new UsageContent(new UsageDetails { InputTokenCount = 2, OutputTokenCount = 1 })])
            {
                ModelId = "model",
                FinishReason = new("stop")
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class RecordingRequestContextScopes : ICurrentRequestContext, IRequestContextScopeFactory
    {
        private RequestContext? current;
        private ControlPlaneAccessMode mode;
        public bool IsInitialized => mode == ControlPlaneAccessMode.Workspace;
        public ControlPlaneAccessMode AccessMode => mode;
        public RequestContext Current => current ?? throw new InvalidOperationException();

        public IDisposable Push(RequestContext context) => Push(ControlPlaneAccessMode.Workspace, context);

        private IDisposable Push(ControlPlaneAccessMode accessMode, RequestContext? context)
        {
            var previous = current;
            var previousMode = mode;
            current = context;
            mode = accessMode;
            return new Scope(() =>
            {
                current = previous;
                mode = previousMode;
            });
        }

        public IDisposable PushTenant(Guid principalId, Guid tenantId, AuthorizationRestriction? restriction = null) =>
            throw new NotSupportedException();

        public IDisposable PushTenantAdministration(RequestContext operationalContext) => throw new NotSupportedException();

        public IDisposable PushInstance(RequestContext operationalContext) => throw new NotSupportedException();

        public IDisposable PushSystem() => Push(ControlPlaneAccessMode.System, null);

        private sealed class Scope(Action dispose) : IDisposable
        {
            private Action? action = dispose;
            public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
        }
    }
}
