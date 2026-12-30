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
using Agentstration.Runtime.Abstractions;
using Agentstration.SystemGraph.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class ReconciliationExecutionApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    public async Task ExecutesTheReviewedModelProfileAdoptionAndOnlyTheSelectedFlowPublication()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var services = factory.Services;
        var owner = ResourceScopeRef.Instance;
        var ns = new ResourceNamespace("reconciliation-execution");
        using var session = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(context);
        var profiles = services.GetRequiredService<ModelProfileManagementService>();
        var agents = services.GetRequiredService<AgentManagementService>();
        var revisions = services.GetRequiredService<IAgentResourceQueries>();
        var flows = services.GetRequiredService<FlowService>();
        var flowRepository = services.GetRequiredService<IFlowRepository>();
        var runtime = services.GetRequiredService<IRuntimeAgentResolver>();

        var profileDefinition = Request("reviewed-profile", "test-model").Properties;
        var originalProfile = await profiles.CreateAsync(new ModelProfileResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ModelResourceKinds.ModelProfile,
            ScopeRef = owner,
            Metadata = new() { Name = "reviewed-profile", Namespace = ns },
            Definition = profileDefinition with { Provider = profileDefinition.Provider with { Namespace = ResourceNamespace.Default } }
        }, default);
        var originalAgent = await CreateAgentAsync("selected-agent");
        var originalRevision = await agents.EnsureExecutionRevisionAsync(ns, originalAgent.Value.Name, owner,
            originalAgent.Value.Generation, default);
        var unrelatedAgent = await CreateAgentAsync("unselected-agent");
        var unrelatedRevision = await agents.EnsureExecutionRevisionAsync(ns, unrelatedAgent.Value.Name, owner,
            unrelatedAgent.Value.Generation, default);
        var originalReference = new RuntimeAgentReference(originalAgent.Value.Name, originalAgent.Value.Generation)
        {
            ResourceUid = originalAgent.Value.Uid,
            ScopeRef = owner,
            Namespace = ns,
            RevisionUid = originalRevision.Value.Uid,
            DefinitionHash = originalRevision.Value.DefinitionHash
        };
        Assert.IsTrue((await runtime.ResolveAsync(originalReference, default)).Ready);

        var selectedFlow = new FlowId("selected-flow", ns);
        var unrelatedFlow = new FlowId("unselected-flow", ns);
        var originalPublication = await PublishFlowAsync(selectedFlow, originalAgent.Value.Name);
        var unrelatedPublication = await PublishFlowAsync(unrelatedFlow, unrelatedAgent.Value.Name);
        var originalFlow = await flowRepository.GetExactAsync(owner, selectedFlow, default);
        Assert.IsNotNull(originalFlow);
        Assert.IsFalse(await flowRepository.HasAgentAdoptionDraftAsync(owner, selectedFlow, default));

        var reviewedProfile = await profiles.PutAsync(ns, originalProfile.Value.Name, owner, originalProfile.Value.Definition with
        {
            Generation = originalProfile.Value.Definition.Generation with { MaxOutputTokens = 1024 }
        }, originalProfile.ETag, default);
        Assert.AreEqual(originalProfile.Value.Uid, reviewedProfile.Value.Uid);
        Assert.AreEqual(originalProfile.Value.Generation + 1, reviewedProfile.Value.Generation);
        var stale = await Assert.ThrowsExactlyAsync<RuntimeAgentResolutionException>(() => runtime.ResolveAsync(originalReference, default));
        Assert.AreEqual("agent_model_profile_unavailable", stale.Code);

        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);
        var agentId = SystemGraphIds.Definition(originalRevision.Value.Uid);
        var flowId = SystemGraphIds.Publication(originalFlow.Value.Uid, originalPublication.Value.Version);
        var reviewRequest = new ReconciliationPreviewRequest(
            SystemGraphIds.Generation(originalProfile.Value.Uid, originalProfile.Value.Generation),
            SystemGraphIds.Definition(reviewedProfile.Value.Uid), [agentId, flowId], ns,
            new Dictionary<string, string> { [flowId] = "1.1.0" });
        var missingAgent = await PreviewAsync(reviewRequest with { Consumers = [flowId] });
        Assert.IsFalse(missingAgent.CanExecute);

        var review = await PreviewAsync(reviewRequest);
        Assert.IsTrue(review.CanExecute, JsonSerializer.Serialize(review.Blockers));
        Assert.IsFalse(review.GloballyComplete);
        CollectionAssert.AreEqual(new[] { agentId, flowId }, review.Steps.Select(step => step.Consumer).ToArray());
        Assert.IsTrue(review.Steps.All(step => step.Status == "ready"));
        Assert.AreEqual(originalAgent.ETag, (await agents.GetAgentExactAsync(owner, ns, originalAgent.Value.Name, default))?.ETag);
        Assert.HasCount(1, await flowRepository.ListVersionsExactAsync(owner, selectedFlow, default));

        var confirmation = new ReconciliationExecutionRequest(Guid.NewGuid(), reviewRequest, review.Digest);
        using var response = await client.PostAsJsonAsync("/api/system-reconciliation/execute", confirmation);
        var executed = await OutcomeAsync(response);
        Assert.AreEqual(confirmation.OperationId, executed.OperationId);
        Assert.AreEqual("completed", executed.Status, JsonSerializer.Serialize(executed.Actions));
        CollectionAssert.AreEqual(new[] { "published", "published" }, executed.Actions.Select(action => action.Status).ToArray());
        CollectionAssert.AreEqual(new[] { agentId, flowId }, executed.Actions.Select(action => action.Consumer).ToArray());

        using var replayResponse = await client.PostAsJsonAsync("/api/system-reconciliation/execute", confirmation);
        using var resumeResponse = await client.PostAsync($"/api/system-reconciliation/operations/{confirmation.OperationId:D}/resume", null);
        using var detailResponse = await client.GetAsync($"/api/system-reconciliation/operations/{confirmation.OperationId:D}");
        foreach (var replay in new[] { await OutcomeAsync(replayResponse), await OutcomeAsync(resumeResponse), await OutcomeAsync(detailResponse) })
        {
            Assert.AreEqual(executed.Status, replay.Status);
            CollectionAssert.AreEqual(executed.Actions.ToArray(), replay.Actions.ToArray());
        }

        var adoptedAgent = await agents.GetAgentExactAsync(owner, ns, originalAgent.Value.Name, default);
        Assert.IsNotNull(adoptedAgent);
        Assert.AreEqual(originalAgent.Value.Uid, adoptedAgent.Value.Uid);
        Assert.AreEqual(originalAgent.Value.Generation + 1, adoptedAgent.Value.Generation);
        Assert.AreEqual(JsonSerializer.Serialize(originalAgent.Value.Definition), JsonSerializer.Serialize(adoptedAgent.Value.Definition));
        var adoptedRevision = await revisions.FindRevisionAsync(adoptedAgent.Value.Uid, adoptedAgent.Value.Generation, default);
        Assert.IsNotNull(adoptedRevision);
        Assert.AreEqual(reviewedProfile.Value.Generation, adoptedRevision.Value.Definition.ModelProfilePin?.Generation);
        var adoptedReference = originalReference with
        {
            Version = adoptedAgent.Value.Generation,
            RevisionUid = adoptedRevision.Value.Uid,
            DefinitionHash = adoptedRevision.Value.DefinitionHash
        };
        Assert.IsTrue((await runtime.ResolveAsync(adoptedReference, default)).Ready);

        Assert.HasCount(2, await flowRepository.ListVersionsExactAsync(owner, selectedFlow, default));
        var newFlow = await flowRepository.GetVersionExactAsync(owner, selectedFlow, "1.1.0", default);
        Assert.IsNotNull(newFlow);
        var newTarget = ((DirectFlowDefinition)newFlow.Value.Definition).Target;
        Assert.AreEqual(adoptedAgent.Value.Uid, newTarget.ResourceUid);
        Assert.AreEqual(adoptedAgent.Value.Generation.ToString(CultureInfo.InvariantCulture), newTarget.Version);
        Assert.AreEqual(adoptedRevision.Value.Uid, newTarget.RevisionUid);
        Assert.AreEqual(adoptedRevision.Value.DefinitionHash, newTarget.DefinitionHash);
        var retainedDefinition = await flowRepository.GetExactAsync(owner, selectedFlow, default);
        Assert.AreEqual(originalFlow.ETag, retainedDefinition?.ETag);
        Assert.AreEqual(originalPublication.Value.Version, retainedDefinition?.Value.ActiveVersion);
        var priorFlow = await flowRepository.GetVersionExactAsync(owner, selectedFlow, originalPublication.Value.Version, default);
        Assert.AreEqual(originalPublication.ETag, priorFlow?.ETag);
        Assert.AreEqual(originalRevision.Value.Uid, ((DirectFlowDefinition)priorFlow!.Value.Definition).Target.RevisionUid);
        var priorRevision = await agents.GetRevisionAsync(ns, originalAgent.Value.Name, originalRevision.Value.Name, owner, default);
        Assert.AreEqual(originalRevision.ETag, priorRevision.ETag);
        Assert.AreEqual(originalProfile.Value.Generation, priorRevision.Value.Definition.ModelProfilePin?.Generation);
        Assert.AreEqual(unrelatedAgent.ETag, (await agents.GetAgentExactAsync(owner, ns, unrelatedAgent.Value.Name, default))?.ETag);
        var unchangedFlow = (await flowRepository.ListVersionsExactAsync(owner, unrelatedFlow, default)).Single();
        Assert.AreEqual(unrelatedPublication.ETag, unchangedFlow.ETag);
        Assert.AreEqual(unrelatedRevision.Value.Uid, ((DirectFlowDefinition)unchangedFlow.Value.Definition).Target.RevisionUid);

        Task<StoredResource<AgentResource>> CreateAgentAsync(string name) => agents.PutAgentAsync(new AgentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            ScopeRef = owner,
            Metadata = new() { Name = name, Namespace = ns },
            Definition = new()
            {
                DisplayName = name,
                Instructions = "Use the published profile.",
                ModelProfile = new(originalProfile.Value.Name, owner, ns),
                RuntimeProfile = new("maf-builtin", owner, ResourceNamespace.Default)
            }
        }, null, true, default);

        async Task<StoredFlowVersion> PublishFlowAsync(FlowId id, string agentName)
        {
            var direct = new DirectFlowDefinition(new(FlowTargetKind.Agent, agentName, Namespace: ns, ScopeRef: owner));
            await flows.CreateExactAsync(owner, new CreateFlowCommand(id.Value, null, "1.0.0", true, direct), ns, default);
            return await flows.PublishVersionExactAsync(owner, id, "1.0.0", true, default);
        }

        async Task<ReconciliationPreview> PreviewAsync(ReconciliationPreviewRequest request)
        {
            using var previewResponse = await client.PostAsJsonAsync("/api/system-reconciliation/preview", request);
            Assert.AreEqual(HttpStatusCode.OK, previewResponse.StatusCode, await previewResponse.Content.ReadAsStringAsync());
            Assert.IsTrue(previewResponse.Headers.CacheControl?.NoStore == true);
            var result = await previewResponse.Content.ReadFromJsonAsync<ReconciliationPreview>();
            Assert.IsNotNull(result);
            return result;
        }

        static async Task<ReconciliationExecutionResult> OutcomeAsync(HttpResponseMessage response)
        {
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
            var result = await response.Content.ReadFromJsonAsync<ReconciliationExecutionResult>();
            Assert.IsNotNull(result);
            return result;
        }
    }
}
