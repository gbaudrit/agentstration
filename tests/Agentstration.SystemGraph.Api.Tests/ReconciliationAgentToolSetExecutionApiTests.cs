using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.Reconciliation.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class ReconciliationAgentToolSetExecutionApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PublishesThePreparedAgentAndOnlyAnExplicitlySelectedFlow(bool includeFlow)
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var services = factory.Services;
        var scopes = services.GetRequiredService<IRequestContextScopeFactory>();
        using var session = scopes.PushInstance(context);
        var owner = ResourceScopeRef.Instance;
        var ns = new ResourceNamespace("agent-toolset-reconciliation");
        var resources = services.GetRequiredService<IResourceStore>();
        var profiles = services.GetRequiredService<ModelProfileManagementService>();
        var definitions = services.GetRequiredService<ToolDefinitionService>();
        var toolSets = services.GetRequiredService<ToolSetService>();
        var agents = services.GetRequiredService<AgentManagementService>();
        var revisions = services.GetRequiredService<IAgentResourceQueries>();
        var flows = services.GetRequiredService<FlowService>();
        var flowRepository = services.GetRequiredService<IFlowRepository>();
        const string providerName = "fixture-provider";
        const string originalVersion = "1.0.0";
        const string successorVersion = "1.1.0";

        await resources.PutExactAsync(owner, new ToolProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolProvider,
            ScopeRef = owner,
            Metadata = new() { Name = providerName, Namespace = ns },
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Fixture provider",
                ProviderType = ToolProviderType.Mcp,
                Mcp = new() { Transport = McpToolProviderTransport.StreamableHttp, Endpoint = new Uri("https://tools.fixture.invalid") }
            }
        }, null, true, default);
        var upstream = await CreateToolAsync("upstream");
        var retained = await CreateToolAsync("retained");
        var direct = await CreateToolAsync("direct");
        var relayDraft = await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            ScopeRef = owner,
            Metadata = new() { Name = "ordinary-relay", Namespace = ns },
            Definition = RelayDefinition(originalVersion, upstream.Value)
        }, null, true, default);
        var originalRelay = await PublishRelayAsync(relayDraft);
        var toolSet = await toolSets.CreateAsync(new ToolSetResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolSet,
            ScopeRef = owner,
            Metadata = new() { Name = "selected-toolset", Namespace = ns },
            Definition = new()
            {
                DisplayName = "Selected ToolSet",
                Version = originalVersion,
                Members =
                [
                    new() { Tool = new(originalRelay.Value.Name, owner, ns), Capability = "read", Route = "relay" },
                    new() { Tool = new(retained.Value.Name, owner, ns), Capability = "read", Route = "retained" }
                ]
            }
        }, default);
        var originalToolSet = await toolSets.PublishExactAsync(owner, ns, toolSet.Value.Name, originalVersion, default);

        var profileDefinition = Request("agent-toolset-model", "test-model").Properties;
        var profile = await profiles.CreateAsync(new ModelProfileResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ModelResourceKinds.ModelProfile,
            ScopeRef = owner,
            Metadata = new() { Name = "agent-toolset-model", Namespace = ns },
            Definition = profileDefinition with { Provider = profileDefinition.Provider with { Namespace = ResourceNamespace.Default } }
        }, default);
        var selection = new AgentToolSetSelection { ToolSet = new(toolSet.Value.Name, owner, ns), Version = originalVersion };
        var agent = await agents.PutAgentAsync(new AgentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            ScopeRef = owner,
            Metadata = new() { Name = "selected-agent", Namespace = ns },
            Definition = new()
            {
                DisplayName = "Selected Agent",
                Instructions = "Use the published tools.",
                ModelProfile = new(profile.Value.Name, owner, ns),
                RuntimeProfile = new("maf-builtin", owner, ResourceNamespace.Default),
                Tools = [new(direct.Value.Name, owner, ns)],
                ToolSets = [selection]
            }
        }, null, true, default);
        var originalRevision = await agents.EnsureExecutionRevisionAsync(ns, agent.Value.Name, owner, agent.Value.Generation, default);
        Assert.AreEqual(originalToolSet.Value.Uid, originalRevision.Value.Definition.ToolSetAssignments.Single().ToolSetUid);
        var selectedFlow = new FlowId("selected-flow", ns);
        var otherFlow = new FlowId("unselected-flow", ns);
        var originalFlowPublication = await PublishFlowAsync(selectedFlow);
        var otherFlowPublication = await PublishFlowAsync(otherFlow);
        var flow = await flowRepository.GetExactAsync(owner, selectedFlow, default);
        Assert.IsNotNull(flow);
        Assert.AreEqual(originalVersion, flow.Value.ActiveVersion);
        Assert.IsFalse(await flowRepository.HasAgentAdoptionDraftAsync(owner, selectedFlow, default));
        var originalFlowTarget = ((DirectFlowDefinition)originalFlowPublication.Value.Definition).Target;
        Assert.AreEqual(originalRevision.Value.Uid, originalFlowTarget.RevisionUid);
        Assert.AreEqual(originalRevision.Value.DefinitionHash, originalFlowTarget.DefinitionHash);

        var advancedUpstream = await resources.PutExactAsync(owner, upstream.Value with
        {
            Generation = upstream.Value.Generation + 1,
            Definition = upstream.Value.Definition with { Description = "Updated source metadata" }
        }, upstream.ETag, false, default);
        await definitions.PutAsync(relayDraft.Value with
        {
            Definition = RelayDefinition(successorVersion, advancedUpstream.Value)
        }, relayDraft.ETag, false, default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);

        var relaySource = SystemGraphIds.Publication(relayDraft.Value.Uid, originalVersion);
        var relayRequest = ReviewPublication(SystemGraphIds.Generation(upstream.Value.Uid, upstream.Value.Generation),
            SystemGraphIds.Definition(advancedUpstream.Value.Uid), relaySource);
        var relayReview = await PreviewAsync(relayRequest);
        Assert.IsTrue(relayReview.CanExecute, JsonSerializer.Serialize(relayReview.Blockers));
        var relaySuccessorName = ToolDefinitionService.VersionName(relayDraft.Value.Name, successorVersion);
        Assert.IsNull(await definitions.GetPublicationAsync(relaySuccessorName, ns, owner, default));
        await ConfirmPublicationAsync(relayRequest, relayReview, relaySource);
        var successorRelay = await ReadRelayAsync(relaySuccessorName);

        var toolSetSource = SystemGraphIds.Publication(toolSet.Value.Uid, originalVersion);
        var toolSetRequest = ReviewPublication(SystemGraphIds.Definition(originalRelay.Value.Uid),
            SystemGraphIds.Definition(successorRelay.Value.Uid), toolSetSource);
        var toolSetReview = await PreviewAsync(toolSetRequest);
        Assert.IsTrue(toolSetReview.CanExecute, JsonSerializer.Serialize(toolSetReview.Blockers));
        Assert.IsNull(await toolSets.GetVersionExactAsync(owner, ns, toolSet.Value.Name, successorVersion, default));
        await ConfirmPublicationAsync(toolSetRequest, toolSetReview, toolSetSource);
        var successorToolSet = await toolSets.GetVersionExactAsync(owner, ns, toolSet.Value.Name, successorVersion, default);
        Assert.IsNotNull(successorToolSet);
        Assert.AreEqual(originalToolSet.Value.ToolSetUid, successorToolSet.Value.ToolSetUid);
        Assert.AreEqual(successorRelay.Value.Uid, successorToolSet.Value.Members.Single(member => member.Route == "relay").ToolUid);
        Assert.AreEqual(retained.Value.Uid, successorToolSet.Value.Members.Single(member => member.Route == "retained").ToolUid);

        var prepared = await agents.PutAgentAsync(agent.Value with
        {
            Definition = agent.Value.Definition with { ToolSets = [selection with { Version = successorVersion }] }
        }, agent.ETag, false, default);
        Assert.AreEqual(agent.Value.Generation + 1, prepared.Value.Generation);
        var generation = prepared.Value.Generation.ToString(CultureInfo.InvariantCulture);
        var agentId = SystemGraphIds.Definition(originalRevision.Value.Uid);
        var flowId = SystemGraphIds.Publication(flow.Value.Uid, originalVersion);
        var reviewRequest = new ReconciliationPreviewRequest(
            SystemGraphIds.Publication(toolSet.Value.Uid, originalVersion),
            SystemGraphIds.Publication(toolSet.Value.Uid, successorVersion), includeFlow ? [agentId, flowId] : [agentId], ns,
            includeFlow ? new Dictionary<string, string> { [flowId] = successorVersion } : null);

        if (includeFlow)
        {
            var missingAgent = await PreviewAsync(reviewRequest with { Consumers = [flowId] });
            Assert.IsFalse(missingAgent.CanExecute);
            await AssertNoPublicationAsync();
        }
        var obsolete = await PreviewAsync(reviewRequest);
        Assert.IsTrue(obsolete.CanExecute, JsonSerializer.Serialize(obsolete.Blockers));
        await AssertNoPublicationAsync();

        var refreshedMember = await resources.PutExactAsync(owner, retained.Value, retained.ETag, false, default);
        Assert.AreEqual(retained.Value.Generation, refreshedMember.Value.Generation);
        Assert.AreNotEqual(retained.ETag, refreshedMember.ETag);
        var oldConfirmation = new ReconciliationExecutionRequest(Guid.NewGuid(), reviewRequest, obsolete.Digest);
        using var rejected = await client.PostAsJsonAsync("/api/system-reconciliation/execute", oldConfirmation);
        Assert.AreEqual(HttpStatusCode.Conflict, rejected.StatusCode, await rejected.Content.ReadAsStringAsync());
        await AssertNoPublicationAsync();

        var reviewed = await PreviewAsync(reviewRequest);
        Assert.IsTrue(reviewed.CanExecute, JsonSerializer.Serialize(reviewed.Blockers));
        Assert.IsFalse(reviewed.GloballyComplete);
        Assert.AreNotEqual(obsolete.Digest, reviewed.Digest);
        Assert.HasCount(includeFlow ? 2 : 1, reviewed.Steps);
        var agentStep = reviewed.Steps[0];
        Assert.AreEqual(agentId, agentStep.Consumer);
        Assert.AreEqual("adopt", agentStep.Action);
        Assert.AreEqual("ready", agentStep.Status);
        Assert.AreEqual(generation, agentStep.ProposedVersion);
        if (includeFlow)
        {
            var flowStep = reviewed.Steps[1];
            Assert.AreEqual(flowId, flowStep.Consumer);
            Assert.AreEqual("publish", flowStep.Action);
            Assert.AreEqual("ready", flowStep.Status);
            Assert.AreEqual(successorVersion, flowStep.ProposedVersion);
        }
        await AssertNoPublicationAsync();

        var confirmation = new ReconciliationExecutionRequest(Guid.NewGuid(), reviewRequest, reviewed.Digest);
        var result = await ExecuteAsync(confirmation);
        Assert.AreEqual(confirmation.OperationId, result.OperationId);
        Assert.AreEqual("completed", result.Status, JsonSerializer.Serialize(result.Actions));
        var actions = new List<ReconciliationExecutionAction> { new(agentId, "adopt", "published", Publication: generation) };
        if (includeFlow)
            actions.Add(new(flowId, "publish", "published", Publication: successorVersion));
        CollectionAssert.AreEqual(actions.ToArray(), result.Actions.ToArray());

        using var recoveryClient = factory.CreateClient();
        SelectConsoleContext(recoveryClient, owner);
        using var operationResponse = await recoveryClient.GetAsync($"/api/system-reconciliation/operations/{confirmation.OperationId:D}");
        var recovered = await ReadResultAsync<ReconciliationExecutionResult>(operationResponse);
        Assert.IsNotNull(recovered.ConsumerNames);
        Assert.AreEqual(actions.Count, recovered.ConsumerNames.Count);
        Assert.AreEqual($"{ns.Value}/{originalRevision.Value.Name}", recovered.ConsumerNames[agentId]);
        if (includeFlow) Assert.AreEqual($"{ns.Value}/{selectedFlow.Value}", recovered.ConsumerNames[flowId]);

        var published = await revisions.FindRevisionAsync(agent.Value.Uid, prepared.Value.Generation, default);
        Assert.IsNotNull(published);
        Assert.AreNotEqual(originalRevision.Value.Uid, published.Value.Uid);
        Assert.AreEqual(prepared.Value.Generation, published.Value.AgentVersion);
        var publishedAssignment = published.Value.Definition.ToolSetAssignments.Single();
        Assert.AreEqual(successorVersion, publishedAssignment.Version);
        Assert.AreEqual(successorToolSet.Value.Uid, publishedAssignment.ToolSetUid);
        Assert.AreEqual(successorToolSet.Value.DefinitionHash, publishedAssignment.DefinitionHash);
        CollectionAssert.AreEquivalent(successorToolSet.Value.Members.Select(member => ToolResourceIdentity.CatalogId(member.ToolNamespace, member.ToolName)).ToArray(),
            publishedAssignment.Members.ToArray());
        Assert.AreEqual(originalRevision.Value.Definition.ModelProfilePin, published.Value.Definition.ModelProfilePin);
        Assert.AreEqual(originalRevision.Value.Definition.RuntimeProfilePin, published.Value.Definition.RuntimeProfilePin);
        CollectionAssert.AreEquivalent(new[] { successorRelay.Value.Uid, retained.Value.Uid, direct.Value.Uid },
            published.Value.Definition.ToolPins.Select(pin => pin.Uid).ToArray());
        var successorPin = published.Value.Definition.ToolPins.Single(pin => pin.Uid == successorRelay.Value.Uid);
        Assert.AreEqual(successorRelay.Value.Generation, successorPin.Generation);
        foreach (var other in originalRevision.Value.Definition.ToolPins.Where(pin => pin.Uid != originalRelay.Value.Uid))
            Assert.AreEqual(other, published.Value.Definition.ToolPins.Single(pin => pin.Uid == other.Uid));

        var publishedFlow = await flows.GetVersionExactAsync(owner, selectedFlow, successorVersion, default);
        if (includeFlow)
        {
            Assert.IsNotNull(publishedFlow);
            Assert.AreEqual(originalFlowTarget with
            {
                Version = generation,
                RevisionUid = published.Value.Uid,
                DefinitionHash = published.Value.DefinitionHash
            }, ((DirectFlowDefinition)publishedFlow.Value.Definition).Target);
        }
        else Assert.IsNull(publishedFlow);

        var replay = await ExecuteAsync(confirmation);
        using var resumeResponse = await client.PostAsync($"/api/system-reconciliation/operations/{confirmation.OperationId:D}/resume", null);
        var resumed = await ReadResultAsync<ReconciliationExecutionResult>(resumeResponse);
        foreach (var repeated in new[] { replay, resumed })
        {
            Assert.AreEqual(result.OperationId, repeated.OperationId);
            Assert.AreEqual(result.Status, repeated.Status);
            CollectionAssert.AreEqual(actions.ToArray(), repeated.Actions.ToArray());
        }
        Assert.AreEqual(published.ETag, (await revisions.FindRevisionAsync(agent.Value.Uid, prepared.Value.Generation, default))?.ETag);
        Assert.IsNull(await revisions.FindRevisionAsync(agent.Value.Uid, prepared.Value.Generation + 1, default));
        Assert.AreEqual(originalRevision.ETag, (await revisions.FindRevisionAsync(agent.Value.Uid, agent.Value.Generation, default))?.ETag);
        Assert.AreEqual(prepared.ETag, (await agents.GetAgentExactAsync(owner, ns, agent.Value.Name, default))?.ETag);
        Assert.AreEqual(toolSet.ETag, (await toolSets.GetExactAsync(owner, ns, toolSet.Value.Name, default))?.ETag);
        var retainedVersions = await toolSets.ListVersionsExactAsync(owner, ns, toolSet.Value.Name, default);
        Assert.HasCount(2, retainedVersions);
        Assert.AreEqual(originalToolSet.ETag, retainedVersions.Single(version => version.Value.Version == originalVersion).ETag);
        Assert.AreEqual(successorToolSet.ETag, retainedVersions.Single(version => version.Value.Version == successorVersion).ETag);
        var flowVersions = await flowRepository.ListVersionsExactAsync(owner, selectedFlow, default);
        Assert.HasCount(includeFlow ? 2 : 1, flowVersions);
        var priorFlow = flowVersions.Single(version => version.Value.Version == originalVersion);
        Assert.AreEqual(originalFlowPublication.ETag, priorFlow.ETag);
        Assert.AreEqual(originalFlowTarget, ((DirectFlowDefinition)priorFlow.Value.Definition).Target);
        Assert.AreEqual(publishedFlow?.ETag, (await flows.GetVersionExactAsync(owner, selectedFlow, successorVersion, default))?.ETag);
        var retainedFlow = await flowRepository.GetExactAsync(owner, selectedFlow, default);
        Assert.AreEqual(flow.ETag, retainedFlow?.ETag);
        Assert.AreEqual(originalVersion, retainedFlow?.Value.ActiveVersion);
        Assert.IsFalse(await flowRepository.HasAgentAdoptionDraftAsync(owner, selectedFlow, default));
        var unselectedPublication = (await flowRepository.ListVersionsExactAsync(owner, otherFlow, default)).Single();
        Assert.AreEqual(otherFlowPublication.ETag, unselectedPublication.ETag);
        Assert.AreEqual(originalRevision.Value.Uid, ((DirectFlowDefinition)unselectedPublication.Value.Definition).Target.RevisionUid);
        using (scopes.PushSystem())
            Assert.IsNull(await revisions.FindDeploymentByRevisionAsync(ns, published.Value.Name, default));

        Task<StoredResource<ToolResource>> CreateToolAsync(string name) => resources.PutExactAsync(owner, new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.Tool,
            ScopeRef = owner,
            Metadata = new() { Name = name, Namespace = ns },
            Generation = 1,
            Definition = new()
            {
                DisplayName = name,
                Provider = new(providerName, owner, ns),
                ExternalId = name,
                Discovery = new() { Available = true, FirstSeenAt = DateTimeOffset.UnixEpoch, LastSeenAt = DateTimeOffset.UnixEpoch },
                Schema = new() { Input = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{},"additionalProperties":false}""") }
            }
        }, null, true, default);

        RelayToolDefinitionProperties RelayDefinition(string version, ToolResource source) => new()
        {
            DisplayName = "Ordinary relay",
            Version = version,
            Target = new()
            {
                Name = source.Name,
                ScopeRef = owner,
                Namespace = ns,
                Uid = source.Uid,
                Generation = source.Generation
            }
        };

        async Task<StoredResource<ToolResource>> PublishRelayAsync(StoredResource<ToolDefinitionResource> draft)
        {
            var publication = await definitions.PublishAsync(owner, draft.Value.Name, ns, draft.Value.Definition.Version, default, draft.ETag);
            return await ReadRelayAsync(publication.Name);
        }

        async Task<StoredResource<ToolResource>> ReadRelayAsync(string publicationName)
        {
            var materialized = await resources.GetExactAsync<ToolResource>(new(owner, ns, ToolResourceKinds.Tool,
                AgentstrationToolProvider.ToolResourceName(publicationName)), default);
            Assert.IsNotNull(materialized);
            return materialized;
        }

        async Task<StoredFlowVersion> PublishFlowAsync(FlowId id)
        {
            var target = new DirectFlowDefinition(new(FlowTargetKind.Agent, agent.Value.Name, Namespace: ns, ScopeRef: owner));
            await flows.CreateExactAsync(owner, new CreateFlowCommand(id.Value, null, originalVersion, true, target), ns, default);
            return await flows.PublishVersionExactAsync(owner, id, originalVersion, true, default);
        }

        ReconciliationPreviewRequest ReviewPublication(string from, string to, string selected) =>
            new(from, to, [selected], ns, new Dictionary<string, string> { [selected] = successorVersion });

        async Task ConfirmPublicationAsync(ReconciliationPreviewRequest request, ReconciliationPreview review, string selected)
        {
            var result = await ExecuteAsync(new(Guid.NewGuid(), request, review.Digest));
            Assert.AreEqual("completed", result.Status, JsonSerializer.Serialize(result.Actions));
            Assert.AreEqual(new ReconciliationExecutionAction(selected, "publish", "published", Publication: successorVersion), result.Actions.Single());
        }

        async Task<ReconciliationPreview> PreviewAsync(ReconciliationPreviewRequest request)
        {
            using var response = await client.PostAsJsonAsync("/api/system-reconciliation/preview", request);
            return await ReadResultAsync<ReconciliationPreview>(response);
        }

        async Task<ReconciliationExecutionResult> ExecuteAsync(ReconciliationExecutionRequest execution)
        {
            using var response = await client.PostAsJsonAsync("/api/system-reconciliation/execute", execution);
            return await ReadResultAsync<ReconciliationExecutionResult>(response);
        }

        async Task AssertNoPublicationAsync()
        {
            Assert.AreEqual(prepared.ETag, (await agents.GetAgentExactAsync(owner, ns, agent.Value.Name, default))?.ETag);
            Assert.IsNull(await revisions.FindRevisionAsync(agent.Value.Uid, prepared.Value.Generation, default));
            Assert.IsNull(await flows.GetVersionExactAsync(owner, selectedFlow, successorVersion, default));
            Assert.AreEqual(flow.ETag, (await flowRepository.GetExactAsync(owner, selectedFlow, default))?.ETag);
        }

        static async Task<T> ReadResultAsync<T>(HttpResponseMessage response) where T : class
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
            var result = await response.Content.ReadFromJsonAsync<T>();
            Assert.IsNotNull(result);
            return result;
        }
    }
}
