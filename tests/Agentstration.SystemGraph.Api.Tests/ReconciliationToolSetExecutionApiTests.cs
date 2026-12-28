using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Reconciliation.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class ReconciliationToolSetExecutionApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RelaysRequireAnExternalUpstreamProviderBeforeSeparateToolSetPublication(bool internalProvider)
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var services = factory.Services;
        using var session = services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var owner = ResourceScopeRef.Workspace(context.WorkspaceId);
        var ns = new ResourceNamespace("reconciliation-toolset");
        var resources = services.GetRequiredService<IResourceStore>();
        var definitions = services.GetRequiredService<ToolDefinitionService>();
        var toolSets = services.GetRequiredService<ToolSetService>();
        const string providerName = "fixture-provider";
        const string relayName = "ordinary-relay";
        const string sourceVersion = "1.0.0";
        const string targetVersion = "1.1.0";
        const string staleVersion = "1.2.0";

        var sourceProvider = await resources.PutExactAsync(owner, new ToolProviderResource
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
                Mcp = internalProvider ? new() { Internal = true }
                    : new() { Transport = McpToolProviderTransport.StreamableHttp, Endpoint = new Uri("https://tools.fixture.invalid") }
            }
        }, null, true, default);
        var sourceTool = await CreateSourceToolAsync("source-tool");
        var retainedTool = await CreateSourceToolAsync("retained-tool");
        var relayDraft = await definitions.PutAsync(new ToolDefinitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            ScopeRef = owner,
            Metadata = new() { Name = relayName, Namespace = ns },
            Definition = new RelayToolDefinitionProperties
            {
                DisplayName = "Ordinary relay",
                Version = sourceVersion,
                Target = new()
                {
                    Name = sourceTool.Value.Name,
                    ScopeRef = owner,
                    Namespace = ns,
                    Uid = sourceTool.Value.Uid,
                    Generation = sourceTool.Value.Generation
                }
            }
        }, null, true, default);
        var relayPublication = await definitions.PublishAsync(owner, relayName, ns, sourceVersion, default, relayDraft.ETag);
        var originalRelay = await ReadRelayAsync(relayPublication);
        var selected = await CreateToolSetAsync("selected-toolset");
        var original = await toolSets.PublishExactAsync(owner, ns, selected.Value.Name, sourceVersion, default);
        var unrelated = await CreateToolSetAsync("unselected-toolset");
        var unrelatedPublication = await toolSets.PublishExactAsync(owner, ns, unrelated.Value.Name, sourceVersion, default);

        var currentTool = await resources.PutExactAsync(owner, sourceTool.Value with
        {
            Generation = sourceTool.Value.Generation + 1,
            Definition = sourceTool.Value.Definition with { Description = "Updated source metadata" }
        }, sourceTool.ETag, false, default);
        var originalProperties = (RelayToolDefinitionProperties)relayDraft.Value.Definition;
        var successorDraft = await definitions.PutAsync(relayDraft.Value with
        {
            Definition = originalProperties with
            {
                Version = targetVersion,
                Target = originalProperties.Target with { Generation = currentTool.Value.Generation }
            }
        }, relayDraft.ETag, false, default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, owner);
        Assert.AreEqual(sourceTool.Value.Uid, currentTool.Value.Uid);
        var relayId = SystemGraphIds.Publication(relayDraft.Value.Uid, sourceVersion);
        var relayRequest = new ReconciliationPreviewRequest(
            SystemGraphIds.Generation(sourceTool.Value.Uid, sourceTool.Value.Generation),
            SystemGraphIds.Definition(currentTool.Value.Uid), [relayId], ns,
            new Dictionary<string, string> { [relayId] = targetVersion });
        if (internalProvider)
        {
            var blocked = await PreviewAsync(relayRequest);
            Assert.IsFalse(blocked.CanExecute, JsonSerializer.Serialize(blocked.Blockers));
            var relayStep = blocked.Steps.Single();
            Assert.AreEqual(relayId, relayStep.Consumer);
            Assert.AreEqual("blocked", relayStep.Status);
            Assert.Contains("conditional-family-command-unavailable", blocked.Blockers);
            await AssertRelaySuccessorUnpublishedAsync();
            return;
        }
        var relaySuccessor = await PublishReviewedRelayAsync();
        var successorRelay = await ReadRelayAsync(relaySuccessor);
        Assert.AreNotEqual(originalRelay.Value.Uid, successorRelay.Value.Uid);

        var sourceId = SystemGraphIds.Publication(selected.Value.Uid, sourceVersion);
        var request = new ReconciliationPreviewRequest(SystemGraphIds.Definition(originalRelay.Value.Uid),
            SystemGraphIds.Definition(successorRelay.Value.Uid), [sourceId], ns,
            new Dictionary<string, string> { [sourceId] = targetVersion });
        var review = await PreviewAsync(request);
        Assert.IsTrue(review.CanExecute, JsonSerializer.Serialize(review.Blockers));
        Assert.IsFalse(review.GloballyComplete);
        var step = review.Steps.Single();
        Assert.AreEqual(sourceId, step.Consumer);
        Assert.AreEqual("publish", step.Action);
        Assert.AreEqual("ready", step.Status);
        Assert.AreEqual(targetVersion, step.ProposedVersion);
        Assert.AreEqual(selected.ETag, (await toolSets.GetExactAsync(owner, ns, selected.Value.Name, default))?.ETag);
        Assert.AreEqual(original.ETag, (await toolSets.ListVersionsExactAsync(owner, ns, selected.Value.Name, default)).Single().ETag);

        var confirmation = new ReconciliationExecutionRequest(Guid.NewGuid(), request, review.Digest);
        using var executionResponse = await client.PostAsJsonAsync("/api/system-reconciliation/execute", confirmation);
        var executed = await ReadResultAsync<ReconciliationExecutionResult>(executionResponse);
        Assert.AreEqual(confirmation.OperationId, executed.OperationId);
        Assert.AreEqual("completed", executed.Status, JsonSerializer.Serialize(executed.Actions));
        var action = executed.Actions.Single();
        Assert.AreEqual(new ReconciliationExecutionAction(sourceId, "publish", "published", Publication: targetVersion), action);

        using var replayResponse = await client.PostAsJsonAsync("/api/system-reconciliation/execute", confirmation);
        var replay = await ReadResultAsync<ReconciliationExecutionResult>(replayResponse);
        Assert.AreEqual(executed.OperationId, replay.OperationId);
        Assert.AreEqual(executed.Status, replay.Status);
        Assert.AreEqual(action, replay.Actions.Single());

        var versions = await toolSets.ListVersionsExactAsync(owner, ns, selected.Value.Name, default);
        Assert.HasCount(2, versions);
        var retained = versions.Single(version => version.Value.Version == sourceVersion);
        var published = versions.Single(version => version.Value.Version == targetVersion);
        Assert.AreEqual(original.ETag, retained.ETag);
        Assert.AreEqual(original.Value.Uid, retained.Value.Uid);
        Assert.AreNotEqual(original.Value.Uid, published.Value.Uid);
        Assert.AreEqual(selected.Value.Uid, published.Value.ToolSetUid);
        Assert.AreEqual(selected.Value.Generation, published.Value.ToolSetGeneration);
        Assert.AreEqual(originalRelay.Value.Uid, retained.Value.Members[0].ToolUid);
        var adopted = published.Value.Members[0];
        Assert.AreEqual(successorRelay.Value.Uid, adopted.ToolUid);
        Assert.AreEqual(successorRelay.Value.Generation, adopted.ToolGeneration);
        Assert.AreEqual(successorRelay.Value.Name, adopted.ToolName);
        Assert.AreEqual(original.Value.Members[0].ProviderUid, adopted.ProviderUid);
        Assert.AreEqual(original.Value.Members[0].ProviderGeneration, adopted.ProviderGeneration);
        Assert.AreEqual(original.Value.Members[0].Route, adopted.Route);
        Assert.AreEqual(original.Value.Members[0].Capability, adopted.Capability);
        Assert.AreEqual(JsonSerializer.Serialize(original.Value.Members[1]), JsonSerializer.Serialize(published.Value.Members[1]));
        Assert.AreEqual(selected.ETag, (await toolSets.GetExactAsync(owner, ns, selected.Value.Name, default))?.ETag);
        Assert.AreEqual(originalRelay.ETag, (await ReadRelayAsync(relayPublication)).ETag);
        Assert.AreEqual(successorRelay.ETag, (await ReadRelayAsync(relaySuccessor)).ETag);
        Assert.AreEqual(unrelatedPublication.ETag,
            (await toolSets.ListVersionsExactAsync(owner, ns, unrelated.Value.Name, default)).Single().ETag);

        // The untouched route participates in the read set even though the review selects only the relay replacement.
        var staleRequest = request with { TargetVersions = new Dictionary<string, string> { [sourceId] = staleVersion } };
        var staleReview = await PreviewAsync(staleRequest);
        Assert.IsTrue(staleReview.CanExecute, JsonSerializer.Serialize(staleReview.Blockers));
        await resources.PutExactAsync(owner, retainedTool.Value with { Generation = retainedTool.Value.Generation + 1 },
            retainedTool.ETag, false, default);
        var staleConfirmation = new ReconciliationExecutionRequest(Guid.NewGuid(), staleRequest, staleReview.Digest);
        using var staleResponse = await client.PostAsJsonAsync("/api/system-reconciliation/execute", staleConfirmation);
        Assert.AreEqual(HttpStatusCode.Conflict, staleResponse.StatusCode, await staleResponse.Content.ReadAsStringAsync());
        Assert.IsNull(await toolSets.GetVersionExactAsync(owner, ns, selected.Value.Name, staleVersion, default));

        async Task<ToolDefinitionVersionResource> PublishReviewedRelayAsync()
        {
            var originalPublication = await definitions.GetPublicationAsync(relayPublication.Name, ns, owner, default);
            Assert.IsNotNull(originalPublication);
            var obsoleteReview = await PreviewAsync(relayRequest);
            Assert.IsTrue(obsoleteReview.CanExecute, JsonSerializer.Serialize(obsoleteReview.Blockers));
            Assert.IsFalse(obsoleteReview.GloballyComplete);
            Assert.AreEqual(successorDraft.ETag, (await definitions.GetExactAsync(relayName, ns, owner, default))?.ETag);
            await AssertRelaySuccessorUnpublishedAsync();

            // A new draft generation invalidates the reviewed authoring evidence even when its content is unchanged.
            var refreshedDraft = await definitions.PutAsync(successorDraft.Value, successorDraft.ETag, false, default);
            Assert.AreNotEqual(successorDraft.ETag, refreshedDraft.ETag);
            var obsoleteConfirmation = new ReconciliationExecutionRequest(Guid.NewGuid(), relayRequest, obsoleteReview.Digest);
            using var refused = await client.PostAsJsonAsync("/api/system-reconciliation/execute", obsoleteConfirmation);
            Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode, await refused.Content.ReadAsStringAsync());
            await AssertRelaySuccessorUnpublishedAsync();

            var reviewed = await PreviewAsync(relayRequest);
            Assert.IsTrue(reviewed.CanExecute, JsonSerializer.Serialize(reviewed.Blockers));
            Assert.AreNotEqual(obsoleteReview.Digest, reviewed.Digest);
            var relayStep = reviewed.Steps.Single();
            Assert.AreEqual(relayId, relayStep.Consumer);
            Assert.AreEqual("publish", relayStep.Action);
            Assert.AreEqual("ready", relayStep.Status);
            Assert.AreEqual(targetVersion, relayStep.ProposedVersion);
            await AssertRelaySuccessorUnpublishedAsync();

            var relayConfirmation = new ReconciliationExecutionRequest(Guid.NewGuid(), relayRequest, reviewed.Digest);
            using var relayResponse = await client.PostAsJsonAsync("/api/system-reconciliation/execute", relayConfirmation);
            var outcome = await ReadResultAsync<ReconciliationExecutionResult>(relayResponse);
            Assert.AreEqual(relayConfirmation.OperationId, outcome.OperationId);
            Assert.AreEqual("completed", outcome.Status, JsonSerializer.Serialize(outcome.Actions));
            var relayAction = outcome.Actions.Single();
            Assert.AreEqual(new ReconciliationExecutionAction(relayId, "publish", "published", Publication: targetVersion), relayAction);

            var publicationName = ToolDefinitionService.VersionName(relayName, targetVersion);
            var publication = await definitions.GetPublicationAsync(publicationName, ns, owner, default);
            Assert.IsNotNull(publication);
            Assert.AreEqual(refreshedDraft.Value.Uid, publication.Value.DefinitionUid);
            Assert.AreNotEqual(originalPublication.Value.Uid, publication.Value.Uid);
            Assert.IsNotNull(publication.Value.Source);
            Assert.AreEqual(currentTool.Value.Uid, publication.Value.Source.Tool.Uid);
            Assert.AreEqual(currentTool.Value.Generation, publication.Value.Source.Tool.Generation);
            Assert.AreEqual(sourceProvider.Value.Uid, publication.Value.Source.Provider.Uid);
            Assert.AreEqual(sourceProvider.Value.Generation, publication.Value.Source.Provider.Generation);
            var materialized = await ReadRelayAsync(publication.Value);
            Assert.AreEqual(targetVersion, materialized.Value.Definition.Version);
            Assert.AreEqual(publication.Value.Uid, materialized.Value.Definition.Metadata["agentstration.toolPublicationUid"].GetGuid());
            Assert.AreEqual(refreshedDraft.Value.Uid, materialized.Value.Definition.Metadata["agentstration.toolDefinitionUid"].GetGuid());

            using var relayReplayResponse = await client.PostAsJsonAsync("/api/system-reconciliation/execute", relayConfirmation);
            var relayReplay = await ReadResultAsync<ReconciliationExecutionResult>(relayReplayResponse);
            Assert.AreEqual(outcome.OperationId, relayReplay.OperationId);
            Assert.AreEqual(outcome.Status, relayReplay.Status);
            Assert.AreEqual(relayAction, relayReplay.Actions.Single());
            Assert.AreEqual(publication.ETag, (await definitions.GetPublicationAsync(publicationName, ns, owner, default))?.ETag);
            Assert.AreEqual(materialized.ETag, (await ReadRelayAsync(publication.Value)).ETag);
            Assert.HasCount(2, await definitions.ListVersionsAsync(relayName, ns, owner, default));
            Assert.AreEqual(refreshedDraft.ETag, (await definitions.GetExactAsync(relayName, ns, owner, default))?.ETag);
            Assert.AreEqual(originalPublication.ETag,
                (await definitions.GetPublicationAsync(relayPublication.Name, ns, owner, default))?.ETag);
            Assert.AreEqual(originalRelay.ETag, (await ReadRelayAsync(relayPublication)).ETag);
            Assert.AreEqual(selected.ETag, (await toolSets.GetExactAsync(owner, ns, selected.Value.Name, default))?.ETag);
            Assert.AreEqual(original.ETag, (await toolSets.ListVersionsExactAsync(owner, ns, selected.Value.Name, default)).Single().ETag);
            return publication.Value;
        }

        async Task AssertRelaySuccessorUnpublishedAsync()
        {
            var publicationName = ToolDefinitionService.VersionName(relayName, targetVersion);
            Assert.IsNull(await definitions.GetPublicationAsync(publicationName, ns, owner, default));
            Assert.IsNull(await resources.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(owner, ns, ToolResourceKinds.Tool,
                AgentstrationToolProvider.ToolResourceName(publicationName)), default));
        }

        Task<StoredResource<ToolResource>> CreateSourceToolAsync(string name) => resources.PutExactAsync(owner, new ToolResource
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

        Task<StoredResource<ToolSetResource>> CreateToolSetAsync(string name) => toolSets.CreateAsync(new ToolSetResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolSet,
            ScopeRef = owner,
            Metadata = new() { Name = name, Namespace = ns },
            Definition = new()
            {
                DisplayName = name,
                Version = sourceVersion,
                Members =
                [
                    new() { Tool = new(originalRelay.Value.Name, owner, ns), Capability = "read", Route = "selected" },
                    new() { Tool = new(retainedTool.Value.Name, owner, ns), Capability = "read", Route = "retained" }
                ]
            }
        }, default);

        async Task<StoredResource<ToolResource>> ReadRelayAsync(ToolDefinitionVersionResource publication)
        {
            var stored = await resources.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(owner, ns, ToolResourceKinds.Tool,
                AgentstrationToolProvider.ToolResourceName(publication.Name)), default);
            Assert.IsNotNull(stored);
            return stored;
        }

        async Task<ReconciliationPreview> PreviewAsync(ReconciliationPreviewRequest previewRequest)
        {
            using var response = await client.PostAsJsonAsync("/api/system-reconciliation/preview", previewRequest);
            return await ReadResultAsync<ReconciliationPreview>(response);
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
