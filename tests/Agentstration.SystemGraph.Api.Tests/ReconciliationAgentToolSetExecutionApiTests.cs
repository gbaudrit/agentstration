using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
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
    public async Task PublishesOnlyThePreparedAgentGenerationWithTheReviewedToolSetSuccessor()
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

        var advancedUpstream = await resources.PutExactAsync(owner, upstream.Value with
        {
            Generation = upstream.Value.Generation + 1,
            Definition = upstream.Value.Definition with { Description = "Updated source metadata" }
        }, upstream.ETag, false, default);
        var successorDraft = await definitions.PutAsync(relayDraft.Value with
        {
            Definition = RelayDefinition(successorVersion, advancedUpstream.Value)
        }, relayDraft.ETag, false, default);
        var successorRelay = await PublishRelayAsync(successorDraft);
        var proposedToolSet = await toolSets.ReviewRelayAdoptionAsync(owner, ns, toolSet.Value.Name,
            originalVersion, successorVersion, originalRelay.Value.Name, successorRelay.Value.Name, default);
        _ = await toolSets.AdoptRelayAsync(Guid.NewGuid(), proposedToolSet, default);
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
        var reviewRequest = new ReconciliationPreviewRequest(
            SystemGraphIds.Publication(toolSet.Value.Uid, originalVersion),
            SystemGraphIds.Publication(toolSet.Value.Uid, successorVersion), [agentId], ns);

        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);
        var obsolete = await PreviewAsync();
        Assert.IsTrue(obsolete.CanExecute, JsonSerializer.Serialize(obsolete.Blockers));
        await AssertNoPublicationAsync();

        var refreshedMember = await resources.PutExactAsync(owner, retained.Value, retained.ETag, false, default);
        Assert.AreEqual(retained.Value.Generation, refreshedMember.Value.Generation);
        Assert.AreNotEqual(retained.ETag, refreshedMember.ETag);
        var oldConfirmation = new ReconciliationExecutionRequest(Guid.NewGuid(), reviewRequest, obsolete.Digest);
        using var rejected = await client.PostAsJsonAsync("/api/system-reconciliation/execute", oldConfirmation);
        Assert.AreEqual(HttpStatusCode.Conflict, rejected.StatusCode, await rejected.Content.ReadAsStringAsync());
        await AssertNoPublicationAsync();

        var reviewed = await PreviewAsync();
        Assert.IsTrue(reviewed.CanExecute, JsonSerializer.Serialize(reviewed.Blockers));
        Assert.IsFalse(reviewed.GloballyComplete);
        Assert.AreNotEqual(obsolete.Digest, reviewed.Digest);
        var step = reviewed.Steps.Single();
        Assert.AreEqual(agentId, step.Consumer);
        Assert.AreEqual("adopt", step.Action);
        Assert.AreEqual("ready", step.Status);
        Assert.AreEqual(generation, step.ProposedVersion);
        await AssertNoPublicationAsync();

        var confirmation = new ReconciliationExecutionRequest(Guid.NewGuid(), reviewRequest, reviewed.Digest);
        var result = await ExecuteAsync(confirmation);
        Assert.AreEqual(confirmation.OperationId, result.OperationId);
        Assert.AreEqual("completed", result.Status, JsonSerializer.Serialize(result.Actions));
        var action = new ReconciliationExecutionAction(agentId, "adopt", "published", Publication: generation);
        Assert.AreEqual(action, result.Actions.Single());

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

        var replay = await ExecuteAsync(confirmation);
        Assert.AreEqual(result.OperationId, replay.OperationId);
        Assert.AreEqual(result.Status, replay.Status);
        Assert.AreEqual(action, replay.Actions.Single());
        Assert.AreEqual(published.ETag, (await revisions.FindRevisionAsync(agent.Value.Uid, prepared.Value.Generation, default))?.ETag);
        Assert.IsNull(await revisions.FindRevisionAsync(agent.Value.Uid, prepared.Value.Generation + 1, default));
        Assert.AreEqual(originalRevision.ETag, (await revisions.FindRevisionAsync(agent.Value.Uid, agent.Value.Generation, default))?.ETag);
        Assert.AreEqual(prepared.ETag, (await agents.GetAgentExactAsync(owner, ns, agent.Value.Name, default))?.ETag);
        Assert.AreEqual(toolSet.ETag, (await toolSets.GetExactAsync(owner, ns, toolSet.Value.Name, default))?.ETag);
        var retainedVersions = await toolSets.ListVersionsExactAsync(owner, ns, toolSet.Value.Name, default);
        Assert.HasCount(2, retainedVersions);
        Assert.AreEqual(originalToolSet.ETag, retainedVersions.Single(version => version.Value.Version == originalVersion).ETag);
        Assert.AreEqual(successorToolSet.ETag, retainedVersions.Single(version => version.Value.Version == successorVersion).ETag);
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
            var materialized = await resources.GetExactAsync<ToolResource>(new(owner, ns, ToolResourceKinds.Tool,
                AgentstrationToolProvider.ToolResourceName(publication.Name)), default);
            Assert.IsNotNull(materialized);
            return materialized;
        }

        async Task<ReconciliationPreview> PreviewAsync()
        {
            using var response = await client.PostAsJsonAsync("/api/system-reconciliation/preview", reviewRequest);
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
