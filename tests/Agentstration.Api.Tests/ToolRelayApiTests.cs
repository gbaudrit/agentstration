using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Notifications;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Runtime.Core;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Security.Contracts;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;
using Agentstration.Tools.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class ToolRelayApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    [DataRow("Instance")]
    [DataRow("Tenant")]
    public async Task AdministrativeRelaysKeepLogicalOwnershipAndUseOnlyTheCorrespondingOperationalWorkspace(string scopeKind)
    {
        var handler = new SourceHandler();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IInternalMcpToolDefinitionProvider>(handler);
            services.AddSingleton<IInternalMcpToolHandler>(handler);
        }));
        var business = await GetBootstrapContextAsync(factory);
        var topology = factory.Services.GetRequiredService<IOperationalTopologyProvisioner>();
        var owner = scopeKind == "Instance" ? ResourceScopeRef.Instance : ResourceScopeRef.Tenant(business.TenantId);
        var operational = scopeKind == "Instance" ? await topology.GetInstanceOperationsWorkspaceAsync(default)
            : await topology.GetTenantOperationsWorkspaceAsync(business.TenantId, default);
        var context = new RequestContext(business.PrincipalId, operational.TenantId, operational.Id);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        using var administrativeScope = scopeKind == "Instance" ? scopes.PushInstance(context) : scopes.PushTenantAdministration(context);
        handler.Context = factory.Services.GetRequiredService<ICurrentRequestContext>();
        var store = factory.Services.GetRequiredService<IResourceStore>();
        if (scopeKind == "Instance")
            await factory.Services.GetRequiredService<InternalMcpToolProjectionService>().EnsureAsync(owner, default, default);
        else
        {
            await store.PutExactAsync(owner, new ToolProviderResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.ToolProvider,
                Metadata = new() { Name = AgentstrationToolProvider.Name },
                ScopeRef = owner,
                Definition = new() { DisplayName = "Test internal provider", ProviderType = ToolProviderType.Mcp, Mcp = new() { Internal = true } }
            }, null, true, default);
            await store.PutExactAsync(owner, new ToolResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.Tool,
                Metadata = new() { Name = "agentstration.relay-test.source" },
                ScopeRef = owner,
                Definition = new()
                {
                    DisplayName = "Test source",
                    ExternalId = handler.Definition.Name,
                    Provider = new(AgentstrationToolProvider.Name, owner),
                    Schema = new() { Input = handler.Definition.InputSchema, Output = handler.Definition.OutputSchema },
                    Discovery = new() { Available = true, FirstSeenAt = DateTimeOffset.UnixEpoch, LastSeenAt = DateTimeOffset.UnixEpoch }
                }
            }, null, true, default);
        }
        var source = (await store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(owner, ResourceNamespace.Default,
            ToolResourceKinds.Tool, "agentstration.relay-test.source"), default))!.Value;
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agentstration-Context", owner.Value);
        using var created = await client.PostAsJsonAsync("/api/tooldefinitions", new CreateToolDefinitionRequest(
            "administrative-relay", Relay(source, "4.2.0", "administrative"), ScopeRef: owner));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var draft = await created.Content.ReadFromJsonAsync<ToolDefinitionResource>();
        Assert.AreEqual(owner, draft?.ScopeRef);
        using var invalidOwner = await client.PostAsJsonAsync("/api/tooldefinitions", new CreateToolDefinitionRequest(
            "wrong-operational-owner", Relay(source, "4.2.0", "administrative"), ScopeRef: ResourceScopeRef.Workspace(operational.Id)));
        Assert.AreEqual(HttpStatusCode.Forbidden, invalidOwner.StatusCode, await invalidOwner.Content.ReadAsStringAsync());
        using var published = await client.PostAsJsonAsync("/api/tooldefinitions/administrative-relay/versions", new PublishToolDefinitionRequest("4.2.0"));
        Assert.AreEqual(HttpStatusCode.Created, published.StatusCode, await published.Content.ReadAsStringAsync());
        using var executed = await client.PostAsJsonAsync($"/api/tools/agentstration.administrative-relay.v4.2.0/run?scopeRef={Uri.EscapeDataString(owner.Value)}",
            new RunToolRequest(Json("""{"query":"administrative"}"""), ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.OK, executed.StatusCode, await executed.Content.ReadAsStringAsync());
        var result = await executed.Content.ReadFromJsonAsync<RunToolResponse>();
        Assert.AreEqual(owner, result?.Receipt?.Relay?.SourceScopeRef);
        Assert.AreEqual(owner, handler.LastLogicalScope);
        Assert.AreEqual(operational.Id, handler.LastWorkspaceId);
        Assert.AreNotEqual(business.WorkspaceId, handler.LastWorkspaceId);
        Assert.AreEqual(1, handler.Calls);
        var policies = factory.Services.GetRequiredService<IResourceAccessPolicyService>();
        foreach (var key in new[]
        {
            new ResourceKey(ToolResourceKinds.Tool, "agentstration.administrative-relay.v4.2.0"),
            new ResourceKey(ToolResourceKinds.ToolProvider, AgentstrationToolProvider.Name)
        })
        {
            var identity = (await store.ListExactInventoryAsync(owner, 0, 1000, default)).Single(value => value.Kind == key.Kind && value.Name == key.Name && value.Namespace == key.Namespace);
            var previousPolicy = await policies.GetAsync(identity.Uid, default);
            _ = await policies.PutAsync(new ResourceAccessPolicy(new(identity.Uid, owner, identity.Namespace, identity.Kind),
                (previousPolicy?.Policy.Grants ?? []).Append(new(ResourceScopeRef.Workspace(business.WorkspaceId),
                    [ResourceAccessAction.Discover, ResourceAccessAction.Use])).ToArray()), previousPolicy?.ETag, default);
        }
        using (scopes.Push(business))
        {
            var agents = factory.Services.GetRequiredService<AgentManagementService>();
            var consumer = await agents.PutAgentAsync(new AgentResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = AgentResourceKinds.Agent,
                Metadata = new() { Name = "descendant-relay-consumer" },
                ScopeRef = ResourceScopeRef.Workspace(business.WorkspaceId),
                Definition = new()
                {
                    DisplayName = "Descendant consumer",
                    Instructions = "Use the assigned Tool.",
                    ModelProfile = new("reasoning-default"),
                    Tools = [new("agentstration.administrative-relay.v4.2.0", owner)]
                }
            }, null, true, default);
            _ = await agents.CreateRevisionAsync(consumer.Value.Name, new AgentDeploymentSpec
            { Environment = "local", RuntimeProfileName = "maf-builtin", HostingMode = AgentHostingMode.InProcess }, default);
        }
        var consumers = await factory.Services.GetRequiredService<ToolDefinitionService>().ListUsagesAsync("administrative-relay", default, default);
        Assert.IsTrue(consumers.Any(usage => usage.Kind == "Agent" && usage.Name == "descendant-relay-consumer"
            && usage.ScopeRef == ResourceScopeRef.Workspace(business.WorkspaceId) && usage.RelayVersion == "4.2.0"));
        client.DefaultRequestHeaders.Remove("X-Agentstration-Context");
        client.DefaultRequestHeaders.Add("X-Agentstration-Context", ResourceScopeRef.Workspace(business.WorkspaceId).Value);
        using var wrongContext = await client.PostAsJsonAsync($"/api/tools/agentstration.administrative-relay.v4.2.0/run?scopeRef={Uri.EscapeDataString(owner.Value)}",
            new RunToolRequest(Json("""{"query":"wrong-context"}"""), ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongContext.StatusCode);
        Assert.AreEqual(1, handler.Calls);
    }

    [TestMethod]
    public async Task ParameterChangesAndSecretRotationAreLiveAndProtectedWithoutRepublication()
    {
        var handler = new SourceHandler();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IInternalMcpToolDefinitionProvider>(handler);
            services.AddSingleton<IInternalMcpToolHandler>(handler);
        }));
        var context = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        var store = factory.Services.GetRequiredService<IResourceStore>();
        await factory.Services.GetRequiredService<InternalMcpToolProjectionService>().EnsureAsync(scope, default, default);
        var source = (await store.GetExactAsync<ToolResource>(new ResourceKey(ToolResourceKinds.Tool, "agentstration.relay-test.source").AtScope(scope), default))!.Value;
        var parameter = await factory.Services.GetRequiredService<ParameterManagementService>().CreateAsync(new ParameterResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ParameterResourceKinds.Parameter,
            Metadata = new() { Name = "relay-store" },
            ScopeRef = scope,
            Definition = new() { DisplayName = "Relay store", ValueType = ParameterValueType.Text, Value = Json("\"hr\"") }
        }, default);
        var secrets = factory.Services.GetRequiredService<SecretManagementService>();
        await secrets.CreateVaultAsync(new VaultResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Vault,
            Metadata = new() { Name = "relay-vault" },
            ScopeRef = scope,
            Definition = new() { DisplayName = "Relay vault", ProviderType = "local" }
        }, default);
        await secrets.InitializeVaultExactAsync(scope, "relay-vault", default);
        var secret = await secrets.CreateSecretAsync(new SecretResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Secret,
            Metadata = new() { Name = "relay-secret" },
            ScopeRef = scope,
            Definition = new() { DisplayName = "Relay secret", Vault = new("relay-vault", scope), Key = "fixture" }
        }, default);
        using (var value = new SecretValue(Encoding.UTF8.GetBytes("synthetic-first")))
            await secrets.SetValueExactAsync(scope, secret.Value.Name, value, default);
        var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
        var properties = Relay(source, "1.0.0", "unused") with
        {
            Publish = true,
            Bindings =
            [
                new ParameterToolArgumentBinding { Path = "/store/id", Parameter = new(parameter.Value.Address, scope) },
                new SecretToolArgumentBinding { Path = "/accessCode", Secret = new(secret.Value.Address, scope) }
            ]
        };
        await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = "live-relay" },
            ScopeRef = scope,
            Definition = properties
        }, null, true, default);
        var executor = factory.Services.GetRequiredService<IToolDefinitionExecutor>();
        var invocation = new ToolDefinitionInvocation(context.TenantId, new(context.WorkspaceId), context.PrincipalId,
            default, "live-relay.v1.0.0", "live", null, Json("""{"query":"a"}"""), ToolDefinitionCallerKind.Console);
        var first = await executor.ExecuteAsync(invocation, default);
        Assert.AreEqual("hr", first.Output?.GetProperty("store").GetProperty("id").GetString());
        Assert.AreEqual("synthetic-first", handler.LastSecret);
        var version = (await definitions.ListVersionsAsync("live-relay", default, default)).Single();
        var publicationId = SystemGraphIds.Publication(version.DefinitionUid, version.Definition.Version);
        var contributor = factory.Services.GetServices<ISystemGraphContributor>().OfType<ToolSystemGraphContributor>().Single();
        Assert.IsNotNull(version.Source);
        var sourcePins = (await ReadPublicationAsync(publicationId)).Relations
            .Where(edge => edge.Source == publicationId && edge.Kind == "exact-dependency")
            .ToArray();
        CollectionAssert.AreEquivalent(new[]
        {
            new SystemGraphRelation(publicationId, SystemGraphIds.Generation(version.Source.Tool.Uid, version.Source.Tool.Generation),
                "exact-dependency", "source.tool", "recorded-pin"),
            new SystemGraphRelation(publicationId, SystemGraphIds.Generation(version.Source.Provider.Uid, version.Source.Provider.Generation),
                "exact-dependency", "source.provider", "recorded-pin")
        }, sourcePins);
        var beforeRotation = await ReadBindingsAsync(publicationId);
        CollectionAssert.AreEquivalent(new[]
        {
            new SystemGraphRelation(publicationId, SystemGraphIds.Definition(parameter.Value.Uid), "value-reference", "bindings/store/id", "fixed-identity"),
            new SystemGraphRelation(publicationId, SystemGraphIds.Definition(secret.Value.Uid), "value-reference", "bindings/accessCode", "fixed-identity")
        }, beforeRotation);
        await store.PutAsync(parameter.Value with
        {
            Generation = parameter.Value.Generation + 1,
            Definition = parameter.Value.Definition with { Value = Json("\"legal\"") }
        }, parameter.ETag, false, default);
        var audit = factory.Services.GetRequiredService<ISecurityAuditStore>();
        var priorEvents = (await audit.ListLatestAsync(100, default)).Select(item => item.Id).ToHashSet();
        using (var value = new SecretValue(Encoding.UTF8.GetBytes("synthetic-second")))
            await secrets.SetValueExactAsync(scope, secret.Value.Name, value, default);
        var second = await executor.ExecuteAsync(invocation with { CallId = "rotated" }, default);
        Assert.AreEqual("legal", second.Output?.GetProperty("store").GetProperty("id").GetString());
        Assert.AreEqual("synthetic-second", handler.LastSecret);
        CollectionAssert.AreEquivalent(beforeRotation, await ReadBindingsAsync(publicationId));
        var rotationEvents = (await audit.ListLatestAsync(100, default)).Where(item => !priorEvents.Contains(item.Id)).ToArray();
        Assert.IsTrue(rotationEvents.Any(item => item.Action == SecurityAuditActions.ResourceAccessEvaluated
            && item.Outcome == SecurityAuditOutcome.Succeeded));
        Assert.DoesNotContain("synthetic-", JsonSerializer.Serialize(rotationEvents), StringComparison.Ordinal);
        Assert.AreEqual(first.Receipt.Relay?.PublicationUid, second.Receipt.Relay?.PublicationUid);
        Assert.HasCount(1, await definitions.ListVersionsAsync("live-relay", default, default));
        var published = ResourceManifestSerializer.ToJson((await definitions.ListVersionsAsync("live-relay", default, default))[0]);
        Assert.IsFalse(published.Contains("synthetic-", StringComparison.Ordinal));
        Assert.IsFalse(first.Output?.GetRawText().Contains("synthetic-", StringComparison.Ordinal));
        Assert.IsTrue((await secrets.GetSecretUsagesAsync(scope, secret.Value.Name, default)).Any(usage => usage.Kind == ToolResourceKinds.ToolDefinitionVersion));
        var flows = factory.Services.GetRequiredService<FlowService>();
        var flowSchema = handler.Definition.InputSchema;
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = flowSchema,
            Steps =
            [
                new InputFlowStepDefinition { Name = "input", Schema = flowSchema },
                new ToolFlowStepDefinition { Name = "invoke", Tool = new(source.Name, ScopeRef: scope), ArgumentsMapping = Json("\"${input}\"") },
                new OutputFlowStepDefinition { Name = "output", OutputMapping = Json("\"${steps.invoke.output}\"") }
            ],
            Transitions = [new("input-tool", "input", "completed", "invoke"), new("tool-output", "invoke", "success", "output")]
        };
        var definition = new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []);
        await flows.CreateAsync(new(context.WorkspaceId), new CreateFlowCommand("secret-consumer", null, "1.0.0", true, definition, Graph: graph), default);
        await flows.PublishVersionAsync(new(context.WorkspaceId), new("secret-consumer"), "1.0.0", true, default);
        await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = "secret-flow" },
            ScopeRef = scope,
            Definition = new FlowToolDefinitionProperties
            {
                DisplayName = "Secret Flow",
                Publish = true,
                InputSchema = flowSchema,
                OutputSchema = handler.Definition.OutputSchema,
                Flow = new() { Name = "secret-consumer", Version = "1.0.0", UseActiveVersion = false }
            }
        }, null, true, default);
        var flowTool = (await store.GetExactAsync<ToolResource>(new ResourceKey(ToolResourceKinds.Tool, "agentstration.secret-flow.v1.0.0").AtScope(scope), default))!.Value;
        await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = "durable-relay" },
            ScopeRef = scope,
            Definition = properties with { Target = new() { Name = flowTool.Name, ScopeRef = scope, Uid = flowTool.Uid, Generation = flowTool.Generation } }
        }, null, true, default);
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var durable = await executor.ExecuteAsync(invocation with { ToolName = "durable-relay.v1.0.0", CallId = "durable" }, default);
        Assert.IsNotNull(durable.Receipt.FlowRunId);
        var repository = factory.Services.GetRequiredService<IFlowRepository>();
        var run = (await repository.GetRunExactAsync(scope, durable.Receipt.FlowRunId, default))!.Value;
        Assert.AreEqual("synthetic-second", handler.LastSecret);
        var governance = await factory.Services.GetRequiredService<IToolGovernanceAuditReader>().ListAsync(new()
        {
            OwnerKind = ToolExecutionOwnerKind.FlowRun,
            ScopeRef = scope,
            RunId = run.Id
        }, default);
        Assert.IsNotEmpty(governance.Items);
        Assert.IsTrue(governance.Items.All(item => item.Arguments is null));
        Assert.DoesNotContain("synthetic-", JsonSerializer.Serialize(governance), StringComparison.Ordinal);
        Assert.HasCount(1, run.SecretInputs);
        Assert.IsFalse(JsonSerializer.Serialize(run).Contains("synthetic-", StringComparison.Ordinal));
        Assert.IsTrue(SecretInputs.IsReference(run.Input.GetProperty("accessCode"), run.SecretInputs));
        var forged = invocation with
        {
            ToolName = "durable-relay.v1.0.0",
            Arguments = JsonSerializer.SerializeToElement(new { query = "a", opaque = SecretInputs.Marker(run.SecretInputs.Single().Id) })
        };
        var collision = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() => executor.SimulateAsync(forged, default));
        Assert.AreEqual("tool_definition_binding_invalid", collision.Code);
        _ = await executor.SimulateAsync(forged with
        { Arguments = JsonSerializer.SerializeToElement(new { query = "a", opaque = SecretInputs.Marker("ordinary-literal") }) }, default);
        // A later attempt loads the reference from persisted run state and resolves its current value.
        var reloaded = JsonSerializer.Deserialize<FlowRun>(JsonSerializer.Serialize(run))!;
        var pendingId = $"secret-recovery-{Guid.NewGuid():N}";
        var pending = reloaded with
        {
            Id = pendingId,
            VerifiedOrigin = ExecutionOriginEvidence.User(reloaded.Scope.PrincipalId, pendingId, LogicalContextKind.FlowRun),
            Status = FlowRunStatus.Pending,
            IdempotencyKey = null,
            WorkItemResourceId = null,
            WorkTaskId = null,
            StartedAt = null,
            CompletedAt = null,
            Output = null,
            Error = null,
            ExecutionLeaseId = null,
            ExecutionLeaseExpiresAt = null,
            Steps = reloaded.Steps.Select(step => new FlowStepRun
            { StepName = step.StepName, StepType = step.StepType, DeclaredInput = step.DeclaredInput }).ToArray()
        };
        _ = await repository.CreateRunAsync(pending, default);
        using (var value = new SecretValue(Encoding.UTF8.GetBytes("synthetic-after-recovery")))
            await secrets.SetValueExactAsync(scope, secret.Value.Name, value, default);
        var resolver = new ToolSecretInputResolver(definitions, factory.Services.GetRequiredService<ISecretResolver>(),
            factory.Services.GetRequiredService<ICurrentRequestContext>(), factory.Services.GetRequiredService<IResourceScopeResolver>());
        using (var recovered = await resolver.ResolveAsync(reloaded.Input, reloaded.SecretInputs, default))
            Assert.AreEqual("synthetic-after-recovery", recovered.Value.GetProperty("accessCode").GetString());
        var recoveredService = new FlowRunService(repository, factory.Services.GetRequiredService<IFlowRunQueue>(),
            factory.Services.GetRequiredService<IFlowRunCancellationRegistry>(), factory.Services.GetRequiredService<IFlowRunEventSink>(),
            factory.Services.GetRequiredService<TimeProvider>(), flowDefinitions: flows);
        await recoveredService.InitializeAsync(default);
        using (var recoveryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            while (true)
            {
                var recovered = (await repository.GetRunExactAsync(scope, pending.Id, recoveryTimeout.Token))!.Value;
                if (recovered.Status.IsTerminal())
                {
                    Assert.AreEqual(FlowRunStatus.Succeeded, recovered.Status, recovered.Error?.Message);
                    Assert.IsFalse(JsonSerializer.Serialize(recovered).Contains("synthetic-", StringComparison.Ordinal));
                    break;
                }
                await Task.Delay(20, recoveryTimeout.Token);
            }
        }
        Assert.AreEqual("synthetic-after-recovery", handler.LastSecret);
        Assert.IsFalse(JsonSerializer.Serialize(reloaded).Contains("synthetic-", StringComparison.Ordinal));
        using (var value = new SecretValue(Encoding.UTF8.GetBytes(string.Empty)))
            await secrets.SetValueExactAsync(scope, secret.Value.Name, value, default);
        var invalidCurrent = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() => executor.SimulateAsync(invocation, default));
        Assert.AreEqual("tool_definition_binding_invalid", invalidCurrent.Code);
        using (var value = new SecretValue(Encoding.UTF8.GetBytes(new string('\0', 16_384))))
            await secrets.SetValueExactAsync(scope, secret.Value.Name, value, default);
        var oversized = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() => executor.SimulateAsync(invocation, default));
        Assert.AreEqual("tool_definition_binding_unavailable", oversized.Code);
        await store.DeleteExactAsync(new ResourceKey(SecretResourceKinds.Secret, secret.Value.Name).AtScope(scope), secret.ETag, default);
        var missing = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() => executor.ExecuteAsync(invocation with { CallId = "missing" }, default));
        Assert.AreEqual("tool_definition_binding_unavailable", missing.Code);
        Assert.AreEqual(4, handler.Calls);
        await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() => resolver.ResolveAsync(reloaded.Input, reloaded.SecretInputs, default));

        var replacement = await secrets.CreateSecretAsync(new SecretResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Secret,
            Metadata = new() { Name = secret.Value.Name },
            ScopeRef = scope,
            Definition = secret.Value.Definition
        }, default);
        Assert.AreNotEqual(secret.Value.Uid, replacement.Value.Uid);
        var remaining = await ReadBindingsAsync(publicationId);
        Assert.HasCount(1, remaining);
        Assert.AreEqual(SystemGraphIds.Definition(parameter.Value.Uid), remaining[0].Target);
        Assert.DoesNotContain("synthetic-", JsonSerializer.Serialize(new[] { first.Receipt, second.Receipt, durable.Receipt }), StringComparison.Ordinal);

        // Only publishing a new version can bind the replacement. The original keeps its own evidence.
        using (var value = new SecretValue(Encoding.UTF8.GetBytes("synthetic-rebound")))
            await secrets.SetValueExactAsync(scope, replacement.Value.Name, value, default);
        await PublishAsync(properties with { Version = "2.0.0" });
        var rebound = SystemGraphIds.Publication(version.DefinitionUid, "2.0.0");
        CollectionAssert.AreEquivalent(new[]
        {
            new SystemGraphRelation(rebound, SystemGraphIds.Definition(parameter.Value.Uid), "value-reference", "bindings/store/id", "fixed-identity"),
            new SystemGraphRelation(rebound, SystemGraphIds.Definition(replacement.Value.Uid), "value-reference", "bindings/accessCode", "fixed-identity")
        }, await ReadBindingsAsync(rebound));

        await PublishAsync(Relay(source, "3.0.0", "synthetic-fixed-store") with { Publish = true });
        Assert.IsEmpty(await ReadBindingsAsync(SystemGraphIds.Publication(version.DefinitionUid, "3.0.0")));
        CollectionAssert.AreEquivalent(remaining, await ReadBindingsAsync(publicationId));
        Assert.HasCount(3, await definitions.ListVersionsAsync("live-relay", default, default));

        async Task PublishAsync(RelayToolDefinitionProperties next)
        {
            var current = await definitions.GetExactAsync("live-relay", ResourceNamespace.Default, scope, default);
            Assert.IsNotNull(current);
            await definitions.PutAsync(current.Value with { Definition = next }, current.ETag, false, default);
        }

        async Task<SystemGraphRelation[]> ReadBindingsAsync(string id) =>
            (await ReadPublicationAsync(id)).Relations.Where(edge => edge.Kind == "value-reference").ToArray();

        async Task<SystemGraphContribution> ReadPublicationAsync(string id)
        {
            await foreach (var item in contributor.ReadAsync(scope, default))
            {
                if (item.BindingOwnerNodeId != id) continue;
                Assert.DoesNotContain("synthetic-", JsonSerializer.Serialize(item), StringComparison.Ordinal);
                return item;
            }
            throw new AssertFailedException($"Expected relay contribution for {id}.");
        }
    }

    [TestMethod]
    public async Task GovernedToolMaterialPassesAnExactAliasOnlyToItsDeclaredField()
    {
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var run = new RuntimeReferenceRun(scope, "run", new(Guid.NewGuid()), Guid.NewGuid(), true);
        var schema = Json("""
            {"type":"object","properties":{
                "choice":{"type":"string","x-agentstration.toolBindingAliases":["[[p:standard]]","[[s:protected]]"]},
                "other":{"type":"string"}}}
            """);
        var tool = new RuntimeExecutionToolMaterial("relay", default, "relay", null, schema, null, false, null, null, null)
        {
            SupportsSymbolicToolBindings = true
        };
        var accepted = await RuntimeToolReferenceBinding.ResolveAsync(null, run, tool,
            Json("""{"choice":"[[s:protected]]"}"""), default);
        Assert.IsTrue(accepted.Resolved);
        Assert.AreEqual("[[s:protected]]", accepted.Arguments!.Value.GetProperty("choice").GetString());

        foreach (var arguments in new[]
        {
            """{"choice":"[[s:guessed]]"}""",
            """{"other":"[[s:protected]]"}""",
            """{"choice":"prefix [[s:protected]]"}""",
            """{"choice":"\\[[s:protected]]"}"""
        })
            await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
                RuntimeToolReferenceBinding.ResolveAsync(null, run, tool, Json(arguments), default));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            RuntimeToolReferenceBinding.ResolveAsync(null, run, tool with { SupportsSymbolicToolBindings = false },
                Json("""{"choice":"[[p:standard]]"}"""), default));

        var reader = new RuntimeReferenceOutputReader((_, _) =>
            throw new AssertFailedException("Protected aliases must not reach value resolution."));
        Assert.AreEqual("", await reader.ReadAsync("[[s:", final: false, default));
        Assert.AreEqual(RuntimeReferenceDelivery.UnavailableValue, await reader.ReadAsync("protected]]", final: true, default));
    }

    [TestMethod]
    public async Task SelectedToolBindingsResolveAtInvocationAndProtectRotatedSecrets()
    {
        var handler = new SourceHandler { EchoSelectedValues = true };
        var events = new RelayExecutionEvents();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IInternalMcpToolDefinitionProvider>(handler);
            services.AddSingleton<IInternalMcpToolHandler>(handler);
            services.AddSingleton<IToolExecutionEventSink>(events);
        }));
        var context = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        var store = factory.Services.GetRequiredService<IResourceStore>();
        await factory.Services.GetRequiredService<InternalMcpToolProjectionService>().EnsureAsync(scope, default, default);
        var source = (await store.GetExactAsync<ToolResource>(
            new ResourceKey(ToolResourceKinds.Tool, "agentstration.relay-test.source").AtScope(scope), default))!.Value;
        var parameters = factory.Services.GetRequiredService<ParameterManagementService>();
        var standard = await ParameterAsync("total-standard-resource", 5);
        var extended = await ParameterAsync("total-extended-resource", 9);
        var secrets = factory.Services.GetRequiredService<SecretManagementService>();
        await secrets.CreateVaultAsync(new VaultResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Vault,
            Metadata = new() { Name = "selected-vault" },
            ScopeRef = scope,
            Definition = new() { DisplayName = "Selected vault", ProviderType = "local" }
        }, default);
        await secrets.InitializeVaultExactAsync(scope, "selected-vault", default);
        var secret = await secrets.CreateSecretAsync(new SecretResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Secret,
            Metadata = new() { Name = "protected-selected-secret" },
            ScopeRef = scope,
            Definition = new() { DisplayName = "Selected secret", Vault = new("selected-vault", scope), Key = "fixture" }
        }, default);
        await SetSecretAsync("synthetic-original-value");
        var relay = Relay(source, "1.0.0", "public-store");
        var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
        var definition = await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = "selectable-relay" },
            ScopeRef = scope,
            Definition = relay with
            {
                Publish = true,
                Bindings = [.. relay.Bindings, new SelectableToolArgumentBinding
                {
                    Path = "/count",
                    Choices = [new("standard", Parameter: standard), new("extended", Parameter: extended)]
                }, new SelectableToolArgumentBinding
                {
                    Path = "/accessCode",
                    Choices = [new("approved", Secret: new(secret.Value.Address, scope))]
                }]
            }
        }, null, true, default);
        var schema = definition.Value.Definition.InputSchema.GetRawText();
        StringAssert.Contains(schema, "[[p:standard]]");
        StringAssert.Contains(schema, "[[s:approved]]");
        Assert.DoesNotContain("total-standard-resource", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("protected-selected-secret", schema, StringComparison.Ordinal);

        var executor = factory.Services.GetRequiredService<IToolDefinitionExecutor>();
        var invocation = new ToolDefinitionInvocation(context.TenantId, new(context.WorkspaceId), context.PrincipalId,
            default, "selectable-relay.v1.0.0", "first", null,
            Json("""{"count":"[[p:standard]]","accessCode":"[[s:approved]]","query":"approved"}"""), ToolDefinitionCallerKind.Console);
        var first = await executor.ExecuteAsync(invocation, default);
        Assert.AreEqual(5, handler.LastCount);
        Assert.AreEqual("[REDACTED]", first.Output!.Value.GetProperty("count").GetString());
        Assert.AreEqual("synthetic-original-value", handler.LastSecret);
        Assert.DoesNotContain("synthetic-original-value", first.Output.Value.GetRawText(), StringComparison.Ordinal);

        var policies = factory.Services.GetRequiredService<IRuntimeReferencePolicies>();
        var policy = await policies.ReadAsync(ResourceScopeRef.Instance, default);
        await policies.WriteAsync(ResourceScopeRef.Instance, policy.Revision, policy.Local with { IssuanceEnabled = false }, default);
        await SetSecretAsync("synthetic-rotated-value");
        var second = await executor.ExecuteAsync(invocation with
        {
            CallId = "second",
            Arguments = Json("""{"count":"[[p:extended]]","accessCode":"[[s:approved]]","query":"approved"}""")
        }, default);
        Assert.AreEqual(9, handler.LastCount);
        Assert.AreEqual("[REDACTED]", second.Output!.Value.GetProperty("count").GetString());
        Assert.AreEqual("synthetic-rotated-value", handler.LastSecret);
        Assert.DoesNotContain("synthetic-rotated-value", second.Output.Value.GetRawText(), StringComparison.Ordinal);

        foreach (var bad in new[]
        {
            """{"accessCode":"ordinary plaintext","query":"q"}""",
            """{"accessCode":"[[s:guessed]]","query":"q"}""",
            """{"accessCode":"[[v:0123456789abcdef0123456789abcdef]]","query":"q"}""",
            """{"query":"[[s:approved]]"}"""
        })
            await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() =>
                executor.ExecuteAsync(invocation with { CallId = "bad", Arguments = Json(bad) }, default));
        await secrets.DeleteValueExactAsync(scope, secret.Value.Name, default);
        var revoked = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() =>
            executor.ExecuteAsync(invocation with { CallId = "revoked" }, default));
        Assert.AreEqual("tool_definition_binding_unavailable", revoked.Code);
        Assert.AreEqual(2, handler.Calls);

        var publishedRelay = (RelayToolDefinitionProperties)definition.Value.Definition;
        await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = "parameter-only-relay" },
            ScopeRef = scope,
            Definition = publishedRelay with
            {
                Publish = true,
                Bindings = publishedRelay.Bindings.Where(binding => binding.Path != "/accessCode").ToArray()
            }
        }, null, true, default);
        var parameterOnly = await executor.ExecuteAsync(invocation with
        {
            CallId = "parameter-only",
            ToolName = "parameter-only-relay.v1.0.0",
            Arguments = Json("""{"count":"[[p:standard]]","query":"approved"}""")
        }, default);
        Assert.AreEqual(3, handler.Calls);
        Assert.AreEqual(5, handler.LastCount);
        Assert.IsNull(handler.LastSecret);
        var safeEcho = parameterOnly.Output!.Value;
        Assert.AreEqual("[REDACTED]", safeEcho.GetProperty("count").GetString());
        Assert.AreEqual("Selected [REDACTED]", safeEcho.GetProperty("message").GetString());
        Assert.AreEqual("complete", safeEcho.GetProperty("status").GetString());
        var completed = events.Completed.Single(item => item.Context.ToolCallId.StartsWith("parameter-only:relay:", StringComparison.Ordinal));
        Assert.IsTrue(completed.Context.HasSensitiveArguments);
        Assert.IsNull(completed.Response);

        async Task<ParameterReference> ParameterAsync(string name, int count)
        {
            var parameter = await parameters.CreateAsync(new ParameterResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ParameterResourceKinds.Parameter,
                Metadata = new() { Name = name },
                ScopeRef = scope,
                Definition = new() { DisplayName = name, ValueType = ParameterValueType.WholeNumber, Value = JsonSerializer.SerializeToElement(count) }
            }, default);
            return new(parameter.Value.Address, scope);
        }

        async Task SetSecretAsync(string value)
        {
            using var protectedValue = new SecretValue(Encoding.UTF8.GetBytes(value));
            await secrets.SetValueExactAsync(scope, secret.Value.Name, protectedValue, default);
        }
    }

    [TestMethod]
    public async Task RelayPublicationsRetainIndependentVersionsAndDoNotMutateConsumers()
    {
        var handler = new SourceHandler();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IInternalMcpToolDefinitionProvider>(handler);
            services.AddSingleton<IInternalMcpToolHandler>(handler);
        }));
        var context = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        await factory.Services.GetRequiredService<InternalMcpToolProjectionService>().EnsureAsync(scope, default, default);
        var store = factory.Services.GetRequiredService<IResourceStore>();
        var source = (await store.GetExactAsync<ToolResource>(new ResourceKey(ToolResourceKinds.Tool, "agentstration.relay-test.source").AtScope(scope), default))!.Value;
        var policy = new ToolExecutionPolicy { AttemptTimeout = TimeSpan.FromSeconds(30) };
        var properties = Relay(source, "1.0.0", "hr") with { Execution = policy };
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/api/tooldefinitions", new CreateToolDefinitionRequest("relay-test", properties));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var createdDefinition = await created.Content.ReadFromJsonAsync<ToolDefinitionResource>();
        Assert.IsNotNull(createdDefinition);
        Assert.IsNull(await store.GetExactAsync<ToolResource>(new ResourceKey(ToolResourceKinds.Tool, "agentstration.relay-test.v1.0.0").AtScope(scope), default));
        using var staleReview = await client.PostAsJsonAsync("/api/tooldefinitions/relay-test/versions", new PublishToolDefinitionRequest("1.0.0", "\"stale\""));
        Assert.AreEqual(HttpStatusCode.Conflict, staleReview.StatusCode);
        using var published = await client.PostAsJsonAsync("/api/tooldefinitions/relay-test/versions", new PublishToolDefinitionRequest("1.0.0"));
        Assert.AreEqual(HttpStatusCode.Created, published.StatusCode, await published.Content.ReadAsStringAsync());
        var firstTool = (await store.GetExactAsync<ToolResource>(new ResourceKey(ToolResourceKinds.Tool, "agentstration.relay-test.v1.0.0").AtScope(scope), default))!.Value;
        var agents = factory.Services.GetRequiredService<AgentManagementService>();
        var agent = await agents.PutAgentAsync(new AgentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "direct-relay-consumer" },
            ScopeRef = scope,
            Definition = new()
            {
                DisplayName = "Direct relay consumer",
                Instructions = "Use the assigned Tool.",
                ModelProfile = new("reasoning-default"),
                Tools = [new(firstTool.Name, scope)]
            }
        }, null, true, default);
        var deployment = new AgentDeploymentSpec
        { Environment = "local", RuntimeProfileName = "maf-builtin", HostingMode = AgentHostingMode.InProcess };
        var firstRevision = await agents.CreateRevisionAsync(agent.Value.Name, deployment, default);
        var flows = factory.Services.GetRequiredService<FlowService>();
        var workspaceId = new WorkspaceId(context.WorkspaceId);
        var flow = await flows.CreateAsync(workspaceId, new CreateFlowCommand("direct-relay-flow", null, "3.0.0", true,
            new WorkflowFlowDefinition("input", [new FlowNode("input", FlowNodeKind.Input)], []),
            Graph: RelayConsumerGraph(firstTool.Name)), default);
        await flows.PublishVersionAsync(workspaceId, flow.Value.Id, "3.0.0", true, default);
        var toolSets = factory.Services.GetRequiredService<ToolSetService>();
        var toolSet = await toolSets.CreateAsync(new ToolSetResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolSet,
            Metadata = new() { Name = "relay-consumer" },
            ScopeRef = scope,
            Definition = new()
            {
                DisplayName = "Relay consumer",
                Version = "4.0.0",
                Publish = true,
                Members = [new() { Tool = new(firstTool.Name, scope), Capability = "read", Route = "default" }]
            }
        }, default);
        SelectConsoleContext(client, scope);
        var toolSetAgent = await agents.PutAgentAsync(new AgentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "toolset-relay-consumer" },
            ScopeRef = scope,
            Definition = agent.Value.Definition with
            {
                Tools = [],
                ToolSets = [new() { ToolSet = new(toolSet.Value.Name, scope), Version = "4.0.0", Members = [firstTool.Name] }]
            }
        }, null, true, default);
        var runUnderA = await AdmitRunAsync(client, toolSetAgent.Value, scope);
        var materialA = await ResolveRunMaterialAsync(factory.Services, runUnderA);
        Assert.AreEqual(firstTool.Uid, materialA.Agent.Tools.Single().Uid);
        Assert.AreEqual(new RuntimeToolExecutionPolicy(false, policy.AttemptTimeout, policy.TotalTimeout),
            materialA.Agent.Tools.Single().Execution);

        var definitionService = factory.Services.GetRequiredService<ToolDefinitionService>();
        var draft = (await definitionService.GetAsync("relay-test", default, default))!;
        var revisedPolicy = policy with { Mode = ToolExecutionMode.Deferred, TotalTimeout = TimeSpan.FromMinutes(30) };
        await definitionService.PutAsync(draft.Value with
        {
            Definition = Relay(source, "1.1.0", "legal") with { Execution = revisedPolicy }
        }, draft.ETag, false, default);
        await definitionService.PublishAsync("relay-test", default, "1.1.0", default);
        var retained = (await store.GetExactAsync<ToolResource>(new ResourceKey(ToolResourceKinds.Tool, firstTool.Name).AtScope(scope), default))!.Value;
        Assert.AreEqual(firstTool.Uid, retained.Uid);
        Assert.AreEqual(firstTool.Generation, retained.Generation);
        Assert.AreEqual(policy, retained.Definition.Execution);
        var selected = await toolSets.ResolveRouteAsync(default, "relay-consumer", "4.0.0", "read", "default", default);
        Assert.AreEqual(firstTool.Uid, selected.Member.ToolUid);
        Assert.AreEqual(firstTool.Generation, selected.Member.ToolGeneration);
        Assert.IsTrue((await definitionService.ListUsagesAsync("relay-test", default, default))
            .Any(usage => usage.Kind == "ToolSet" && usage.Version == "4.0.0" && usage.RelayVersion == "1.0.0"));
        var retainedRevision = await store.GetExactAsync<AgentRevision>(new ResourceKey(AgentResourceKinds.AgentRevision,
            firstRevision.Value.Name, firstRevision.Value.Namespace).AtScope(scope), default);
        Assert.IsNotNull(retainedRevision);
        Assert.AreEqual(firstRevision.Value.Uid, retainedRevision.Value.Uid);
        Assert.AreEqual(firstTool.Uid, retainedRevision.Value.Definition.ToolPins.Single().Uid);
        var retainedFlow = await flows.GetVersionAsync(workspaceId, flow.Value.Id, "3.0.0", default);
        Assert.IsNotNull(retainedFlow);
        Assert.AreEqual(firstTool.Name, retainedFlow.Value.Graph!.Steps.OfType<ToolFlowStepDefinition>().Single().Tool.ResourceId);
        var secondTool = (await store.GetExactAsync<ToolResource>(new ResourceKey(ToolResourceKinds.Tool,
            "agentstration.relay-test.v1.1.0").AtScope(scope), default))!.Value;
        Assert.AreEqual(revisedPolicy, secondTool.Definition.Execution);
        await toolSets.PutExactAsync(scope, toolSet.Value.Namespace, toolSet.Value.Name, toolSet.Value.Definition with
        {
            Version = "4.1.0",
            Members = [new() { Tool = new(secondTool.Name, scope), Capability = "read", Route = "default" }]
        }, toolSet.ETag, default);
        var stillUnderA = await ResolveRunMaterialAsync(factory.Services, await AdmitRunAsync(client, toolSetAgent.Value, scope));
        Assert.AreEqual(firstTool.Uid, stillUnderA.Agent.Tools.Single().Uid);
        Assert.AreEqual(materialA.Agent.Tools.Single().Execution, stillUnderA.Agent.Tools.Single().Execution);
        var updatedToolSetAgent = await agents.PutAgentAsync(toolSetAgent.Value with
        {
            Definition = toolSetAgent.Value.Definition with
            {
                ToolSets = [new() { ToolSet = new(toolSet.Value.Name, scope), Version = "4.1.0", Members = [secondTool.Name] }]
            }
        }, toolSetAgent.ETag, false, default);
        var materialB = await ResolveRunMaterialAsync(factory.Services, await AdmitRunAsync(client, updatedToolSetAgent.Value, scope));
        Assert.AreNotEqual(materialA.Agent.RevisionUid, materialB.Agent.RevisionUid);
        Assert.AreEqual(secondTool.Uid, materialB.Agent.Tools.Single().Uid);
        Assert.AreEqual(new RuntimeToolExecutionPolicy(true, revisedPolicy.AttemptTimeout, revisedPolicy.TotalTimeout),
            materialB.Agent.Tools.Single().Execution);
        Assert.AreEqual(secondTool.Name, materialB.DeferredToolIds.Single());
        var retainedMaterialA = await ResolveRunMaterialAsync(factory.Services, runUnderA);
        Assert.AreEqual(materialA.Digest, retainedMaterialA.Digest);
        Assert.AreEqual(materialA.Agent.RevisionUid, retainedMaterialA.Agent.RevisionUid);
        Assert.AreEqual(materialA.Agent.Tools.Single().Execution, retainedMaterialA.Agent.Tools.Single().Execution);

        await agents.PutAgentAsync(agent.Value with { Definition = agent.Value.Definition with { Tools = [new(secondTool.Name, scope)] } }, agent.ETag, false, default);
        var adoptedRevision = await agents.CreateRevisionAsync(agent.Value.Name, deployment, default);
        Assert.AreNotEqual(firstRevision.Value.Uid, adoptedRevision.Value.Uid);
        Assert.AreEqual(secondTool.Uid, adoptedRevision.Value.Definition.ToolPins.Single().Uid);
        var currentFlow = (await flows.GetAsync(workspaceId, flow.Value.Id, default))!;
        var updatedFlow = await flows.UpdateAsync(workspaceId, flow.Value.Id, new UpdateFlowCommand(null, "3.1.0", true,
            currentFlow.Value.Definition, Graph: RelayConsumerGraph(secondTool.Name)), currentFlow.ETag, default);
        await flows.PublishVersionAsync(workspaceId, updatedFlow.Value.Id, "3.1.0", true, default);
        var adoptedFlow = await flows.GetVersionAsync(workspaceId, flow.Value.Id, "3.1.0", default);
        Assert.IsNotNull(adoptedFlow);
        Assert.AreEqual(secondTool.Name, adoptedFlow.Value.Graph!.Steps.OfType<ToolFlowStepDefinition>().Single().Tool.ResourceId);
        var adoptionUsages = await definitionService.ListUsagesAsync("relay-test", default, default);
        Assert.IsTrue(adoptionUsages.Any(usage => usage.Kind == "Agent" && usage.RelayVersion == "1.0.0"));
        Assert.IsTrue(adoptionUsages.Any(usage => usage.Kind == "Agent" && usage.RelayVersion == "1.1.0"));
        Assert.IsTrue(adoptionUsages.Any(usage => usage.Kind == "Flow" && usage.Version == "3.0.0" && usage.RelayVersion == "1.0.0"));
        Assert.IsTrue(adoptionUsages.Any(usage => usage.Kind == "Flow" && usage.Version == "3.1.0" && usage.RelayVersion == "1.1.0"));
        var versions = await definitionService.ListVersionsAsync("relay-test", default, default);
        Assert.AreEqual(2, versions.Count);
        Assert.IsTrue(versions.All(version => version.Source?.Tool.Uid == source.Uid && version.Source.Tool.Generation == source.Generation));
        var executor = factory.Services.GetRequiredService<IToolDefinitionExecutor>();
        var invocation = new ToolDefinitionInvocation(context.TenantId, new(context.WorkspaceId), context.PrincipalId,
            default, "relay-test.v1.0.0", "first", "relay-test-correlation", Json("""{"query":"a"}"""), ToolDefinitionCallerKind.Console);
        var first = await executor.ExecuteAsync(invocation, default);
        Assert.AreEqual("hr", first.Output?.GetProperty("store").GetProperty("id").GetString());
        Assert.AreEqual("1.0.0", first.Receipt.Relay?.RelayVersion);
        Assert.AreEqual(source.Uid, first.Receipt.Relay?.SourceToolUid);
        Assert.IsNull(first.Receipt.FlowRunId);
        var second = Assert.IsInstanceOfType<RelayToolDefinitionProperties>(versions.Single(version => version.Definition.Version == "1.1.0").Definition);
        var binding = Assert.IsInstanceOfType<LiteralToolArgumentBinding>(second.Bindings.Single());
        Assert.AreEqual("legal", binding.Value.GetProperty("id").GetString());
        var refusal = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => executor.ExecuteAsync(
            invocation with { ToolName = "relay-test.v1.1.0", CallId = "second" }, default));
        Assert.AreEqual("deferred_tool_admission_required", refusal.Code);
        using var rejectedExecution = await client.PostAsJsonAsync($"/api/tools/{secondTool.Name}/run",
            new RunToolRequest(Json("""{"query":"a"}"""), ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.Conflict, rejectedExecution.StatusCode, await rejectedExecution.Content.ReadAsStringAsync());
        var refusalProblem = await rejectedExecution.Content.ReadFromJsonAsync<JsonElement>();
        StringAssert.EndsWith(refusalProblem.GetProperty("type").GetString(), "deferred_tool_admission_required");
        Assert.AreEqual(1, handler.Calls);
        var latestDraft = (await definitionService.GetAsync("relay-test", default, default))!;
        await definitionService.PutAsync(latestDraft.Value with { Definition = Relay(source, "1.1.0", "changed") }, latestDraft.ETag, false, default);
        var immutable = await Assert.ThrowsAsync<ToolDefinitionValidationException>(() => definitionService.PublishAsync("relay-test", default, "1.1.0", default));
        Assert.AreEqual("tool_definition_version_immutable", immutable.Code);
        var overridden = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() => executor.ExecuteAsync(invocation with
        { Arguments = Json("""{"query":"a","store":{"id":"other"}}""") }, default));
        Assert.AreEqual("tool_definition_fixed_argument_override", overridden.Code);
        Assert.AreEqual(1, handler.Calls);
        using var executed = await client.PostAsJsonAsync("/api/tools/agentstration.relay-test.v1.0.0/run",
            new RunToolRequest(Json("""{"query":"a"}"""), ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.OK, executed.StatusCode, await executed.Content.ReadAsStringAsync());
        var execution = await executed.Content.ReadFromJsonAsync<RunToolResponse>();
        Assert.AreEqual("1.0.0", execution?.Receipt?.Relay?.RelayVersion);
        Assert.AreEqual(source.Uid, execution?.Receipt?.Relay?.SourceToolUid);
        Assert.IsNull(execution?.Receipt?.FlowRunId);
    }

    private static async Task<RuntimeRun> AdmitRunAsync(HttpClient client, AgentResource agent, ResourceScopeRef scope)
    {
        using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = new(agent.Name, agent.Generation) { Namespace = agent.Namespace, ScopeRef = scope, ResourceUid = agent.Uid },
            ExecutionScopeRef = scope,
            Input = new() { Messages = [new(RuntimeMessageRole.User, "Read the assigned relay.")] }
        });
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<RuntimeRun>())!;
    }

    private static async Task<RuntimeDirectAgentExecutionMaterial> ResolveRunMaterialAsync(IServiceProvider services, RuntimeRun run)
    {
        var assignment = await services.GetRequiredService<IRuntimeWorkerAssignmentStore>()
            .GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, default);
        Assert.IsNotNull(assignment);
        return Assert.IsInstanceOfType<RuntimeDirectAgentExecutionMaterial>(
            await services.GetRequiredService<IRuntimeExecutionMaterialResolver>().ResolveAsync(assignment.Value, default));
    }

    private static FlowGraphDefinition RelayConsumerGraph(string toolName) => new()
    {
        EntryStep = "input",
        InputSchema = Json("""{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}"""),
        Steps =
        [
            new InputFlowStepDefinition { Name = "input" },
            new ToolFlowStepDefinition { Name = "invoke", Tool = new(toolName), ArgumentsMapping = Json("""{"query":"${input.query}"}""") },
            new OutputFlowStepDefinition { Name = "output", OutputMapping = Json("\"${steps.invoke.output}\"") }
        ],
        Transitions = [new("input-tool", "input", "completed", "invoke"), new("tool-output", "invoke", "success", "output")]
    };

    [TestMethod]
    public async Task RelayRejectsStaleTargetsAndHonorsSourceHooks()
    {
        var handler = new SourceHandler();
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<IInternalMcpToolDefinitionProvider>(handler);
            services.AddSingleton<IInternalMcpToolHandler>(handler);
        }));
        var context = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        await factory.Services.GetRequiredService<InternalMcpToolProjectionService>().EnsureAsync(scope, default, default);
        var store = factory.Services.GetRequiredService<IResourceStore>();
        var source = (await store.GetExactAsync<ToolResource>(new ResourceKey(ToolResourceKinds.Tool, "agentstration.relay-test.source").AtScope(scope), default))!;
        var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
        await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new() { Name = "guarded-relay" },
            ScopeRef = scope,
            Definition = Relay(source.Value, "1.0.0", "hr") with { Publish = true }
        }, null, true, default);
        var simulated = await executorForSimulation().SimulateAsync(new(context.TenantId, new(context.WorkspaceId), context.PrincipalId,
            default, "guarded-relay.v1.0.0", "preview", null, Json("""{"query":"a"}"""), ToolDefinitionCallerKind.Console), default);
        Assert.AreEqual(true, simulated?.GetProperty("inputAccepted").GetBoolean());
        Assert.AreEqual(0, handler.Calls, "Relay simulation must never invoke the source implementation.");
        IToolDefinitionExecutor executorForSimulation() => factory.Services.GetRequiredService<IToolDefinitionExecutor>();
        await store.PutAsync(new ToolExecutionHookResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolExecutionHook,
            Metadata = new() { Name = "deny-source" },
            ScopeRef = scope,
            Definition = new()
            {
                DisplayName = "Deny source",
                Handler = ToolExecutionHookHandlers.Deny,
                Selector = new() { Tools = [source.Value.Name] },
                Configuration = new Dictionary<string, JsonElement> { ["code"] = Json("\"blocked_source\""), ["message"] = Json("\"Source denied\"") }
            }
        }, null, true, default);
        var executor = factory.Services.GetRequiredService<IToolDefinitionExecutor>();
        var invocation = new ToolDefinitionInvocation(context.TenantId, new(context.WorkspaceId), context.PrincipalId,
            default, "guarded-relay.v1.0.0", "guarded", null, Json("""{"query":"a"}"""), ToolDefinitionCallerKind.Console);
        await Assert.ThrowsAsync<ToolExecutionDeniedException>(() => executor.SimulateAsync(invocation, default));
        await Assert.ThrowsAsync<ToolExecutionDeniedException>(() => executor.ExecuteAsync(invocation, default));
        Assert.AreEqual(0, handler.Calls);
        using (factory.Services.GetRequiredService<IResourceGovernanceContext>().Push(ResourceGovernance.Core("tools.internal-mcp")))
            await store.PutAsync(source.Value with { Generation = source.Value.Generation + 1 }, source.ETag, false, default);
        var previewStale = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() => executor.SimulateAsync(invocation, default));
        Assert.AreEqual("tool_definition_target_stale", previewStale.Code);
        var stale = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(() => executor.ExecuteAsync(invocation, default));
        Assert.AreEqual("tool_definition_target_stale", stale.Code);
        Assert.AreEqual(0, handler.Calls);
        var foreign = context with { WorkspaceId = Guid.NewGuid() };
        using var foreignScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(foreign);
        await Assert.ThrowsAsync<Exception>(() => executor.ExecuteAsync(invocation with { WorkspaceId = new(foreign.WorkspaceId) }, default));
        Assert.AreEqual(0, handler.Calls);
    }

    private static RelayToolDefinitionProperties Relay(ToolResource source, string version, string store) => new()
    {
        DisplayName = "Test relay",
        Version = version,
        Target = new() { Name = source.Name, Namespace = source.Namespace, ScopeRef = source.ScopeRef!.Value, Uid = source.Uid, Generation = source.Generation },
        Bindings = [new LiteralToolArgumentBinding { Path = "/store", Value = JsonSerializer.SerializeToElement(new { id = store }) }]
    };
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private sealed class RelayExecutionEvents : IToolExecutionEventSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<ToolExecutionCompleted> Completed { get; } = new();

        public ValueTask PublishAsync(ToolExecutionLifecycleEvent executionEvent, CancellationToken cancellationToken = default)
        {
            if (executionEvent is ToolExecutionCompleted completed) Completed.Enqueue(completed);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SourceHandler : IInternalMcpToolHandler
    {
        public ICurrentRequestContext? Context { get; set; }
        public ResourceScopeRef? LastLogicalScope { get; private set; }
        public Guid? LastWorkspaceId { get; private set; }
        public int Calls { get; private set; }
        public string? LastSecret { get; private set; }
        public bool EchoSelectedValues { get; init; }
        public int? LastCount { get; private set; }
        public InternalMcpToolDefinition Definition { get; } = new("relay-test.source", "Test source", null,
            Json("""{"type":"object","properties":{"store":{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false},"query":{"type":"string"},"accessCode":{"type":"string","minLength":1},"count":{"type":"integer","minimum":1,"maximum":10},"opaque":{"type":"object"}},"required":["store","query"],"additionalProperties":false}"""), Json("""{"type":"object"}"""));
        public Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            LastWorkspaceId = invocation.WorkspaceId.Value;
            LastLogicalScope = Context?.AccessMode switch
            {
                ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
                ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(invocation.TenantId),
                ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(invocation.WorkspaceId.Value),
                _ => null
            };
            LastSecret = invocation.Arguments.TryGetProperty("accessCode", out var secret) ? secret.GetString() : null;
            if (EchoSelectedValues)
            {
                LastCount = invocation.Arguments.GetProperty("count").GetInt32();
                return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new
                {
                    count = invocation.Arguments.GetProperty("count"),
                    message = $"Selected {LastCount}",
                    status = "complete",
                    secret = LastSecret
                }));
            }
            return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new
            { store = invocation.Arguments.GetProperty("store"), query = invocation.Arguments.GetProperty("query") }));
        }
    }
}
