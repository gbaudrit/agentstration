using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Runtime;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Runtime.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class ToolGovernanceAuditReaderTests
{
    private static readonly WorkspaceId Workspace = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Principal = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnavailableQueryDoesNotHideOtherCapturedToolResults(bool clipped)
    {
        await WithStoresAsync(async (runtimeRuns, flowRuns, states) =>
        {
            var run = (await runtimeRuns.CreateAsync(RuntimeRun(), default)).Value;
            var captures = new ToolResponseCaptures(states, flowRuns);
            var context = CurrentContext();
            using var requestScope = context.Push(new RequestContext(Principal, Tenant, Workspace.Value));
            var reader = new ToolGovernanceAuditReader(runtimeRuns, flowRuns, context, new RuntimeReadScope(Principal), captures);
            var callId = Guid.NewGuid();
            const string restricted = """{"callId":"query","result":{"items":["fixture-query"]}}""";
            const string ordinary = """{"callId":"http","result":{"items":["fixture-http"]}}""";
            var content = $"[{ordinary},{restricted}]";
            var restrictedStart = ordinary.Length + 2;
            var retainedLength = clipped ? restrictedStart + 2 : content.Length;
            var stored = new StoredToolCapture(ToolResponseCapture.Bounded(content, retainedLength))
            {
                QuerySegments = [new(restrictedStart, clipped ? 2 : restricted.Length, null)]
            };
            await captures.StoreModelInputAsync(ToolExecutionOwnerKind.RuntimeRun, run.ExecutionScopeRef, run.Id, callId,
                stored, DateTimeOffset.UnixEpoch, default);

            var read = await reader.GetModelInputAsync(new()
            {
                OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
                ScopeRef = run.ExecutionScopeRef,
                RunId = run.Id
            }, callId);

            Assert.IsNotNull(read);
            Assert.AreEqual(1, read.UnavailableParts);
            Assert.AreEqual(clipped, read.IsTruncated);
            Assert.AreEqual(read.Content.Length, read.OriginalLength);
            Assert.IsTrue(read.Content.Length <= retainedLength);
            Assert.DoesNotContain("fixture-query", read.Content);
            Assert.Contains(ordinary, read.Content);
            if (!clipped)
            {
                using var disclosed = JsonDocument.Parse(read.Content);
                Assert.IsTrue(disclosed.RootElement[1].GetProperty("contentUnavailable").GetBoolean());
            }
        });
    }

    [TestMethod]
    [DataRow(false, false, true)]
    [DataRow(false, true, null)]
    [DataRow(true, false, true)]
    [DataRow(true, true, null)]
    public async Task FlowGraphToolCapturesHonorTheParentProtection(bool isProtected, bool routed, bool? optIn)
    {
        await WithStoresAsync(async (runtimeRuns, flowRuns, states) =>
        {
            var parent = FlowRun() with
            {
                ProtectedPayloadOwner = isProtected
                    ? ResourceAddress.Create(ResourceNamespace.Default, "KnowledgeSource", "fixture") : null
            };
            await flowRuns.CreateRunAsync(parent, default);
            const string stepName = "lookup";
            var toolReference = new FlowToolReference("lookup");
            FlowStepDefinition step = routed
                ? new ToolRouteFlowStepDefinition { Name = stepName, ToolSet = new("queries", "1.0.0"), Capability = "read" }
                : new ToolFlowStepDefinition { Name = stepName, Tool = toolReference };
            var template = FlowRun();
            var child = template with
            {
                Id = "capture-child",
                ParentFlowRunId = parent.Id,
                RootFlowRunId = parent.Id,
                PersistToolArguments = optIn,
                PersistToolResponses = optIn,
                DefinitionSnapshot = template.DefinitionSnapshot with { Graph = new() { EntryStep = stepName, Steps = [step] } },
                Steps = [new() { StepName = stepName, StepType = routed ? "toolRoute" : "tool" }]
            };
            await flowRuns.CreateRunAsync(child, default);
            var captures = new ToolResponseCaptures(states, flowRuns);
            var context = CurrentContext();
            var executor = new GraphToolFixture(toolReference, child.ExecutionScopeRef);
            using var gateway = new RuntimeWorkerOperationGateway(null!, null!, null!, states, flowRuns, executor,
                executor, null!, null!, TimeProvider.System, context, NullLogger<RuntimeWorkerOperationGateway>.Instance);
            var arguments = JsonSerializer.SerializeToElement(new { text = "fixture arguments" });
            await gateway.InvokeFlowToolAsync(child.ExecutionScopeRef, child.WorkspaceId, child.Id, stepName, arguments, default);
            Assert.IsNotNull(executor.Request);
            Assert.AreEqual(isProtected ? false : optIn, executor.Request.PersistToolArguments);
            Assert.AreEqual(isProtected ? false : optIn, executor.Request.PersistToolResponses);
            Assert.IsTrue(JsonElement.DeepEquals(arguments, executor.Request.Arguments));

            // An earlier stored capture and argument remain subject to the same protection on read.
            var tool = new ToolExecutionContext
            {
                OwnerKind = ToolExecutionOwnerKind.FlowRun,
                RunId = child.Id,
                ScopeRef = child.ExecutionScopeRef,
                ToolId = "lookup",
                ToolName = "lookup",
                ToolCallId = "lookup",
                InvocationId = "first"
            };
            await captures.PublishAsync(new ToolExecutionCompleted(tool, DateTimeOffset.UnixEpoch, TimeSpan.Zero)
            {
                Response = new("fixture content", 15)
            }, default);
            await flowRuns.AppendRunEventAsync(new FlowRunEvent(Workspace, child.Id, 0,
                FlowRunEventType.ToolCallGovernanceEvaluated, stepName, JsonSerializer.SerializeToElement(new
                {
                    tool.ToolCallId,
                    tool.InvocationId,
                    tool.ToolId,
                    tool.ToolName,
                    Arguments = arguments.GetRawText()
                }), DateTimeOffset.UnixEpoch), default);
            var query = new ToolGovernanceAuditQuery
            {
                OwnerKind = tool.OwnerKind,
                ScopeRef = child.ExecutionScopeRef,
                RunId = child.Id,
                ToolCallId = tool.ToolCallId,
                InvocationId = tool.InvocationId
            };
            Assert.IsNotNull(await captures.ReadAsync(query, default));
            using var requestScope = context.Push(new RequestContext(Principal, Tenant, Workspace.Value));
            var reader = new ToolGovernanceAuditReader(runtimeRuns, flowRuns, context, new RuntimeReadScope(Principal), captures);
            if (isProtected)
                await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetResponseAsync(query));
            else
                Assert.AreEqual("fixture content", (await reader.GetResponseAsync(query))!.Content);
            Assert.AreEqual(isProtected ? null : arguments.GetRawText(), (await reader.ListAsync(query)).Items.Single().Arguments);
        });
    }

    [TestMethod]
    public async Task FlowModelPromptReadRequiresTheRecordedLogicalScope()
    {
        await WithStoresAsync(async (runtimeRuns, flowRuns, states) =>
        {
            var template = FlowRun();
            var flow = (await flowRuns.CreateRunAsync(template with
            {
                Scope = template.Scope with { LogicalScopeRef = ResourceScopeRef.Tenant(Tenant) }
            }, default)).Value;
            var captures = new ToolResponseCaptures(states, flowRuns);
            var callId = Guid.NewGuid();
            const string text = "fixture prompt";
            await captures.StoreModelPromptAsync(ToolExecutionOwnerKind.FlowRun, flow.ExecutionScopeRef, flow.Id,
                callId, new(text, text.Length), DateTimeOffset.UnixEpoch, default);
            var context = CurrentContext();
            var actor = new RequestContext(Principal, Tenant, Workspace.Value);
            var reader = new ToolGovernanceAuditReader(runtimeRuns, flowRuns, context, new RuntimeReadScope(Principal), captures);
            var query = new ToolGovernanceAuditQuery
            {
                OwnerKind = ToolExecutionOwnerKind.FlowRun,
                ScopeRef = flow.ExecutionScopeRef,
                RunId = flow.Id
            };

            using (context.PushTenantAdministration(actor))
            {
                var capture = await reader.GetModelPromptAsync(query, callId);
                Assert.IsNotNull(capture);
                Assert.AreEqual(text, capture.Content);
            }
            using (context.Push(actor))
                await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetModelPromptAsync(query, callId));
        });
    }

    private sealed class GraphToolFixture(FlowToolReference tool, ResourceScopeRef scope) : IFlowToolExecutor, IFlowToolSetResolver
    {
        public FlowToolExecutionRequest? Request { get; private set; }

        public Task<FlowToolExecutionResult> ExecuteAsync(FlowToolExecutionRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new FlowToolExecutionResult(request.Arguments, tool.ResourceId, ResourceNamespace.Default,
                Guid.NewGuid(), 1, "provider", ResourceNamespace.Default, "fixture", tool.ResourceId));
        }

        public Task<ResolvedFlowToolRoute> ResolveAsync(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef,
            ResourceNamespace ownerNamespace, ToolRouteFlowStepDefinition step, CancellationToken cancellationToken) =>
            Task.FromResult(new ResolvedFlowToolRoute(tool, step.ToolSet.ResourceId, ownerNamespace, step.ToolSet.Version,
                step.Capability, "fixture", scope, Guid.NewGuid(), 1, "provider", ownerNamespace, scope, Guid.NewGuid(), 1,
                JsonSerializer.SerializeToElement(new { type = "object" }), null, false));
    }

    [TestMethod]
    public async Task RuntimeAuditFiltersAndPaginatesDurableGovernanceEvents()
    {
        await WithStoresAsync(async (runtimeRuns, flowRuns) =>
        {
            await runtimeRuns.CreateAsync(RuntimeRun(), default);
            await runtimeRuns.AppendEventAsync(RuntimeEvent(1, "attempt-1", "lookup", Evaluation("managed:guard", "default/ToolExecutionHook/guard", 3, ToolExecutionHookEvaluationKind.Allowed)), default);
            await runtimeRuns.AppendEventAsync(RuntimeEvent(2, "attempt-2", "lookup", Evaluation("managed:guard", "default/ToolExecutionHook/guard", 4, ToolExecutionHookEvaluationKind.Denied, "blocked")), default);
            await runtimeRuns.AppendEventAsync(RuntimeEvent(3, "attempt-3", "other", Evaluation("local:audit", null, null, ToolExecutionHookEvaluationKind.Allowed)), default);
            var requestContext = CurrentContext();
            using var requestScope = requestContext.Push(new RequestContext(Principal, Tenant, Workspace.Value));
            var reader = new ToolGovernanceAuditReader(runtimeRuns, flowRuns, requestContext, new RuntimeReadScope(Principal));

            var invalid = await Assert.ThrowsExactlyAsync<ToolGovernanceAuditValidationException>(() => reader.ListAsync(new ToolGovernanceAuditQuery
            {
                OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
                ScopeRef = ResourceScopeRef.Workspace(Workspace.Value),
                RunId = "runtime-run",
                ResourceGeneration = 0
            }));
            Assert.AreEqual("invalid_resource_generation", invalid.Code);

            var first = await reader.ListAsync(new ToolGovernanceAuditQuery
            {
                OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
                ScopeRef = ResourceScopeRef.Workspace(Workspace.Value),
                RunId = "runtime-run",
                Limit = 1,
                ToolId = "lookup",
                HookId = "default/ToolExecutionHook/guard"
            });

            Assert.HasCount(1, first.Items);
            Assert.AreEqual("attempt-1", first.Items[0].InvocationId);
            Assert.AreEqual(3L, first.Items[0].Evaluations[0].Hook.ResourceGeneration);
            Assert.AreEqual(1L, first.NextSequence);

            var denied = await reader.ListAsync(new ToolGovernanceAuditQuery
            {
                OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
                ScopeRef = ResourceScopeRef.Workspace(Workspace.Value),
                RunId = "runtime-run",
                AfterSequence = first.NextSequence!.Value,
                ToolCallId = "logical-call",
                InvocationId = "attempt-2",
                ResourceGeneration = 4,
                Decision = ToolExecutionHookEvaluationKind.Denied
            });

            Assert.HasCount(1, denied.Items);
            Assert.AreEqual("attempt-2", denied.Items[0].InvocationId);
            Assert.AreEqual("blocked", denied.Items[0].Evaluations[0].Code);
            Assert.IsNull(denied.NextSequence);
        });
    }

    [TestMethod]
    public async Task FlowAuditUsesTheSameContractAndOmitsArgumentsAndResults()
    {
        await WithStoresAsync(async (runtimeRuns, flowRuns) =>
        {
            await flowRuns.CreateRunAsync(FlowRun(), default);
            await flowRuns.CreateRunAsync(FlowRun() with
            {
                Id = "other-principal-flow-run",
                Scope = new FlowRunScope(Tenant, Workspace, Guid.NewGuid())
            }, default);
            var governance = new[]
            {
                Evaluation("managed:guard", "default/ToolExecutionHook/guard", 7, ToolExecutionHookEvaluationKind.Denied, "blocked")
            };
            await flowRuns.AppendRunEventAsync(new FlowRunEvent(
                Workspace,
                "flow-run",
                0,
                FlowRunEventType.ToolCallGovernanceEvaluated,
                null,
                JsonSerializer.SerializeToElement(new
                {
                    ToolCallId = "logical-call",
                    InvocationId = "attempt-1",
                    ToolId = "lookup",
                    ToolName = "lookup",
                    ProviderId = "provider",
                    AgentId = "agent",
                    CorrelationId = "correlation",
                    Governance = governance,
                    Arguments = new { secret = "must-not-project" },
                    Result = new { secret = "must-not-project" }
                }),
                DateTimeOffset.UnixEpoch), default);
            var requestContext = CurrentContext();
            using var requestScope = requestContext.Push(new RequestContext(Principal, Tenant, Workspace.Value));
            var reader = new ToolGovernanceAuditReader(runtimeRuns, flowRuns, requestContext, new RuntimeReadScope(Principal));

            var page = await reader.ListAsync(new ToolGovernanceAuditQuery
            {
                OwnerKind = ToolExecutionOwnerKind.FlowRun,
                ScopeRef = ResourceScopeRef.Workspace(Workspace.Value),
                RunId = "flow-run",
                HookId = "managed:guard",
                Decision = ToolExecutionHookEvaluationKind.Denied
            });

            var record = page.Items[0];
            Assert.AreEqual(ToolExecutionOwnerKind.FlowRun, record.OwnerKind);
            Assert.AreEqual("attempt-1", record.InvocationId);
            Assert.AreEqual(7L, record.Evaluations[0].Hook.ResourceGeneration);
            var serialized = JsonSerializer.Serialize(record);
            Assert.DoesNotContain("Arguments", serialized, StringComparison.Ordinal);
            Assert.DoesNotContain("Result", serialized, StringComparison.Ordinal);
            await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.ListAsync(new ToolGovernanceAuditQuery
            {
                OwnerKind = ToolExecutionOwnerKind.FlowRun,
                ScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()),
                RunId = "flow-run"
            }));
            await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.ListAsync(new ToolGovernanceAuditQuery
            {
                OwnerKind = ToolExecutionOwnerKind.FlowRun,
                ScopeRef = ResourceScopeRef.Workspace(Workspace.Value),
                RunId = "other-principal-flow-run"
            }));
        });
    }

    [TestMethod]
    public async Task AuditExposesArgumentsOnlyWhenTheDurableFactCapturedThem()
    {
        await WithStoresAsync(async (runtimeRuns, flowRuns) =>
        {
            await runtimeRuns.CreateAsync(RuntimeRun(), default);
            var runEvent = RuntimeEvent(
                1,
                "attempt-1",
                "lookup",
                Evaluation("managed:guard", null, null, ToolExecutionHookEvaluationKind.Allowed)) with
            {
                ToolCall = RuntimeEvent(
                    1,
                    "attempt-1",
                    "lookup",
                    Evaluation("managed:guard", null, null, ToolExecutionHookEvaluationKind.Allowed)).ToolCall! with
                {
                    Arguments = "{\"query\":\"dotnet\"}"
                }
            };
            await runtimeRuns.AppendEventAsync(runEvent, default);
            var requestContext = CurrentContext();
            using var requestScope = requestContext.Push(new RequestContext(Principal, Tenant, Workspace.Value));
            var reader = new ToolGovernanceAuditReader(runtimeRuns, flowRuns, requestContext, new RuntimeReadScope(Principal));

            var page = await reader.ListAsync(new ToolGovernanceAuditQuery
            {
                OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
                ScopeRef = ResourceScopeRef.Workspace(Workspace.Value),
                RunId = "runtime-run"
            });

            Assert.AreEqual("{\"query\":\"dotnet\"}", page.Items[0].Arguments);
        });
    }

    [TestMethod]
    public async Task AuditReadsTheExactInstanceExecutionScopeWithoutAWorkspaceFallback()
    {
        await WithStoresAsync(async (runtimeRuns, flowRuns) =>
        {
            var instanceScope = RuntimeRunScope.Instance(Principal);
            await runtimeRuns.CreateAsync(RuntimeRun() with
            {
                WorkspaceId = default,
                Scope = instanceScope,
                Properties = RuntimeRun().Properties with { Scope = instanceScope }
            }, default);
            await runtimeRuns.AppendEventAsync(RuntimeEvent(
                1,
                "instance-attempt",
                "lookup",
                Evaluation("managed:guard", null, null, ToolExecutionHookEvaluationKind.Allowed)) with
            {
                ScopeRef = ResourceScopeRef.Instance
            }, default);

            var requestContext = CurrentContext();
            using var requestScope = requestContext.Push(new RequestContext(Principal, Tenant, Workspace.Value));
            var page = await new ToolGovernanceAuditReader(runtimeRuns, flowRuns, requestContext, new RuntimeReadScope(Principal)).ListAsync(new ToolGovernanceAuditQuery
            {
                OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
                ScopeRef = ResourceScopeRef.Instance,
                RunId = "runtime-run"
            });

            Assert.HasCount(1, page.Items);
            Assert.AreEqual("instance-attempt", page.Items[0].InvocationId);
        });
    }

    [TestMethod]
    public async Task InstanceAdministratorCanReadPromptThroughEitherOperationalScopeAddress()
    {
        await WithStoresAsync(async (runtimeRuns, flowRuns, states) =>
        {
            var run = RuntimeRun() with
            {
                Scope = RuntimeRunScope.Workspace(Tenant, Workspace, Principal) with { LogicalScopeRef = ResourceScopeRef.Instance }
            };
            await runtimeRuns.CreateAsync(run, default);
            var captures = new ToolResponseCaptures(states, flowRuns);
            var callId = Guid.NewGuid();
            var capture = new ToolResponseCapture("retained prompt", 15);
            await captures.StoreModelPromptAsync(ToolExecutionOwnerKind.RuntimeRun, run.ExecutionScopeRef, run.Id, callId,
                capture, DateTimeOffset.UnixEpoch, default);
            var administrator = Guid.NewGuid();
            var current = new RequestContext(administrator, Tenant, Workspace.Value);
            var requestContext = CurrentContext();
            var reader = new ToolGovernanceAuditReader(runtimeRuns, flowRuns, requestContext, new RuntimeReadScope(administrator), captures);
            var query = new ToolGovernanceAuditQuery
            {
                OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
                ScopeRef = run.ExecutionScopeRef,
                RunId = run.Id
            };
            using (requestContext.PushInstance(current))
            {
                Assert.AreEqual(capture, await reader.GetModelPromptAsync(query, callId));
                Assert.AreEqual(capture, await reader.GetModelPromptAsync(query with { ScopeRef = ResourceScopeRef.Instance }, callId));
            }
            using (requestContext.Push(current))
                await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetModelPromptAsync(query, callId));
        });
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task RetainsOnlyEligiblePartsOfOnePhysicalModelAttempt(bool streaming, bool interrupted)
    {
        await WithStoresAsync(async (runtimeRuns, flowRuns, states) =>
        {
            var runtime = await runtimeRuns.CreateAsync(RuntimeRun(), default);
            var flow = await flowRuns.CreateRunAsync(FlowRun(), default);
            var runId = streaming ? flow.Value.Id : runtime.Value.Id;
            var context = CurrentContext();
            var captures = new ToolResponseCaptures(states, flowRuns);
            using var model = new ToolInputModel();
            using var gateway = new RuntimeWorkerOperationGateway(model, null!, null!, states, flowRuns, null!, null!, null!, null!,
                TimeProvider.System, context, NullLogger<RuntimeWorkerOperationGateway>.Instance,
                runtimeRuns: runtimeRuns, captures: captures, captureOptions: new());
            var agent = new RuntimeExecutionAgentMaterial("agent-material", "agent", Guid.NewGuid(), "agent", 1, "revision",
                "hash", "handler", "Agent", "Agent", "Instructions", "default-reasoning", ResourceNamespace.Default, []);
            var options = new RuntimeExecutionOptions
            {
                PersistToolResponses = true,
                PersistModelPrompt = true,
                PersistModelInputBeforeReplacement = true
            };
            static RuntimeModelInput Example(string link, string text) => new([
                new(RuntimeMessageRole.User, [new RuntimeGovernedModelText(text)]),
                new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult("tool-1",
                    JsonSerializer.SerializeToElement(new { links = new[] { link, link } }))])
            ], ["excluded-context"]);
            var before = Example("https://example.test/a", "safe-text");
            var after = Example("[[d:17/url]]", "safe-text");
            var sent = Example("[[d:17/url]]", "later-processor");
            var observation = new RuntimeModelInputObservation(options, 4096);
            observation.Begin(before, true, "revision-1");
            observation.Record(1, 0, "/links/0", "builtin.url", "[[d:17/url]]");
            observation.Record(1, 0, "/links/1", "builtin.url", "[[d:17/url]]");
            observation.End(after);
            var request = new RuntimeGovernedModelRequest(agent, sent.Messages, [], options, Tenant, Workspace, Principal)
            {
                RunId = runId,
                StepName = streaming ? "agent" : null,
                TurnAttemptId = Guid.NewGuid(),
                PreparedContext = sent.PreparedContext,
                AllowToolInputCapture = true,
                ReplacementObservation = observation.Snapshot
            };
            Assert.DoesNotContain("example.test", JsonSerializer.Serialize(request));
            if (streaming)
            {
                await foreach (var _ in gateway.StreamModelAsync(request, default))
                {
                    if (interrupted) break;
                }
            }
            else await gateway.InvokeModelAsync(request, default);

            var entry = streaming
                ? (await flowRuns.ListRunEventsExactAsync(flow.Value.ExecutionScopeRef, runId, 0, default))
                    .Single(item => item.Type == FlowRunEventType.ModelCallCompleted).Payload!.Value
                : JsonSerializer.SerializeToElement((await runtimeRuns.ListEventsExactAsync(runtime.Value.ExecutionScopeRef, runId, 0, default))
                    .Single(item => item.Kind == RuntimeRunEventKind.ModelCallCompleted).ModelCall);
            var call = entry.Deserialize<RuntimeModelCall>(JsonSerializerOptions.Web)!;
            Assert.AreEqual(interrupted ? 0 : 2, call.RetainedReplacementCount);
            Assert.DoesNotContain("example.test", entry.GetRawText());
            Assert.DoesNotContain("later-processor", entry.GetRawText());
            var query = new ToolGovernanceAuditQuery
            {
                OwnerKind = streaming ? ToolExecutionOwnerKind.FlowRun : ToolExecutionOwnerKind.RuntimeRun,
                RunId = runId,
                ScopeRef = ResourceScopeRef.Workspace(Workspace.Value)
            };
            var other = Guid.NewGuid();
            var reader = new ToolGovernanceAuditReader(runtimeRuns, flowRuns, context, new RuntimeReadScope(Principal, other), captures);
            using (context.Push(new RequestContext(other, Tenant, Workspace.Value)))
            {
                if (streaming)
                    await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetModelComparisonAsync(query, call.Id));
                else
                {
                    var promptOnly = await reader.GetModelComparisonAsync(query, call.Id);
                    Assert.IsNotNull(promptOnly);
                    Assert.IsNull(promptOnly.Parts.Single().ToolCallId);
                    Assert.DoesNotContain("example.test", JsonSerializer.Serialize(promptOnly));
                }
            }
            using var caller = context.Push(new RequestContext(Principal, Tenant, Workspace.Value));
            var comparison = await reader.GetModelComparisonAsync(query, call.Id);
            Assert.IsNotNull(comparison);
            Assert.AreEqual(request.TurnAttemptId, comparison.TurnAttemptId);
            Assert.AreEqual(interrupted, comparison.Interrupted);
            Assert.IsTrue(comparison.Partial);
            Assert.DoesNotContain("excluded-context", JsonSerializer.Serialize(comparison));
            Assert.AreEqual("safe-text", comparison.Parts[0].Before);
            Assert.AreEqual(model.ReceivedText, comparison.Parts[0].Sent);
            Assert.IsTrue(comparison.Parts[0].ChangedAfterReplacement);
            if (interrupted) Assert.HasCount(1, comparison.Parts);
            else
            {
                var tools = comparison.Parts[1];
                Assert.AreEqual("tool-1", tools.ToolCallId);
                Assert.Contains("example.test", tools.Before);
                Assert.AreEqual(model.ReceivedToolResult.GetRawText(), tools.Sent);
                CollectionAssert.AreEqual(new[] { "/links/0", "/links/1" }, tools.Changes.Select(item => item.Path).ToArray());
            }
            Assert.IsNull(await reader.GetModelComparisonAsync(query, Guid.NewGuid()));
            if (streaming) await flowRuns.DeleteRunExactAsync(query.ScopeRef, runId, flow.ETag, default);
            else await runtimeRuns.DeleteExactAsync(query.ScopeRef, runId, runtime.ETag, default);
            await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetModelComparisonAsync(query, call.Id));
        });
    }

    [TestMethod]
    [DataRow(ToolExecutionOwnerKind.RuntimeRun)]
    [DataRow(ToolExecutionOwnerKind.FlowRun)]
    public async Task CaptureIsReadByExactRunAndInvocationAndDeletedWithTheRun(ToolExecutionOwnerKind owner)
    {
        await WithStoresAsync(async (runtimeRuns, flowRuns, states) =>
        {
            var runtime = await runtimeRuns.CreateAsync(RuntimeRun(), default);
            var flow = await flowRuns.CreateRunAsync(FlowRun(), default);
            var isFlow = owner == ToolExecutionOwnerKind.FlowRun;
            var runId = isFlow ? flow.Value.Id : runtime.Value.Id;
            var requestContext = CurrentContext();
            var scope = ResourceScopeRef.Workspace(Workspace.Value);
            var capture = new ToolResponseCapture("{\"message\":\"retained\"}", 50);
            var captures = new ToolResponseCaptures(states, flowRuns);
            var tool = new ToolExecutionContext
            {
                OwnerKind = owner,
                RunId = runId,
                ScopeRef = scope,
                ToolId = "lookup",
                ToolName = "lookup",
                ToolCallId = "logical-call",
                InvocationId = "attempt-1"
            };
            await captures.PublishAsync(new ToolExecutionCompleted(tool, DateTimeOffset.UnixEpoch, TimeSpan.Zero)
            { Response = capture }, default);
            var modelResult = JsonSerializer.Deserialize<JsonElement>("""{"corpus":{"reference":"fixture:corpus"}}""");
            using var model = new ToolInputModel();
            var gateway = new RuntimeWorkerOperationGateway(model, null!, null!, states, flowRuns, null!, null!, null!, null!,
                TimeProvider.System, requestContext, NullLogger<RuntimeWorkerOperationGateway>.Instance,
                runtimeRuns: runtimeRuns, captures: captures, captureOptions: new());
            var agent = new RuntimeExecutionAgentMaterial("agent-material", "agent", Guid.NewGuid(), "agent", 1, "revision",
                "hash", "handler", "Agent", "Agent", "Instructions", "default-reasoning", ResourceNamespace.Default, []);
            var request = new RuntimeGovernedModelRequest(agent,
                [new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("private-prompt")]),
                 new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult(tool.ToolCallId, modelResult)])],
                [], new RuntimeExecutionOptions { PersistToolResponses = true, PersistModelPrompt = true }, Tenant, Workspace, Principal)
            { RunId = runId, StepName = isFlow ? "agent" : null, AllowToolInputCapture = true };
            await gateway.InvokeModelAsync(request, default);
            await gateway.InvokeModelAsync(request with { AllowToolInputCapture = false }, default);
            await gateway.InvokeModelAsync(request with { Options = new() }, default);
            Assert.IsTrue(JsonElement.DeepEquals(modelResult, model.ReceivedToolResult));

            Guid modelCallId;
            Guid[] uncaptured;
            if (isFlow)
            {
                var history = await flowRuns.ListRunEventsExactAsync(scope, runId, 0, default);
                var modelCalls = history.Select(FlowModelCall.Read).OfType<FlowModelCall>().ToArray();
                Assert.HasCount(3, modelCalls);
                modelCallId = modelCalls.Single(call => call.HasPrompt && call.HasToolInput).Id;
                uncaptured = modelCalls.Where(call => call.Id != modelCallId).Select(call => call.Id).ToArray();
            }
            else
            {
                var history = await runtimeRuns.ListEventsExactAsync(scope, runId, 0, default);
                var modelCalls = history.Select(item => item.ModelCall).OfType<RuntimeModelCall>().ToArray();
                Assert.HasCount(3, modelCalls);
                modelCallId = modelCalls.Single(call => call.HasPrompt && call.HasToolInput).Id;
                uncaptured = modelCalls.Where(call => call.Id != modelCallId).Select(call => call.Id).ToArray();
            }
            var administrator = Guid.NewGuid();
            var reader = new ToolGovernanceAuditReader(runtimeRuns, flowRuns, requestContext,
                new RuntimeReadScope(Principal, administrator), captures);
            var query = new ToolGovernanceAuditQuery
            {
                OwnerKind = owner,
                ScopeRef = scope,
                RunId = runId,
                ToolCallId = tool.ToolCallId,
                InvocationId = tool.InvocationId
            };

            using (requestContext.Push(new RequestContext(administrator, Tenant, Workspace.Value)))
            {
                await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetResponseAsync(query));
                await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetModelInputAsync(query, modelCallId));
                if (isFlow)
                    await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetModelPromptAsync(query, modelCallId));
                else
                    Assert.Contains("private-prompt", (await reader.GetModelPromptAsync(query, modelCallId))!.Content);
            }
            using (requestContext.Push(new RequestContext(Guid.NewGuid(), Tenant, Workspace.Value)))
                await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetModelPromptAsync(query, modelCallId));
            using (requestContext.Push(new RequestContext(administrator, Tenant, Guid.NewGuid())))
                await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetModelPromptAsync(query, modelCallId));
            using (requestContext.PushInstance(new RequestContext(administrator, Tenant, Workspace.Value)))
                await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetModelPromptAsync(
                    query with { ScopeRef = ResourceScopeRef.Instance }, modelCallId));
            using var requestScope = requestContext.Push(new RequestContext(Principal, Tenant, Workspace.Value));
            Assert.AreEqual(capture, await reader.GetResponseAsync(query));
            var modelInput = await reader.GetModelInputAsync(query, modelCallId);
            Assert.IsNotNull(modelInput);
            Assert.DoesNotContain("private-prompt", modelInput.Content);
            using var recorded = JsonDocument.Parse(modelInput.Content);
            Assert.AreEqual(tool.ToolCallId, recorded.RootElement[0].GetProperty("callId").GetString());
            Assert.IsTrue(JsonElement.DeepEquals(model.ReceivedToolResult, recorded.RootElement[0].GetProperty("result")));
            var prompt = await reader.GetModelPromptAsync(query, modelCallId);
            Assert.IsNotNull(prompt);
            using var promptJson = JsonDocument.Parse(prompt.Content);
            Assert.StartsWith("Instructions\n\nRuntime reference time (UTC): ", promptJson.RootElement.GetProperty("instructions").GetString());
            Assert.AreEqual("private-prompt", promptJson.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetString());
            Assert.DoesNotContain("fixture:corpus", prompt.Content);
            foreach (var id in uncaptured) Assert.IsNull(await reader.GetModelPromptAsync(query, id));
            Assert.IsNull(await reader.GetModelInputAsync(query, Guid.NewGuid()));
            Assert.IsNull(await reader.GetResponseAsync(query with { InvocationId = "attempt-2" }));

            if (isFlow) await flowRuns.DeleteRunExactAsync(scope, runId, flow.ETag, default);
            else await runtimeRuns.DeleteExactAsync(scope, runId, runtime.ETag, default);
            await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetResponseAsync(query));
            await Assert.ThrowsExactlyAsync<ToolGovernanceAuditRunNotFoundException>(() => reader.GetModelPromptAsync(query, modelCallId));
        });
    }

    private sealed class RuntimeReadScope(params Guid[] readers) : IRuntimeRunExecutionScope
    {
        public ValueTask ValidateReadAsync(RuntimeRunScope scope, CancellationToken cancellationToken) =>
            readers.Contains(scope.PrincipalId) ? ValueTask.CompletedTask
                : ValueTask.FromException(new RuntimeRunValidationException("runtime_run_authorization_denied", "Run read denied."));

        public ValueTask ValidateAsync(RuntimeRunScope scope, CancellationToken cancellationToken) => throw new NotSupportedException();

        public IDisposable Enter(RuntimeRunScope scope) => throw new NotSupportedException();
    }

    private sealed class ToolInputModel : IChatClientResolver, IChatClient
    {
        public JsonElement ReceivedToolResult { get; private set; }
        public string? ReceivedText { get; private set; }

        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var observed = messages.ToArray();
            ReceivedText = observed.Last(message => message.Role == ChatRole.User).Text;
            var result = observed.Single(message => message.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().Single();
            ReceivedToolResult = JsonSerializer.SerializeToElement(result.Result);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await GetResponseAsync(messages, options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static CurrentRequestContext CurrentContext() => new();

    private static Task WithStoresAsync(Func<IRuntimeRunStore, IFlowRepository, Task> test) =>
        WithStoresAsync((runtime, flows, _) => test(runtime, flows));

    private static async Task WithStoresAsync(Func<IRuntimeRunStore, IFlowRepository, IRuntimeExecutionStateStore, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agentstration-governance-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(TimeProvider.System);
            services.AddSqliteRuntimeRuns($"Data Source={Path.Combine(directory, "runtime.db")}");
            services.AddSqliteFlowStorage($"Data Source={Path.Combine(directory, "flow.db")}");
            await using var provider = services.BuildServiceProvider();
            var runtimeRuns = provider.GetRequiredService<IRuntimeRunStore>();
            var flowRuns = provider.GetRequiredService<IFlowRepository>();
            await runtimeRuns.InitializeAsync(default);
            await flowRuns.InitializeAsync(default);
            await test(runtimeRuns, flowRuns, provider.GetRequiredService<IRuntimeExecutionStateStore>());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static RuntimeRunEvent RuntimeEvent(
        long sequence,
        string invocationId,
        string toolId,
        ToolExecutionHookEvaluation evaluation) => new()
        {
            ScopeRef = ResourceScopeRef.Workspace(Workspace.Value),
            EventId = Guid.NewGuid(),
            RunId = "runtime-run",
            Kind = RuntimeRunEventKind.ToolCallGovernanceEvaluated,
            Sequence = sequence,
            Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(sequence),
            ToolCall = new RuntimeToolCall
            {
                Id = "logical-call",
                InvocationId = invocationId,
                ToolId = toolId,
                Name = toolId,
                State = RuntimeRunState.Running,
                Attempt = (int)sequence,
                StartedAt = DateTimeOffset.UnixEpoch,
                ProviderId = "provider",
                Governance = [evaluation]
            }
        };

    private static ToolExecutionHookEvaluation Evaluation(
        string id,
        string? resourceId,
        long? generation,
        ToolExecutionHookEvaluationKind decision,
        string? code = null) => new(
            new ToolExecutionHookIdentity(
                id,
                10,
                resourceId is null ? ToolExecutionHookSource.Local : ToolExecutionHookSource.Managed,
                resourceId,
                generation),
            decision,
            code);

    private static RuntimeRun RuntimeRun() => new()
    {
        WorkspaceId = Workspace,
        Scope = RuntimeRunScope.Workspace(Tenant, Workspace, Principal),
        Id = "runtime-run",
        Name = "runtime-run",
        Properties = new RuntimeRunProperties
        {
            Agent = new RuntimeAgentReference("agent", 1),
            Input = new RuntimeRunInput { Messages = [new RuntimeRunMessage(RuntimeMessageRole.User, "test")] },
            Execution = new RuntimeExecutionOptions()
        },
        Status = new RuntimeRunStatus { State = RuntimeRunState.Running, CreatedAt = DateTimeOffset.UnixEpoch }
    };

    private static FlowRun FlowRun()
    {
        var version = new FlowVersion(
            ResourceScopeRef.Workspace(Workspace.Value),
            new FlowId("flow"),
            "1.0.0",
            null,
            new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent")),
            new Dictionary<string, string>(),
            DateTimeOffset.UnixEpoch);
        return new FlowRun
        {
            WorkspaceId = Workspace,
            Id = "flow-run",
            FlowId = version.FlowId,
            FlowVersion = version.Version,
            Trigger = FlowRunTrigger.Manual,
            Scope = new FlowRunScope(Tenant, Workspace, Principal),
            Input = JsonSerializer.SerializeToElement(new { prompt = "test" }),
            CreatedAt = DateTimeOffset.UnixEpoch,
            DefinitionSnapshot = version
        };
    }
}
