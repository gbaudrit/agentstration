using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Stores;
using Agentstration.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    private static async Task VerifyNantesCorpusPublicationAsync(IServiceProvider services, HttpClient client,
        RequestContext context, NantesClassifierFixture model, DataSourceAcquisitionResource news,
        DataSourceAcquisitionResource alerts, int newsCount, int alertCount, PublicationClock clock, CancellationToken ct)
    {
        const string name = "nantes-classified-records";
        var count = newsCount + alertCount;
        var documents = services.GetRequiredService<DataSourceDocumentAccessService>();
        var originals = new Dictionary<(string Source, string Id), (string Revision, JsonElement Value)>();
        await ReadOriginalsAsync(news, "actualites", newsCount);
        await ReadOriginalsAsync(alerts, "alertes", alertCount);

        async Task ReadOriginalsAsync(DataSourceAcquisitionResource acquisition, string source, int size)
        {
            var selection = (await documents.DescribeAsync(acquisition.Namespace, acquisition.Name, ct)).Selection;
            var page = await documents.QueryAsync(selection, new() { Profile = selection.Contract.Profile, PageSize = size, Query = Empty }, ct);
            Assert.HasCount(size, page.Page.Documents);
            foreach (var document in page.Page.Documents)
                originals.Add((source, document.Id), (document.Revision, document.Value.Clone()));
        }

        var scopes = services.GetRequiredService<IRequestContextScopeFactory>();
        var projections = services.GetRequiredService<KnowledgeProjectionService>();
        var stores = services.GetRequiredService<StoreService>();
        var interrupted = services.GetRequiredService<SealedOutputInterruption>();
        using var admission = await client.PostAsJsonAsync($"/api/projections/{name}/runs?scopeRef=%2Finstance",
            new StartKnowledgeProjectionRequest
            {
                IdempotencyKey = "nantes-publication-replay",
                AcquisitionIds = new Dictionary<string, string> { ["news"] = news.Name, ["alerts"] = alerts.Name }
            }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, admission.StatusCode, await admission.Content.ReadAsStringAsync(ct));
        var accepted = (await admission.Content.ReadFromJsonAsync<KnowledgeProjectionResource>(ct))!;
        var projectionUrl = admission.Headers.Location!;
        var newer = await AcquireAsync(client, news.DataSourceName);
        Assert.AreNotEqual(news.Uid, newer.Uid);
        var previousCalls = model.Inputs.Count;
        using (scopes.PushSystem()) await projections.RecoverPendingAsync(ct);
        var checkpoint = (await client.GetFromJsonAsync<KnowledgeProjectionResource>(projectionUrl, ct))!;
        if (interrupted.SealedContent is null)
        {
            var runs = services.GetRequiredService<IFlowRepository>();
            var flow = await runs.GetRunExactAsync(accepted.ScopeRef!.Value, checkpoint.ProjectionFlowRunId, ct);
            var childId = flow?.Value.Steps.SingleOrDefault(step => step.StepName == "classify")?.ChildFlowRunId;
            var child = childId is null ? null : await runs.GetRunExactAsync(accepted.ScopeRef.Value, childId, ct);
            Assert.Fail($"{checkpoint.State}: {checkpoint.ErrorCode} {checkpoint.ErrorMessage} "
                + JsonSerializer.Serialize(new
                {
                    Steps = flow?.Value.Steps.Select(step => new { step.StepName, step.Status, step.Error }),
                    Child = child?.Value.Steps.Select(step => new { step.StepName, step.Status, step.Error })
                }));
        }
        Assert.AreEqual(previousCalls + count, model.Inputs.Count, "Every record must be classified before sealing.");
        var unpublished = await stores.GetAsync(Owner, ResourceNamespace.Default, name, ct);
        Assert.IsNull(unpublished.Value.Producers.Single().Publication);
        Assert.IsNotNull(checkpoint.WriteNotAfter);
        clock.Advance(checkpoint.WriteNotAfter.Value - clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        Assert.IsTrue(clock.GetUtcNow() > checkpoint.WriteNotAfter);

        using (scopes.PushSystem()) await projections.RecoverPendingAsync(ct);
        var completed = (await client.GetFromJsonAsync<KnowledgeProjectionResource>(projectionUrl, ct))!;
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, completed.State, $"{completed.ErrorCode} {completed.ErrorMessage}");
        Assert.AreEqual(accepted.Uid, completed.Uid);
        Assert.AreEqual(checkpoint.WriteNotAfter, completed.WriteNotAfter);
        Assert.IsFalse(completed.ProducerPublicationPending);
        Assert.AreEqual(previousCalls + count, model.Inputs.Count, "Publication recovery must not rerun Agent invocations.");
        Assert.AreEqual(1, model.Corrections);
        CollectionAssert.AreEquivalent(new[] { news.Uid, alerts.Uid }, completed.Inputs.Select(input => input.AcquisitionUid).ToArray());

        var stored = (await stores.GetAsync(Owner, ResourceNamespace.Default, name, ct)).Value;
        var receipt = stored.Producers.Single().Publication;
        Assert.IsNotNull(receipt);
        Assert.AreEqual(completed.Uid, receipt.ExecutionUid);
        Assert.IsEmpty(receipt.AdditionalReceipts);
        var sealedArtifact = interrupted.SealedContent.Single(artifact => !artifact.BorrowedPublication).Content!.Store!;
        Assert.AreEqual(sealedArtifact.PublicationId, receipt.Reference);
        Assert.AreEqual(sealedArtifact.PublicationDigest, receipt.Digest);

        // Try to replace the corpus with a new acquisition and an invalid classifier response.
        // The Reader below must still get every document from the previously promoted receipt.
        model.RejectedTitle = "Item 0";
        using var rejected = await client.PostAsJsonAsync($"/api/projections/{name}/runs?scopeRef=%2Finstance",
            new StartKnowledgeProjectionRequest
            {
                IdempotencyKey = "nantes-invalid-classification",
                AcquisitionIds = new Dictionary<string, string> { ["news"] = newer.Name, ["alerts"] = alerts.Name }
            }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, rejected.StatusCode, await rejected.Content.ReadAsStringAsync(ct));
        using (scopes.PushSystem()) await projections.RecoverPendingAsync(ct);
        var failed = (await client.GetFromJsonAsync<KnowledgeProjectionResource>(rejected.Headers.Location, ct))!;
        Assert.AreEqual(KnowledgeProjectionState.Failed, failed.State, $"{failed.ErrorCode} {failed.ErrorMessage}");
        Assert.AreEqual(KnowledgeProjectionStage.Projection, failed.FailureStage);
        Assert.IsNull(failed.SnapshotName);
        Assert.AreEqual(6, model.RejectedResponses, "One invalid candidate and all five corrections must fail before promotion.");
        Assert.IsTrue(failed.Inputs.Any(input => input.AcquisitionUid == newer.Uid));
        var retained = (await stores.GetAsync(Owner, ResourceNamespace.Default, name, ct)).Value.Producers.Single().Publication;
        Assert.IsNotNull(retained);
        Assert.AreEqual(receipt.ExecutionUid, retained.ExecutionUid);
        Assert.AreEqual(receipt.Reference, retained.Reference);
        Assert.AreEqual(receipt.Digest, retained.Digest);
        model.RejectedTitle = null;
        var callsBeforeReading = model.Inputs.Count;

        var corpusAgent = (await client.GetFromJsonAsync<AgentResource>("/api/agents/nantes-corpus-classe?scopeRef=%2Finstance", ct))!;
        using var question = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
        {
            Agent = new(corpusAgent.Name, corpusAgent.Generation) { ScopeRef = Owner, ResourceUid = corpusAgent.Uid },
            ExecutionScopeRef = Owner,
            Execution = new() { Streaming = RuntimeStreamingMode.Disabled },
            Input = new() { Messages = [new(RuntimeMessageRole.User, "Quels contenus ont été classés ?")] }
        }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, question.StatusCode, await question.Content.ReadAsStringAsync(ct));
        var run = (await question.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
        var runtimeRuns = services.GetRequiredService<IRuntimeRunStore>();
        while (!run.Status.State.IsTerminal())
        {
            await Task.Delay(35, ct);
            run = (await runtimeRuns.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
        }
        Assert.AreEqual(RuntimeRunState.Succeeded, run.Status.State, JsonSerializer.Serialize(run.Status));
        Assert.AreEqual("nantes_corpus_query", run.Status.ToolCalls.Single().Name);
        Assert.AreEqual(callsBeforeReading, model.Inputs.Count, "Reading the published corpus must not reclassify its items.");
        var published = completed.Manifest!.Artifacts.Single(artifact => artifact.Kind == KnowledgeArtifactKind.Inline);
        using var manifest = JsonDocument.Parse(Convert.FromBase64String(published.ContentBase64!));
        Assert.AreEqual(JsonValueKind.Object, model.CorpusResult.ValueKind, model.CorpusResult.ToString());
        var returned = model.CorpusResult.GetProperty("documents").EnumerateArray().ToArray();
        Assert.HasCount(count, returned);
        Assert.AreEqual(count, returned.Select(row => row.GetProperty("Id").GetGuid()).Distinct().Count());
        var key = (JsonElement row) => row.GetProperty("provenance").GetProperty("classifierRunId").GetString();
        var expected = manifest.RootElement.EnumerateArray().OrderBy(key, StringComparer.Ordinal).ToArray();
        Assert.HasCount(count, expected);
        Assert.IsTrue(returned.All(row => !string.IsNullOrWhiteSpace(key(row))));
        Assert.AreEqual(count, returned.Select(key).Distinct(StringComparer.Ordinal).Count());
        foreach (var (left, right) in expected.Zip(returned.OrderBy(key, StringComparer.Ordinal)))
        {
            var businessRecord = JsonSerializer.SerializeToElement(right.EnumerateObject()
                .Where(field => field.Name != "Id").ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal));
            Assert.IsTrue(JsonElement.DeepEquals(left, businessRecord), $"Validated record {key(left)} differs from the governed read.");
            var unit = right.GetProperty("source").GetString()!;
            var acquisition = unit == "actualites" ? news : alerts;
            var provenance = right.GetProperty("provenance");
            var documentId = provenance.GetProperty("documentId").GetString()!;
            Assert.IsTrue(originals.Remove((unit, documentId), out var original), $"Unexpected or repeated {unit} document {documentId}.");
            Assert.AreEqual(original.Revision, provenance.GetProperty("revision").GetString());
            Assert.IsTrue(JsonElement.DeepEquals(original.Value, right.GetProperty("original")));
            Assert.AreEqual(unit == "actualites" ? "vie-locale" : "mobilite", right.GetProperty("classification").GetProperty("categorie").GetString());
            Assert.AreEqual(acquisition.Name, provenance.GetProperty("acquisitionId").GetString());
            Assert.AreEqual(acquisition.Uid, provenance.GetProperty("acquisitionUid").GetGuid());
            Assert.AreEqual(acquisition.StructuredReceipt!.PublicationId, provenance.GetProperty("publicationId").GetString());
        }
        Assert.IsEmpty(originals);

        var bindingService = services.GetRequiredService<KnowledgeBindingService>();
        var binding = (await bindingService.GetAsync(new(Owner, ResourceNamespace.Default, KnowledgeKinds.Binding, "nantes-metropole-knowledge-local"), ct)).Value;
        var offer = binding.ToolOfferPublications.Single(item => item.Digest == binding.ActiveToolOffer).Operations.Single(item => item.UnitKey == "corpus");
        var operation = offer.Operation;
        var source = offer.Contract.Source;
        var profile = stored.Definition.ProfileVersion!;
        var address = new ScopedResourceAddress(Owner, ResourceNamespace.Default, StoreResourceKinds.Store, name);
        var exposure = new RuntimeBoundToolExposure(StoreResourceKinds.Store, Owner, "projection-witness", "query", "reader",
            binding.Uid, offer.Name, operation.Operation, operation.Profile, operation.ProfileVersion, offer.Contract.MappingDigest,
            new(profile.Address, profile.Uid, profile.Digest),
            new Dictionary<string, RuntimeBoundResourceReference> { ["target"] = new(address, stored.Uid) });
        var call = new ToolExecutionContext
        {
            ScopeRef = Owner,
            RunId = exposure.RunId,
            InvocationId = exposure.InvocationId,
            BoundInvocationId = exposure.InvocationId,
            BoundParticipantId = exposure.ParticipantId,
            BoundExposure = exposure,
            ToolId = source.Address.Name,
            ToolName = exposure.Alias,
            ToolCallId = "query",
            ToolScopeRef = source.Address.ScopeRef,
            ToolNamespace = source.Address.Namespace,
            ToolUid = source.Uid,
            ToolGeneration = source.Generation,
            ToolProviderId = source.Provider.Name,
            ToolProviderScopeRef = source.Provider.ScopeRef,
            ToolProviderNamespace = source.Provider.Namespace,
            ToolProviderUid = source.ProviderUid,
            ToolProviderGeneration = source.ProviderGeneration,
            ExternalToolId = source.ExternalId,
            Arguments = JsonSerializer.SerializeToElement(new { query = Empty, limit = count })
        };
        var deadline = services.GetRequiredService<TimeProvider>().GetUtcNow().AddSeconds(30);
        var invoker = services.GetRequiredService<IRuntimeBoundToolInvoker>();

        var authorized = await invoker.InvokeAsync(call, deadline, ct);
        Assert.HasCount(count, authorized.GetProperty("documents").EnumerateArray().ToArray());

        var otherWorkspace = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        Assert.AreNotEqual(context.WorkspaceId, otherWorkspace.WorkspaceId);
        using var isolated = scopes.Push(otherWorkspace);
        var hidden = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            projections.GetAsync(completed.Name, completed.Namespace, ct));
        Assert.AreEqual("knowledge_projection_not_found", hidden.Code);
        var replay = await Assert.ThrowsExactlyAsync<ToolResolutionException>(() =>
            invoker.InvokeAsync(call with { ScopeRef = ResourceScopeRef.Workspace(otherWorkspace.WorkspaceId) }, deadline, ct));
        Assert.AreEqual("store_tool_binding_invalid", replay.Code);
    }
    private sealed class PublicationClock : TimeProvider
    {
        private long ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + TimeSpan.FromTicks(Interlocked.Read(ref ticks));
        public void Advance(TimeSpan value) => Interlocked.Add(ref ticks, value.Ticks);
    }
}
