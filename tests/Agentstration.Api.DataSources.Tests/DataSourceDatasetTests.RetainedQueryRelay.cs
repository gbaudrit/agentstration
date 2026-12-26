using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Runtime.Core;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow("none")]
    [DataRow("relay")]
    [DataRow("query")]
    [DataRow("token")]
    public async Task RetainedQueryContributionRevalidatesItsRights(string withdrawal)
    {
        var resumeRun = withdrawal != "none";
        var withdrawQueryUse = withdrawal == "query";
        var revokeToken = withdrawal == "token";
        var inheritedQuery = withdrawQueryUse || revokeToken;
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

            var userContext = await GetBootstrapContextAsync(factory);
            var workspace = ResourceScopeRef.Workspace(userContext.WorkspaceId);
            var consumer = inheritedQuery ? workspace : Owner;
            var policies = factory.Services.GetRequiredService<IResourceAccessPolicyService>();
            var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
            var queryIdentity = new ResourceAccessIdentity(draft.Value.Uid, Owner, ns, draft.Value.Kind);
            var inheritedUse = new[] { new ResourceAccessGrant(workspace, [ResourceAccessAction.Discover, ResourceAccessAction.Use]) };
            string? queryGrantETag = null;
            Guid? tokenId = null;
            RuntimeRun? suspended = null;
            RuntimeWorkerAssignment? prepared = null;

            async Task<string> GrantUseAsync(ResourceAccessIdentity identity)
            {
                var policy = await policies.GetAsync(identity.Uid, ct);
                var otherGrants = policy?.Policy.Grants.Where(grant => grant.TargetScopeRef != workspace) ?? [];
                return (await policies.PutAsync(new(identity, [.. otherGrants, .. inheritedUse]), policy?.ETag, ct)).ETag;
            }

            var assignments = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
            var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
            if (resumeRun)
            {
                var approvalTool = await tools.PublishAsync(reference, new("approval-titles", "Review titles", "1.0.0", RequiresApproval: true), ct);
                if (inheritedQuery)
                {
                    var protectedRelay = (await resources.GetExactAsync<ToolResource>(
                        new(Owner, approvalTool.Namespace!.Value, ToolResourceKinds.Tool, approvalTool.Name), ct))!.Value;
                    var providerRef = tool.Definition.Provider!;
                    var provider = (await resources.GetExactAsync<ToolProviderResource>(
                        new(providerRef.ScopeRef!.Value, providerRef.Namespace!.Value, ToolResourceKinds.ToolProvider, providerRef.Name), ct))!.Value;
                    var protectedPublication = (await definitions.GetPublicationAsync(protectedRelay.Definition.ExternalId!, ns, Owner, ct))!.Value;
                    var modelProfile = (await resources.GetExactAsync<ModelProfileResource>(
                        new(Owner, ResourceNamespace.Default, ModelResourceKinds.ModelProfile, "reasoning-default"), ct))!.Value;
                    var runtimeProfile = (await resources.GetExactAsync<RuntimeProfileResource>(
                        new(Owner, ResourceNamespace.Default, RuntimeProfileResourceKinds.RuntimeProfile, "maf-builtin"), ct))!.Value;
                    foreach (var resource in new Resource[] { source, tool, protectedRelay, provider, publication, protectedPublication, modelProfile, runtimeProfile })
                        await GrantUseAsync(new(resource.Uid, resource.ScopeRef!.Value, resource.Namespace, resource.Kind));
                    queryGrantETag = await GrantUseAsync(queryIdentity);
                    SelectConsoleContext(client, workspace);
                }
                using var consumerContext = inheritedQuery ? scopes.Push(userContext) : null;
                var operation = new StoreOperationRequirement("query");
                var knowledge = factory.Services.GetRequiredService<KnowledgeDefinitionService>();
                var definitionResource = await knowledge.CreateAsync(new("titles", new("Titles",
                    [new("reference", "Reference title", true, new([operation])),
                     new("approval", "Approved title", true, new([operation]))]), consumer), ct);
                var version = (await knowledge.PublishAsync(new(consumer, definitionResource.Value.Namespace,
                    KnowledgeKinds.Knowledge, definitionResource.Value.Name), "1.0.0", definitionResource.ETag, ct)).Value;
                var sourceEvidence = new KnowledgeDataSourceReference(new(Owner, source.Namespace, source.Kind, source.Name), source.Uid, source.Generation);
                var binding = await factory.Services.GetRequiredService<KnowledgeBindingService>().CreateAsync(new("title-context",
                    new(KnowledgeDefinitionService.Reference(version), new(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.None),
                        [new(version.Units[0].Uid, [operation], DataSource: sourceEvidence, PublishedQueryTool: independent),
                         new(version.Units[1].Uid, [operation], DataSource: sourceEvidence, PublishedQueryTool: approvalTool)]), consumer), ct);
                var providers = factory.Services.GetRequiredService<KnowledgeContextProviderService>();
                var bindingAddress = new ScopedResourceAddress(consumer, binding.Value.Namespace, KnowledgeKinds.Binding, binding.Value.Name);
                KnowledgeContextProviderPublication? first = null;
                if (!inheritedQuery)
                {
                    first = await providers.PublishAsync(bindingAddress, new("reference", version.Units[0].Uid, operation, Empty, "", 4096), binding.ETag, ct);
                    binding = await factory.Services.GetRequiredService<KnowledgeBindingService>().GetAsync(bindingAddress, ct);
                }
                var approval = await providers.PublishAsync(bindingAddress, new("approval", version.Units[1].Uid, operation, Empty, "", 4096), binding.ETag, ct);
                var agents = factory.Services.GetRequiredService<AgentManagementService>();
                var agent = await agents.PutAgentAsync(new()
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = AgentResourceKinds.Agent,
                    ScopeRef = consumer,
                    Metadata = new() { Name = "title-reader" },
                    Definition = new()
                    {
                        DisplayName = "Title reader",
                        Instructions = "Summarize the supplied titles.",
                        ModelProfile = new("reasoning-default", Owner),
                        RuntimeProfile = new("maf-builtin", Owner),
                        Knowledge = [new("titles", true, new(bindingAddress, binding.Value.Uid),
                            ContextProviders: first is null ? [approval.Digest] : [first.Digest, approval.Digest])]
                    }
                }, null, true, ct);
                await agents.EnsureExecutionRevisionAsync(agent.Value.Namespace, agent.Value.Name, consumer, agent.Value.Generation, ct);
                var agentReference = new RuntimeAgentReference(agent.Value.Name, agent.Value.Generation)
                { ScopeRef = consumer, ResourceUid = agent.Value.Uid };
                var runInput = new RuntimeRunInput { Messages = [new(RuntimeMessageRole.User, "Summarize.\nCase: capacity")] };
                if (revokeToken)
                {
                    // A read/execute PAT uses the existing shared instance without provisioning it.
                    _ = await factory.Services.GetRequiredService<KnowledgeInstanceService>()
                        .ResolveManualAsync(bindingAddress, null, false, ct);
                    var expiresAt = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(1);
                    var token = await factory.Services.GetRequiredService<PersonalAccessTokenService>().CreateAsync(
                        new("Deferred Query", userContext.WorkspaceId,
                            [AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.RunsRead, AuthorizationPermissions.RunsExecute], expiresAt), ct);
                    tokenId = token.Metadata.Id;
                    var delegated = new RuntimeRunScope(userContext.TenantId, new(userContext.WorkspaceId), userContext.PrincipalId)
                    {
                        Delegation = new(token.Metadata.Id, userContext.WorkspaceId, [.. token.Metadata.Permissions])
                    };
                    suspended = (await factory.Services.GetRequiredService<RuntimeRunService>().CreateAsync(delegated,
                        agentReference, runInput, new(), RuntimeRunOrigin.Api, userContext.PrincipalId.ToString("D"), ct)).Value;
                }
                else
                {
                    using var response = await client.PostAsJsonAsync("/api/runtime/runs", new CreateRuntimeRunRequest
                    {
                        Agent = agentReference,
                        ExecutionScopeRef = consumer,
                        Input = runInput
                    }, ct);
                    Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
                    suspended = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
                }
                while (true)
                {
                    prepared = (await assignments.GetByTargetExactAsync(suspended.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun,
                        suspended.Id, ct))?.Value;
                    if (prepared?.State is RuntimeAssignmentState.Failed or RuntimeAssignmentState.Succeeded)
                        Assert.Fail(prepared.CurrentAttempt?.ErrorMessage ?? prepared.State.ToString());
                    if (prepared?.DeferredBatch is { } batch && batch.Next?.Approval is { Decision: null } && batch.Next.ProtectedResult is null)
                    {
                        Assert.HasCount(inheritedQuery ? 1 : 2, batch.Calls);
                        if (!inheritedQuery)
                        {
                            Assert.IsNull(batch.Calls[0].OutcomeCode);
                            Assert.IsNotNull(batch.Calls[0].ProtectedResult);
                        }
                        break;
                    }
                    await Task.Delay(25, ct);
                }
                Assert.IsEmpty(prepared.Turns);
                await worker!.DisposeAsync();
                worker = null;
            }

            if (withdrawQueryUse)
            {
                _ = await policies.PutAsync(new(queryIdentity, [new(workspace, [ResourceAccessAction.Discover])]), queryGrantETag, ct);
                Assert.IsTrue((await policies.EvaluateAsync(new(tool.Uid, Owner, tool.Namespace, tool.Kind), workspace, ResourceAccessAction.Use, ct)).Allowed);
                Assert.IsNotNull(await definitions.GetInvocationAsync(publicationName, ns, ct, Owner));
                using var asWorkspace = scopes.Push(userContext);
                var denied = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => tools.ValidateRetainedUseAsync(tool, source, ct));
                Assert.AreEqual("data_source_query_access_denied", denied.Code);
            }
            else if (tokenId is { } token)
            {
                using var asWorkspace = scopes.Push(userContext);
                Assert.IsTrue(await factory.Services.GetRequiredService<PersonalAccessTokenService>().RevokeCurrentAsync(token, ct));
            }
            else
            {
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
            }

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
            Assert.AreEqual(revokeToken ? "runtime_run_authorization_denied" : "required_context_unavailable", final.Attempts[1].ErrorCode);
            Assert.IsEmpty(final.Turns);
            if (inheritedQuery)
            {
                Assert.IsTrue(final.DeferredBatch!.Calls.All(call => call.OutcomeCode is not null));
                using var asWorkspace = scopes.Push(userContext);
                Assert.IsEmpty(await factory.Services.GetRequiredService<DataSourceAcquisitionService>()
                    .ListAsync(source.Namespace, source.Name, Owner, ct));
            }
            model.Verify(value => value.ResolveAsync(It.IsAny<ResourceScopeRef>(), It.IsAny<ResourceNamespace>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }
    }
}
