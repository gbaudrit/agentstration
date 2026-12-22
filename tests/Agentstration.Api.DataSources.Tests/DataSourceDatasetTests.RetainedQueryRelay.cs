using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RetainedQueryContributionRequiresTheIndependentRelayOwner(bool resumeRun)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        using var probe = new DeferredKnowledgeProbe();
        var model = new Mock<IChatClientResolver>();
        model.Setup(value => value.ResolveAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<ResourceNamespace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(probe);
        await using var factory = DeferredKnowledgeFactory(probe, null, null, model.Object);
        AwpTestWorker? worker = await AwpTestWorker.StartAsync(factory);
        try
        {
            await VerifyRetainedQueryRelayAsync();
        }
        finally
        {
            if (worker is not null) await worker.DisposeAsync();
        }

        async Task VerifyRetainedQueryRelayAsync()
        {
            var schema = StructuredStorageFixture.Json("""
                {"type":"array","items":{"type":"object","properties":{
                   "title":{"type":"string"},"score":{"type":"integer"},"privateNote":{"type":"string"}
                },"required":["title","score","privateNote"]}}
                """);
            var records = StructuredStorageFixture.Json("""
                [{"title":"First","score":1,"privateNote":"a"},{"title":"Second","score":2,"privateNote":"b"}]
                """);
            var fixture = await PrepareAsync(factory.Services, emptyInput: true, operationResult: records,
                declareAcquisitionOutput: false, operationOutputSchema: schema);
            using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
            using var client = factory.CreateClient();
            SelectConsoleContext(client, Owner);
            var desired = Source("direct-query-source", fixture, Empty);
            var source = (await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
            {
                Definition = desired.Definition with
                { Dataset = desired.Definition.Dataset! with { Storage = null, Lifecycle = new() { AllowDirect = true } } }
            }, default)).Value;
            var queries = factory.Services.GetRequiredService<DataSourceQueryService>();
            var sourceReference = new ResourceReference(source.Name, Owner, source.Namespace);
            var defaultQuery = await queries.EnsureDefaultAsync(Owner, sourceReference, source.Uid, default);
            Assert.IsNotNull(defaultQuery);
            Assert.AreEqual("get", defaultQuery.Definition.DisplayName);
            Assert.IsTrue(defaultQuery.Definition.Selection.Direct);
            Assert.IsTrue(defaultQuery.Definition.Fields!.All(value => value.Return && value.Filter && value.Sort));

            var definition = defaultQuery.Definition with
            {
                DisplayName = "Titles",
                Fields = [new("title", Filter: true), new("score", Return: false, Sort: true)]
            };
            var draft = await queries.CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = Owner,
                Kind = DataSourceResourceKinds.DataSourceQuery,
                Metadata = new() { Name = "only-titles" },
                Definition = definition
            }, default);
            await queries.PublishAsync(Owner, draft.Value.Namespace, draft.Value.Name, "1.0.0", draft.ETag, default);
            var reference = new DataSourceQueryReference { Query = new("only-titles", Owner, draft.Value.Namespace), QueryUid = draft.Value.Uid };
            var tools = factory.Services.GetRequiredService<DataSourceQueryToolService>();
            var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
            var resources = factory.Services.GetRequiredService<IResourceStore>();
            const string definitionName = "review-seven-titles";
            var independent = await tools.PublishAsync(reference, new(definitionName, "Retained titles", "1.0.0"), default);
            var ns = draft.Value.Namespace;
            var address = new ScopedResourceAddress(Owner, ns, ToolResourceKinds.Tool, independent.Name);
            var tool = (await resources.GetExactAsync<ToolResource>(address, default))!.Value;
            var publicationName = tool.Definition.ExternalId!;
            var publication = (await definitions.GetPublicationAsync(publicationName, ns, Owner, default))!.Value;
            Assert.IsFalse(publication.Metadata.Annotations.ContainsKey("agentstration.io/query-managed"));
            var available = (await tools.ListAsync(Owner, source.Uid, default)).Single(entry => entry.Tool == independent);
            Assert.IsTrue(available.Exposed && !available.Generic && !available.Legacy && available.Acquisition is null);
            var current = (await definitions.GetExactAsync(definitionName, ns, Owner, default))!;
            Assert.AreEqual(current.Value.Uid, publication.DefinitionUid);
            Assert.IsTrue(current.Value.Definition.Enabled);
            var query = await queries.ResolveAsync(reference, default);
            Assert.IsNotNull(await definitions.GetInvocationAsync(publicationName, ns, default, Owner));
            await tools.ValidateRetainedUseAsync(tool, source, default);

            RuntimeRun? suspended = null;
            RuntimeWorkerAssignment? prepared = null;
            var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
            var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
            if (resumeRun)
            {
                var approvalTool = await tools.PublishAsync(reference, new("approval-titles", "Review titles", "1.0.0", RequiresApproval: true), ct);
                var operation = new StoreOperationRequirement("query");
                var knowledge = factory.Services.GetRequiredService<KnowledgeDefinitionService>();
                var definitionResource = await knowledge.CreateAsync(new("titles", new("Titles",
                    [new("reference", "Reference title", true, new([operation])),
                     new("approval", "Approved title", true, new([operation]))]), Owner), ct);
                var version = (await knowledge.PublishAsync(new(Owner, definitionResource.Value.Namespace,
                    KnowledgeKinds.Knowledge, definitionResource.Value.Name), "1.0.0", definitionResource.ETag, ct)).Value;
                var sourceEvidence = new KnowledgeDataSourceReference(new(Owner, source.Namespace, source.Kind, source.Name), source.Uid, source.Generation);
                var binding = await factory.Services.GetRequiredService<KnowledgeBindingService>().CreateAsync(new("title-context",
                    new(KnowledgeDefinitionService.Reference(version), new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None),
                        [new(version.Units[0].Uid, [operation], DataSource: sourceEvidence, PublishedQueryTool: independent),
                         new(version.Units[1].Uid, [operation], DataSource: sourceEvidence, PublishedQueryTool: approvalTool)]), Owner), ct);
                var providers = factory.Services.GetRequiredService<KnowledgeContextProviderService>();
                var bindingAddress = new ScopedResourceAddress(Owner, binding.Value.Namespace, KnowledgeKinds.Binding, binding.Value.Name);
                var first = await providers.PublishAsync(bindingAddress, new("reference", version.Units[0].Uid, operation, Empty, "", 4096), binding.ETag, ct);
                binding = await factory.Services.GetRequiredService<KnowledgeBindingService>().GetAsync(bindingAddress, ct);
                var approval = await providers.PublishAsync(bindingAddress, new("approval", version.Units[1].Uid, operation, Empty, "", 4096), binding.ETag, ct);
                var agents = factory.Services.GetRequiredService<AgentManagementService>();
                var agent = await agents.PutAgentAsync(new()
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = AgentResourceKinds.Agent,
                    ScopeRef = Owner,
                    Metadata = new() { Name = "title-reader" },
                    Definition = new()
                    {
                        DisplayName = "Title reader",
                        Instructions = "Summarize the supplied titles.",
                        ModelProfile = new("reasoning-default", Owner),
                        RuntimeProfile = new("maf-builtin", Owner),
                        Knowledge = [new("titles", true, new(bindingAddress, binding.Value.Uid), ContextProviders: [first.Digest, approval.Digest])]
                    }
                }, null, true, ct);
                using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
                {
                    Agent = new(agent.Value.Name, agent.Value.Generation) { ScopeRef = Owner, ResourceUid = agent.Value.Uid },
                    ExecutionScopeRef = Owner,
                    Input = new() { Messages = [new(RuntimeMessageRole.User, "Summarize.\nCase: capacity")] }
                }, ct);
                Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
                suspended = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
                while (true)
                {
                    prepared = (await assignments.GetByTargetExactAsync(suspended.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun,
                        suspended.Id, ct))?.Value;
                    if (prepared?.State is RuntimeAssignmentState.Failed or RuntimeAssignmentState.Succeeded)
                        Assert.Fail(prepared.CurrentAttempt?.ErrorMessage ?? prepared.State.ToString());
                    if (prepared?.DeferredBatch is { Calls.Count: 2 } batch && batch.Calls[0].ProtectedResult is not null)
                    {
                        Assert.IsNull(batch.Calls[0].OutcomeCode);
                        Assert.IsNotNull(batch.Calls[1].Approval);
                        Assert.IsNull(batch.Calls[1].ProtectedResult);
                        break;
                    }
                    await Task.Delay(25, ct);
                }
                Assert.IsEmpty(prepared.Turns);
                await worker!.DisposeAsync();
                worker = null;
            }

            var disabled = await definitions.SetEnabledAsync(Owner, definitionName, ns, false, current.ETag, default);
            Assert.IsFalse(disabled.Value.Definition.Enabled);
            Assert.AreEqual(current.Value.Uid, disabled.Value.Uid);
            var unchanged = await queries.ResolveAsync(reference, query.ContractDigest, default);
            Assert.AreEqual(query.Uid, unchanged.Uid);
            Assert.AreEqual(query.ContractDigest, unchanged.ContractDigest);
            var retained = (await resources.GetExactAsync<ToolResource>(address, default))!.Value;
            Assert.AreEqual(tool.Uid, retained.Uid);
            Assert.AreEqual(tool.Generation, retained.Generation);
            Assert.IsTrue(retained.Definition.Enabled);
            var stillPublished = (await definitions.GetPublicationAsync(publicationName, ns, Owner, default))!.Value;
            Assert.AreEqual(publication.Uid, stillPublished.Uid);
            var refusal = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() =>
                definitions.GetInvocationAsync(publicationName, ns, default, Owner));
            Assert.AreEqual("tool_definition_disabled", refusal.Code);
            var unavailable = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
                tools.ValidateRetainedUseAsync(retained, source, default));
            Assert.AreEqual("data_source_query_unavailable", unavailable.Code);

            if (suspended is null) return;
            var inputsUri = $"/api/runtime/runs/{suspended.Id}/inputs";
            var input = (await client.GetFromJsonAsync<RuntimeToolApprovalInput[]>(inputsUri, ct))!.Single();
            using var approvalResponse = await client.PostAsJsonAsync($"{inputsUri}/{input.Id}/response", new { value = true }, ct);
            Assert.AreEqual(HttpStatusCode.Accepted, approvalResponse.StatusCode, await approvalResponse.Content.ReadAsStringAsync(ct));
            await using var resumedWorker = await AwpTestWorker.StartAsync(factory);
            RuntimeRun resumed;
            do
            {
                await Task.Delay(25, ct);
                resumed = (await runs.GetExactAsync(suspended.ExecutionScopeRef, suspended.Id, ct))!.Value;
            } while (!resumed.Status.State.IsTerminal());

            Assert.AreEqual(RuntimeRunState.Failed, resumed.Status.State, JsonSerializer.Serialize(resumed.Status));
            var final = (await assignments.GetByTargetExactAsync(resumed.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, resumed.Id, ct))!.Value;
            Assert.HasCount(2, final.Attempts);
            Assert.AreNotEqual(prepared!.Attempts[0].WorkerId, final.Attempts[1].WorkerId);
            Assert.AreEqual("required_context_unavailable", final.Attempts[1].ErrorCode);
            Assert.IsEmpty(final.Turns);
            model.Verify(value => value.ResolveAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<ResourceNamespace>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }
    }
}
