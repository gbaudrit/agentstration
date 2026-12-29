using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Tools.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task MixedContributionToolsetPreviewsWithoutPublicationDescribesAndEnforcesIndependentAccess()
    {
        StructuredStorageFixture.RequirePostgreSql();
        var model = new KnowledgeToolsetProbeModel();
        await using var factory = Factory().WithWebHostBuilder(b =>
        {
            b.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" }));
            b.ConfigureServices(services => { services.RemoveAll<IChatClientResolver>(); services.AddSingleton<IChatClientResolver>(model); });
        });
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient(); SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
        var originDefinition = Source("mixed-origin", fixture, JsonSerializer.SerializeToElement(new { dataset = "mixed" }));
        var origin = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            originDefinition with { Definition = originDefinition.Definition with { Description = "Original supplier records" } }, default);
        async Task<KnowledgeDataSourceBinding> Binding(string name, params int[] values)
        {
            var transform = await PublishAsync(factory.Services, "mixed-" + name, KnowledgeFlowContracts.ArtifactTransformation,
                JsonSerializer.SerializeToElement(new
                {
                    artifacts = new[] { new
                    {
                        artifactId = name + "-records",
                        kind = "inline",
                        disposition = "publishable",
                        mediaType = "application/json",
                        recordContract = Agentstration.Schemas.DataContracts.Declared(JsonSerializer.SerializeToElement(new
                        {
                            type = "object",
                            properties = new { status = new { type = "string" }, value = new { type = "integer" } },
                            required = new[] { "status", "value" },
                            additionalProperties = false
                        }), "mixed-records", "application/json"),
                        contentBase64 = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(values.Select(value => new { status = name, value })))
                    } }
                }));
            return new()
            {
                Name = name,
                Description = name == "contracts" ? null : "Business records for " + name,
                RefreshIfNecessary = true,
                MaximumAge = TimeSpan.FromHours(1),
                DataSource = new(origin.Value.Name, Owner),
                TransformationFlow = new() { Name = transform.Flow.Name, ScopeRef = Owner, Version = transform.Version, UseActiveVersion = false }
            };
        }
        var design = await storage.AdoptAsync(factory.Services, Owner, "supplier-space",
            StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""
                {"type":"array","items":{"type":"object","properties":{"status":{"type":"string"},"value":{"type":"integer"}},"required":["status","value"]}}
                """)), ["status", "value"]);
        var sources = factory.Services.GetRequiredService<ProjectionCompositionService>();
        var source = await sources.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.Projection,
            ScopeRef = Owner,
            Metadata = new() { Name = "mixed-knowledge" },
            Definition = new()
            {
                DisplayName = "Supplier knowledge",
                Description = "Contracts, procedures and invoices",
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                StructuredOutput = design,
                DataSources = [await Binding("contracts", 1), await Binding("procedures", 100), await Binding("invoices", 10, 20)]
            }
        }, default);
        _ = await sources.CreateAsync(source.Value with
        {
            Uid = Guid.Empty,
            Metadata = new() { Name = "unassigned-knowledge" },
            Definition = source.Value.Definition with { DisplayName = "Unassigned confidential source" }
        }, default);
        var id = new ProjectionId(source.Value.Name, ScopeRef: Owner);
        var exposures = factory.Services.GetRequiredService<KnowledgeSourceToolExposureService>();
        var access = factory.Services.GetRequiredService<KnowledgeAccessService>();
        var acquisitions = factory.Services.GetRequiredService<DataSourceAcquisitionService>();
        var firstProposal = await exposures.ProposeAsync(id, default);
        Assert.IsTrue(firstProposal.Ready, string.Join("; ", firstProposal.Issues));
        Assert.HasCount(14, firstProposal.Tools); // source describe/status and four independently selected operations per input
        Assert.HasCount(3, firstProposal.Tools.Where(t => t.Operation == KnowledgeSourceOperation.StructuredQuery));
        Assert.IsNull(await exposures.GetAsync(id, default));
        Assert.IsEmpty(await acquisitions.ListAsync(origin.Value.Namespace, origin.Value.Name, Owner, default));
        Assert.IsEmpty(await factory.Services.GetRequiredService<KnowledgeSnapshotService>().ListAsync(id, default));
        Assert.AreEqual(firstProposal.Digest, (await exposures.ProposeAsync(id, default)).Digest);
        var contractsProposal = firstProposal.Tools.First(t => t.Contribution?.BindingName == "contracts");
        Assert.AreEqual("Original supplier records", contractsProposal.BusinessDescription);
        var originUpdated = await factory.Services.GetRequiredService<DataSourceManagementService>().PutAsync(origin.Value.Namespace, origin.Value.Name, Owner,
            origin.Value.Definition with { Description = "Updated supplier records" }, origin.ETag, default);
        Assert.AreEqual(origin.Value.Generation, originUpdated.Value.Generation);
        Assert.AreNotEqual(origin.ETag, originUpdated.ETag);
        var editorial = await sources.PutAsync(id, source.Value.Definition with { Description = "Updated business purpose" }, source.ETag, default);
        Assert.AreEqual(source.Value.Generation, editorial.Value.Generation);
        var editorialProposal = await exposures.ProposeAsync(id, default);
        Assert.AreEqual(firstProposal.Digest, editorialProposal.Digest);
        Assert.AreEqual(contractsProposal.ContractDigest, editorialProposal.Tools.First(t => t.Route == contractsProposal.Route).ContractDigest);
        var changed = await sources.PutAsync(id, editorial.Value.Definition with
        { DataSources = editorial.Value.Definition.DataSources.Select(binding => binding with { MaximumAge = TimeSpan.FromHours(2) }).ToArray() }, editorial.ETag, default);
        using var stale = await client.PostAsJsonAsync($"/api/projections/{id.Value}/tool-exposure?scopeRef=/instance",
            new PublishKnowledgeSourceToolExposureRequest { ProposalDigest = firstProposal.Digest });
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode, await stale.Content.ReadAsStringAsync());
        var proposal = await exposures.ProposeAsync(id, default);
        var exposure = await exposures.PublishAsync(id, "1.0.0", false, default, proposal.Digest);
        Assert.HasCount(14, exposure.Value.Operations);
        var describedTool = exposure.Value.Operations.Single(t => t.Operation == KnowledgeSourceOperation.Describe && t.Proposal!.Contribution is null).Tool;
        var probeAgents = new Dictionary<string, AgentResource>(StringComparer.Ordinal);
        async Task<JsonElement> Run(ResourceReference tool, object request)
        {
            var operation = exposure.Value.Operations.Single(value => value.Tool == tool).Operation;
            if (operation is KnowledgeSourceOperation.Read or KnowledgeSourceOperation.SearchRegex or KnowledgeSourceOperation.StructuredQuery)
            {
                if (!probeAgents.TryGetValue(tool.Name, out var agent))
                {
                    agent = await CreateDeferredKnowledgeAgentAsync(factory.Services, $"mixed-content-probe-{probeAgents.Count}", [tool], default);
                    probeAgents.Add(tool.Name, agent);
                }
                var input = "Invoke the assigned Tool.\n" + KnowledgeToolsetProbeModel.ContentProbePrefix + JsonSerializer.Serialize(request);
                var run = await RunKnowledgeAgentAsync(factory, agent, input, Owner);
                var assignment = (await factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>()
                    .GetByTargetExactAsync(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun, run.Id, default))!.Value;
                Assert.HasCount(2, assignment.Attempts);
                Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, assignment.Attempts[0].State);
                Assert.IsNotNull(assignment.DeferredBatch);
                Assert.AreEqual("content-probe", assignment.DeferredBatch.Calls.Single().CallId);
                return JsonSerializer.Deserialize<JsonElement>(run.Status.Response!);
            }
            using var response = await client.PostAsJsonAsync($"/api/tools/{tool.Name}/run?scopeRef=/instance",
                new RunToolRequest(JsonSerializer.SerializeToElement(request), ToolRunMode.Execute));
            Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var result = (await response.Content.ReadFromJsonAsync<RunToolResponse>())!;
            Assert.AreEqual("completed", result.Status, JsonSerializer.Serialize(result));
            return result.Output!.Value;
        }
        var before = await Run(describedTool, new { });
        Assert.AreEqual("not_published", before.GetProperty("state").GetString());
        Assert.HasCount(14, before.GetProperty("toolSummaries").EnumerateArray());
        Assert.IsEmpty(before.GetProperty("tools").EnumerateArray());
        Assert.IsFalse(before.GetRawText().Contains("inputSchema", StringComparison.Ordinal));
        Assert.AreEqual("Updated supplier records", before.GetProperty("contributions")[0].GetProperty("description").GetString());
        Assert.IsEmpty(await acquisitions.ListAsync(origin.Value.Namespace, origin.Value.Name, Owner, default));
        var invoiceContribution = exposure.Value.Operations.Single(t => t.Operation == KnowledgeSourceOperation.StructuredQuery
            && t.Proposal?.Contribution?.BindingName == "invoices").Proposal!.Contribution;
        var query = new KnowledgeDocumentQueryRequest { Contribution = invoiceContribution, Query = StructuredStorageFixture.Json("{}"), PageSize = 10 };
        var shapeFailure = await Assert.ThrowsAsync<KnowledgeAccessException>(() => access.QueryDocumentsAsync(id,
            query with { Query = StructuredStorageFixture.Json("""{"$filter":true}""") }, default));
        Assert.AreEqual("invalid_query", shapeFailure.Code);
        StringAssert.Contains(shapeFailure.Message, "$filter");
        Assert.IsEmpty(await acquisitions.ListAsync(origin.Value.Namespace, origin.Value.Name, Owner, default));
        var published = await AwaitNativeAsync(await access.QueryDocumentsAsync(id, query, default),
            pending => access.QueryDocumentsAsync(id, query with { PreparationId = pending.PreparationId }, default));
        var a = published.SnapshotId!;
        var selected = exposure.Value.Operations.Single(t => t.Operation == KnowledgeSourceOperation.StructuredQuery && t.Proposal!.Contribution!.BindingName == "invoices");
        var inputDescribeOperation = exposure.Value.Operations.Single(t => t.Operation == KnowledgeSourceOperation.Describe && t.Proposal!.Contribution?.BindingName == "invoices");
        var inputDescribe = inputDescribeOperation.Tool;
        var aggregate = await Run(selected.Tool, new { snapshotId = a, query = new Dictionary<string, string> { ["$apply"] = "aggregate($count as Count,value with sum as Total)" } });
        Assert.AreEqual(2, aggregate.GetProperty("documentPage").GetProperty("groups")[0].GetProperty("Count").GetInt32());
        Assert.AreEqual(30, aggregate.GetProperty("documentPage").GetProperty("groups")[0].GetProperty("Total").GetInt32());
        var records = await Run(selected.Tool, new { snapshotId = a, query = new Dictionary<string, string> { ["$orderby"] = "value asc" }, pageSize = 1 });
        var member = records.GetProperty("records").EnumerateArray().Single();
        Assert.AreEqual(0, member.GetProperty("memberOrdinal").GetInt32());
        Assert.AreEqual(member.GetProperty("artifactId").GetString(), records.GetProperty("documentArtifacts").EnumerateObject().Single().Value.GetString());
        var continuation = await Run(selected.Tool, new { cursor = records.GetProperty("nextCursor").GetString() });
        var nextMember = continuation.GetProperty("records").EnumerateArray().Single();
        Assert.AreEqual(member.GetProperty("artifactId").GetString(), nextMember.GetProperty("artifactId").GetString());
        Assert.AreEqual(1, nextMember.GetProperty("memberOrdinal").GetInt32());
        var contracts = exposure.Value.Operations.Single(t => t.Operation == KnowledgeSourceOperation.SearchRegex && t.Proposal!.Contribution!.BindingName == "contracts");
        var matches = await Run(contracts.Tool, new { snapshotId = a, pattern = "contracts" });
        Assert.AreEqual(1, matches.GetProperty("matches").GetArrayLength());
        var match = matches.GetProperty("matches")[0];
        var read = exposure.Value.Operations.Single(t => t.Operation == KnowledgeSourceOperation.Read && t.Proposal!.Contribution!.BindingName == "contracts");
        var readRequest = new
        {
            snapshotId = a,
            documentId = match.GetProperty("documentId").GetString(),
            range = match.GetProperty("readRange")
        };
        using (var refusedRead = await client.PostAsJsonAsync($"/api/tools/{read.Tool.Name}/run?scopeRef=/instance",
            new RunToolRequest(JsonSerializer.SerializeToElement(readRequest), ToolRunMode.Execute)))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, refusedRead.StatusCode, await refusedRead.Content.ReadAsStringAsync());
            var problem = await refusedRead.Content.ReadFromJsonAsync<JsonElement>();
            StringAssert.EndsWith(problem.GetProperty("type").GetString(), "deferred_tool_admission_required");
        }
        var retainedText = await Run(read.Tool, readRequest);
        Assert.AreEqual(a, retainedText.GetProperty("snapshotId").GetString());
        var chunk = retainedText.GetProperty("chunks").EnumerateArray().Single();
        Assert.AreEqual(readRequest.documentId, chunk.GetProperty("documentId").GetString());
        StringAssert.Contains(chunk.GetProperty("content").GetString(), "contracts");

        var described = await Run(describedTool, new { snapshotId = a });
        Assert.AreEqual(a, described.GetProperty("snapshotId").GetString());
        Assert.AreEqual(3, described.GetProperty("contributions").GetArrayLength());
        var statusTool = exposure.Value.Operations.Single(t => t.Operation == KnowledgeSourceOperation.GetStatus && t.Proposal!.Contribution is null).Tool;
        var status = await Run(statusTool, new { snapshotId = a });
        Assert.AreEqual(a, status.GetProperty("comparedSnapshotId").GetString());
        Assert.IsTrue((await exposures.ProposeAsync(id, default)).Tools.All(t => t.Change == "unchanged"));
        var queryPin = selected.Proposal!.Contribution!;
        var page = await access.QueryDocumentsAsync(id, query with { SnapshotId = a, Contribution = queryPin, PageSize = 1 }, default);
        Assert.IsNotNull(page.NextCursor);
        var violation = await Assert.ThrowsAsync<KnowledgeAccessException>(() => access.QueryDocumentsAsync(id,
            new() { Cursor = page.NextCursor, Contribution = contracts.Proposal!.Contribution }, default));
        Assert.AreEqual("knowledge_access_cursor_contribution_mismatch", violation.Code);
        var previewBeforeEditorial = await exposures.ProposeAsync(id, default);
        originUpdated = await factory.Services.GetRequiredService<DataSourceManagementService>().PutAsync(origin.Value.Namespace, origin.Value.Name, Owner,
            originUpdated.Value.Definition with { Description = "Live supplier records" }, originUpdated.ETag, default);
        var overview = await Run(describedTool, new { snapshotId = a });
        Assert.AreEqual("Live supplier records", overview.GetProperty("contributions")[0].GetProperty("description").GetString());
        var details = await Run(describedTool, new { snapshotId = a, input = "contracts" });
        Assert.AreEqual("input", details.GetProperty("detailLevel").GetString());
        Assert.HasCount(1, details.GetProperty("contributions").EnumerateArray());
        Assert.HasCount(3, details.GetProperty("tools").EnumerateArray());
        Assert.IsTrue(details.GetProperty("tools")[0].TryGetProperty("inputSchema", out _));
        var metadataOnly = await sources.PutAsync(id, changed.Value.Definition with { DataSources = changed.Value.Definition.DataSources.Select(b => b.Name == "invoices" ? b with { Description = "Current invoice purpose" } : b).ToArray() }, changed.ETag, default);
        Assert.AreEqual(changed.Value.Generation, metadataOnly.Value.Generation);
        var afterEditorial = await exposures.ProposeAsync(id, default);
        Assert.AreEqual(previewBeforeEditorial.Digest, afterEditorial.Digest);
        Assert.IsTrue(afterEditorial.Tools.All(t => t.Change == "unchanged"));
        Assert.AreEqual("1.0.0", (await exposures.GetAsync(id, default))!.Value.ToolSetVersion);
        var invoiceDetails = await Run(inputDescribe, new { });
        Assert.AreEqual(a, invoiceDetails.GetProperty("snapshotId").GetString());
        Assert.AreEqual("invoices", invoiceDetails.GetProperty("contributions")[0].GetProperty("selection").GetProperty("bindingName").GetString());
        Assert.HasCount(3, invoiceDetails.GetProperty("tools").EnumerateArray());
        var alias = overview.GetProperty("contributions").EnumerateArray().Single(c => c.GetProperty("selection").GetProperty("bindingName").GetString() == "invoices").GetProperty("input").GetString();
        var aliased = await Run(describedTool, new { snapshotId = a, input = alias });
        Assert.AreEqual("invoices", aliased.GetProperty("contributions")[0].GetProperty("selection").GetProperty("bindingName").GetString());

        var invoiceQuery = exposure.Value.Operations.Single(operation => operation.Operation == KnowledgeSourceOperation.StructuredQuery
            && operation.Proposal!.Contribution!.BindingName == "invoices").Tool;
        var firstPage = await Run(invoiceQuery, new { snapshotId = a, pageSize = 1, query = new { } });
        Assert.AreEqual(1, firstPage.GetProperty("documentPage").GetProperty("documents").GetArrayLength());
        var nextPage = await Run(invoiceQuery, new { cursor = firstPage.GetProperty("nextCursor").GetString() });
        Assert.AreEqual(1, nextPage.GetProperty("documentPage").GetProperty("documents").GetArrayLength());
        Assert.AreEqual(a, nextPage.GetProperty("snapshotId").GetString());

        // Real AWP Agent execution with a partial ToolSet assignment: discovery cannot advertise siblings.
        var agents = factory.Services.GetRequiredService<AgentManagementService>();
        var agent = await agents.PutAgentAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "mixed-knowledge-reader" },
            ScopeRef = Owner,
            Definition = new AgentProperties
            {
                DisplayName = "Mixed Knowledge reader",
                Instructions = "Describe the assigned Knowledge and compute the invoice total.",
                Tools = [],
                ModelProfile = new("reasoning-default", Owner),
                RuntimeProfile = new("maf-builtin", Owner),
                ToolSets = [new() { ToolSet = exposure.Value.ToolSet, Version = "1.0.0", Members = [describedTool.Name, inputDescribe.Name, selected.Tool.Name] }]
            }
        }, null, true, default);
        await agents.EnsureExecutionRevisionAsync(agent.Value.Namespace, agent.Value.Name, Owner, agent.Value.Generation, default);
        var declared = new List<Agentstration.Runtime.Abstractions.RuntimeToolReference>();
        var store = factory.Services.GetRequiredService<IResourceStore>();
        foreach (var reference in new[] { describedTool, inputDescribe, selected.Tool })
        {
            var stored = (await store.GetExactAsync<Agentstration.Tools.ToolResource>(new(reference.ScopeRef!.Value, reference.Namespace ?? default, "Tool", reference.Name), default))!.Value;
            declared.Add(new(Agentstration.Tools.ToolResourceIdentity.CatalogId(stored.Namespace, stored.Name), stored.Namespace, stored.ScopeRef!.Value, stored.Uid, stored.Generation));
        }
        var runtimeTools = await factory.Services.GetRequiredService<Agentstration.Runtime.Abstractions.IToolCatalog>().ResolveAsync(declared);
        var enrichers = factory.Services.GetServices<Agentstration.Runtime.Abstractions.IRuntimeAgentPresentationEnricher>().ToArray();
        Assert.HasCount(1, enrichers);
        var present = await Agentstration.Runtime.Abstractions.RuntimeAgentPresentation.CreateAsync("Original instructions", runtimeTools, enrichers, default);
        StringAssert.Contains(present.Instructions, "Knowledge Sources assigned to this Agent", JsonSerializer.Serialize(runtimeTools.Select(t => new { t.Name, t.ProviderId, t.ExternalId, t.ScopeRef })));
        StringAssert.Contains(present.Instructions, "Assigned contribution describe Tools");
        var contributionOnly = await Agentstration.Runtime.Abstractions.RuntimeAgentPresentation.CreateAsync("Original instructions",
            runtimeTools.Where(t => t.Name == inputDescribeOperation.CallableName).ToArray(), enrichers, default);
        StringAssert.Contains(contributionOnly.Instructions, "Assigned contribution describe Tools");
        Assert.IsFalse(contributionOnly.Instructions.Contains("Knowledge Sources assigned to this Agent", StringComparison.Ordinal));
        var accessOnly = await Agentstration.Runtime.Abstractions.RuntimeAgentPresentation.CreateAsync("Original instructions",
            runtimeTools.Where(t => t.Name.Contains("query-documents", StringComparison.Ordinal)).ToArray(), enrichers, default);
        Assert.AreEqual("Original instructions", accessOnly.Instructions);
        StringAssert.Contains(accessOnly.Tools.Single().Description!, "Current invoice purpose");
        model.Snapshot = a;
        _ = await RunKnowledgeAgentAsync(factory, agent.Value, "Inspect the invoices", Owner);
        Assert.AreEqual(3, model.ObservedAccessCount);
        Assert.AreEqual(30, model.ObservedTotal);
        Assert.AreEqual(1, model.ObservedDetailedInputs);
        var workspace = ResourceScopeRef.Workspace((await GetBootstrapContextAsync(factory)).WorkspaceId);
        using var workspaceClient = factory.CreateClient();
        SelectConsoleContext(workspaceClient, workspace);
        using var inaccessible = await workspaceClient.PostAsJsonAsync("/api/runtime/runs",
            KnowledgeAgentRunRequest(agent.Value, "Inspect the invoices", workspace));
        Assert.AreEqual(HttpStatusCode.NotFound, inaccessible.StatusCode, await inaccessible.Content.ReadAsStringAsync());
        _ = await sources.PutAsync(id, metadataOnly.Value.Definition with { DataSources = metadataOnly.Value.Definition.DataSources.Take(2).ToArray() }, metadataOnly.ETag, default);
        var removed = await exposures.ProposeAsync(id, default);
        Assert.HasCount(4, removed.Tools.Where(t => t.Change == "removed"));
        var exact = await access.QueryDocumentsAsync(id, query with { SnapshotId = a, Contribution = queryPin }, default);
        Assert.HasCount(2, exact.DocumentPage!.Documents);

    }

    private static CreateRuntimeRunRequest KnowledgeAgentRunRequest(AgentResource agent, string input, ResourceScopeRef executionScope) => new()
    {
        Agent = new(agent.Name, agent.Generation) { ScopeRef = agent.ScopeRef, ResourceUid = agent.Uid },
        ExecutionScopeRef = executionScope,
        Input = new() { Messages = [new(RuntimeMessageRole.User, input)] }
    };

    private static async Task<RuntimeRun> RunKnowledgeAgentAsync(WebApplicationFactory<Program> factory, AgentResource agent,
        string input, ResourceScopeRef executionScope, RuntimeRunState expectedState = RuntimeRunState.Succeeded,
        RuntimeExecutionOptions? execution = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        using var client = factory.CreateClient();
        SelectConsoleContext(client, executionScope);
        var request = KnowledgeAgentRunRequest(agent, input, executionScope);
        if (execution is not null) request = request with { Execution = execution };
        using var response = await client.PostAsJsonAsync("/api/runtime/runs", request, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        var run = (await response.Content.ReadFromJsonAsync<RuntimeRun>(ct))!;
        Assert.AreEqual(executionScope, run.Scope.AccessScopeRef);
        var runtimeRuns = factory.Services.GetRequiredService<IRuntimeRunStore>();
        while (!run.Status.State.IsTerminal())
        {
            await Task.Delay(35, ct);
            run = (await runtimeRuns.GetExactAsync(run.ExecutionScopeRef, run.Id, ct))!.Value;
        }
        Assert.AreEqual(expectedState, run.Status.State, JsonSerializer.Serialize(run.Status));
        return run;
    }

    private sealed class KnowledgeToolsetProbeModel : IChatClientResolver, IChatClient
    {
        public const string ContentProbePrefix = "Content probe arguments: ";

        public string? Snapshot { get; set; }
        public int ObservedAccessCount { get; private set; }
        public int ObservedTotal { get; private set; }
        public int ObservedDetailedInputs { get; private set; }
        public ValueTask<IChatClient> ResolveAsync(string name, CancellationToken ct = default) => ValueTask.FromResult<IChatClient>(this);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var history = messages.ToArray();
            var results = history.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToArray();
            var tools = options!.Tools!.OfType<AIFunctionDeclaration>().ToArray();
            var argumentsLine = history.Where(message => message.Role == ChatRole.User)
                .SelectMany(message => message.Text.Split('\n'))
                .SingleOrDefault(line => line.StartsWith(ContentProbePrefix, StringComparison.Ordinal));
            if (argumentsLine is not null)
            {
                if (results.Length > 0)
                    return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(results.Single().Result)))
                    { FinishReason = ChatFinishReason.Stop });

                var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(argumentsLine[ContentProbePrefix.Length..]);
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("content-probe", tools.Single().Name, arguments)]))
                { FinishReason = ChatFinishReason.ToolCalls });
            }
            Assert.HasCount(3, tools);
            foreach (var declaration in tools)
            {
                var properties = declaration.JsonSchema.GetProperty("properties");
                Assert.IsFalse(properties.TryGetProperty("request", out _));
                Assert.IsTrue(properties.TryGetProperty("snapshotId", out _));
                if (declaration.Name.Contains(".describe.", StringComparison.Ordinal))
                    Assert.IsTrue(!declaration.JsonSchema.TryGetProperty("required", out var required) || required.GetArrayLength() == 0);
                StringAssert.Contains(declaration.Description!, "do not add a request wrapper");
            }
            StringAssert.Contains(options.Instructions!, "do not add a request wrapper");
            StringAssert.Contains(options.Instructions!, "Knowledge Sources assigned to this Agent");
            StringAssert.Contains(options.Instructions!, "Assigned contribution describe Tools");
            StringAssert.Contains(options.Instructions!, "When detailLevel is input, continue with an assigned data Tool");
            StringAssert.Contains(options.Instructions!, "mixed-knowledge");
            Assert.IsFalse(options.Instructions!.Contains("unassigned-knowledge", StringComparison.Ordinal));
            StringAssert.Contains(options.Instructions!, "before the first data access");
            StringAssert.Contains(options.Instructions!, "Consult data from every exposed input");
            StringAssert.Contains(options.Instructions!, "Discovery alone is not a data consultation");
            var queryDeclaration = tools.Single(t => t.Name.Contains("query-documents", StringComparison.Ordinal));
            var querySchema = queryDeclaration.JsonSchema.GetProperty("properties").GetProperty("query");
            Assert.AreEqual("object", querySchema.GetProperty("type").GetString());
            Assert.IsTrue(querySchema.GetProperty("properties").TryGetProperty("$filter", out _));
            var queryDescription = queryDeclaration.Description!;
            StringAssert.Contains(queryDescription, "$filter");
            StringAssert.Contains(queryDescription, "eq/ne/gt/ge/lt/le");
            if (results.Length > 0)
            {
                var described = JsonSerializer.SerializeToElement(results[0].Result);
                StringAssert.Contains(described.GetProperty("invocationInstructions").GetString()!, "do not add a request wrapper");
                Assert.AreEqual(Snapshot, described.GetProperty("snapshotId").GetString());
                Assert.AreEqual("overview", described.GetProperty("detailLevel").GetString());
                ObservedAccessCount = described.GetProperty("access").GetArrayLength();
                Assert.AreEqual(3, ObservedAccessCount);
                Assert.HasCount(1, described.GetProperty("contributions").EnumerateArray());
            }
            if (results.Length > 1)
            {
                var detail = JsonSerializer.SerializeToElement(results[1].Result);
                Assert.AreEqual("input", detail.GetProperty("detailLevel").GetString());
                Assert.AreEqual(Snapshot, detail.GetProperty("snapshotId").GetString());
                ObservedDetailedInputs = detail.GetProperty("contributions").GetArrayLength();
                var contribution = detail.GetProperty("contributions")[0];
                Assert.IsFalse(contribution.TryGetProperty("describeTool", out _));
                Assert.IsFalse(contribution.TryGetProperty("describeArguments", out _));
                StringAssert.Contains(detail.GetProperty("invocationInstructions").GetString()!, "already described");
                var recordSchema = contribution.GetProperty("recordSchemas").EnumerateArray().Single();
                Assert.AreEqual("object", recordSchema.GetProperty("type").GetString());
                Assert.IsTrue(recordSchema.GetProperty("properties").TryGetProperty("status", out _));
                var dataTool = detail.GetProperty("tools").EnumerateArray().Single();
                StringAssert.Contains(dataTool.GetProperty("route").GetString()!, "query_documents");
                Assert.HasCount(1, detail.GetProperty("access").EnumerateArray());
                Assert.HasCount(1, detail.GetProperty("toolSummaries").EnumerateArray());
            }
            if (results.Length > 2)
            {
                var failure = JsonSerializer.SerializeToElement(results[2].Result);
                Assert.AreEqual("error", failure.GetProperty("state").GetString());
                Assert.AreEqual("deferred_tool_failed", failure.GetProperty("code").GetString());
            }
            if (results.Length > 3)
            {
                var queryResult = JsonSerializer.SerializeToElement(results[3].Result);
                ObservedTotal = queryResult.GetProperty("documentPage").GetProperty("groups")[0].GetProperty("Total").GetInt32();
                Assert.AreEqual(30, ObservedTotal);
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "INVOICES_OK")) { FinishReason = ChatFinishReason.Stop });
            }
            var input = results.Length == 0 ? default : JsonSerializer.SerializeToElement(results[0].Result).GetProperty("contributions")[0];
            var tool = tools.Single(t => results.Length == 0 ? t.Name.Contains(".access.describe.", StringComparison.Ordinal)
                : results.Length == 1 ? t.Name == input.GetProperty("describeTool").GetString()
                : t.Name.Contains("query-documents", StringComparison.Ordinal));
            if (results.Length == 1)
            {
                Assert.IsFalse(tool.JsonSchema.GetProperty("properties").TryGetProperty("input", out _));
                Assert.IsEmpty(input.GetProperty("describeArguments").EnumerateObject());
            }
            object request = results.Length switch
            {
                < 2 => new { },
                2 => new { snapshotId = Snapshot, query = new Dictionary<string, string> { ["$filter"] = "eq(true)" } },
                _ => new { snapshotId = Snapshot, query = new Dictionary<string, string> { ["$apply"] = "aggregate($count as Count,value with sum as Total)" } }
            };
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("knowledge-call-" + results.Length, tool.Name, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(request)))]))
            { FinishReason = ChatFinishReason.ToolCalls });
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type type, object? key = null) => type.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
