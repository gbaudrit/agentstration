using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    public async Task UnqualifiedKnowledgePageNeverFallsBackToOrdinaryToolMatching()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var run = new RuntimeReferenceRun(ResourceScopeRef.Workspace(Workspace.Value), fixture.RunId, fixture.AssignmentId, Guid.NewGuid(), true);
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, new ReferenceTestProtector(), fixture.Clock);
        var processor = new RuntimeReferenceInputProcessor(registry);
        var tool = new RuntimeExecutionToolMaterial("query", ResourceNamespace.Default, "query", null,
            JsonSerializer.SerializeToElement(new { }), null, false, null, null, null);
        var agent = new RuntimeExecutionAgentMaterial("id", "main", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "handler", "display", "description", "instructions", "profile", ResourceNamespace.Default, [tool]);
        var comparison = new RuntimeModelInputObservation(new()
        {
            PersistToolResponses = true,
            PersistModelInputBeforeReplacement = true
        }, 65536);
        var context = new RuntimeModelInputContext(run.Scope, run.PrincipalId, run.RootRunId, run.RootRunId,
            Guid.NewGuid(), Guid.NewGuid(), null, agent, true)
        {
            ReferenceRun = run,
            Comparison = comparison,
            Policy = new ReferencePolicyEvaluator().Resolve(ResourceScopeRef.Instance, "revision", new(), [])
        };
        const string url = "https://example.test/article";
        var id = Guid.NewGuid();
        var page = JsonSerializer.SerializeToElement(new
        {
            sourceUid = id,
            state = "ready",
            snapshotId = id,
            nextCursor = url,
            documentPage = new { documents = new[] { new { id, revision = id, value = new { url } } } }
        });
        var ordinary = JsonSerializer.SerializeToElement(new { url });
        var unverifiedQuery = JsonSerializer.SerializeToElement(new
        {
            queryVersionUid = id,
            result = new { acquisitionUid = id, page = new { documents = new[] { new { id, revision = id, value = new { url } } } } }
        });
        var input = new RuntimeModelInput([
            new(RuntimeMessageRole.Assistant, [new RuntimeGovernedModelToolCall("page", tool.Name, tool.InputSchema)]),
            new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult("page", page)]),
            new(RuntimeMessageRole.Assistant, [new RuntimeGovernedModelToolCall("other", tool.Name, tool.InputSchema)]),
            new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult("other", ordinary)]),
            new(RuntimeMessageRole.Assistant, [new RuntimeGovernedModelToolCall("query", tool.Name, tool.InputSchema)]),
            new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult("query", unverifiedQuery)])], []);
        var presented = await processor.ProcessAsync(input, context, default);
        Assert.IsTrue(JsonElement.DeepEquals(page, ((RuntimeGovernedModelToolResult)presented.Messages[1].Contents[0]).Result));
        var replaced = ((RuntimeGovernedModelToolResult)presented.Messages[3].Contents[0]).Result;
        Assert.StartsWith("[[v:", replaced.GetProperty("url").GetString()!);
        Assert.IsTrue(JsonElement.DeepEquals(unverifiedQuery, ((RuntimeGovernedModelToolResult)presented.Messages[5].Contents[0]).Result));
        Assert.IsNotNull(comparison.Snapshot);
        Assert.AreEqual("other", comparison.Snapshot.Parts.Single().ToolCallId);
    }

    [TestMethod]
    public async Task DirectQueryReferencesRequireAnObservedToolPageAndRecheckItsSourceOnEachDisclosure()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var run = new RuntimeReferenceRun(ResourceScopeRef.Workspace(Workspace.Value), fixture.RunId, fixture.AssignmentId, Guid.NewGuid(), false);
        var id = Guid.NewGuid().ToString("D");
        const string url = "https://example.test/today";
        var otherId = Guid.NewGuid().ToString("D");
        var fields = new
        {
            label = "news",
            nested = new { url },
            count = 2,
            repeat = url + " and " + url,
            literal = "[[d:/NAME_1]]",
            mixed = "[[d:/NAME_1]] " + url
        };
        var payload = JsonSerializer.SerializeToElement(new
        {
            query = new { queryUid = id },
            result = new
            {
                acquisitionId = id,
                page = new
                {
                    documents = new[]
                    {
                        new { id, revision = id, value = fields },
                        new { id = otherId, revision = id, value = fields }
                    },
                    groups = new[] { url }
                }
            },
            nextCursor = "p_abcdefghijklmnopqrstuv"
        });
        var authority = new DirectQueryAuthority(payload.GetProperty("result").GetProperty("page").GetProperty("documents"));
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, new ReferenceTestProtector(), fixture.Clock,
            queryAuthority: authority);
        var tool = new RuntimeExecutionToolMaterial("news", ResourceNamespace.Default, "news", null,
            JsonSerializer.SerializeToElement(new { }), null, false, null, null, null)
        { Uid = authority.Tool, Generation = 1, ProviderUid = Guid.NewGuid(), ProviderGeneration = 1, ScopeRef = run.Scope, UsesDataSourceQueryCursor = true };
        var agent = new RuntimeExecutionAgentMaterial("id", "main", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "handler", "display", "description", "instructions", "profile", ResourceNamespace.Default, [tool]);
        var receipt = new RuntimeDirectQueryRead(Guid.NewGuid(), Workspace.Value, run.PrincipalId, run.Scope, "query-id",
            Guid.NewGuid(), "definition", "contract", "acquisition", Guid.NewGuid(), "acquisition", "sealed-page");
        var processor = new RuntimeReferenceInputProcessor(registry);
        var policy = new ReferencePolicyEvaluator().Resolve(ResourceScopeRef.Instance, "revision", new(), []);
        var context = new RuntimeModelInputContext(run.Scope, run.PrincipalId, run.RootRunId, run.RootRunId, Guid.NewGuid(), Guid.NewGuid(),
            null, agent, false)
        { ReferenceRun = run, Policy = policy };

        async Task<JsonElement> PresentAsync(string call, bool enable = true)
        {
            var input = new RuntimeModelInput([
                new(RuntimeMessageRole.Assistant, [new RuntimeGovernedModelToolCall(call, tool.Name, tool.InputSchema)]),
                new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult(call, payload)])], []);
            var presented = await processor.ProcessAsync(input, context with { Policy = policy with { IssuanceEnabled = enable } }, default);
            return ((RuntimeGovernedModelToolResult)presented.Messages[1].Contents[0]).Result;
        }

        Assert.IsTrue(JsonElement.DeepEquals(payload, await PresentAsync("call")));
        using (var capture = RuntimeDocumentReadCapture.Begin())
        {
            var internalResponse = System.Text.Json.Nodes.JsonNode.Parse(payload.GetRawText())!.AsObject();
            internalResponse["nextCursor"] = "server-continuation";
            RuntimeDocumentReadCapture.ObserveDirectQuery(JsonSerializer.SerializeToElement(internalResponse), receipt);
            await capture.CompleteAsync(registry, run, agent, tool, null, RuntimeToolCallIdentity.FromModelCallId("call"), payload, default);
        }
        Assert.IsTrue(JsonElement.DeepEquals(payload, await PresentAsync("other")));
        Assert.IsTrue(JsonElement.DeepEquals(payload, await PresentAsync("call", enable: false)));
        var presentations = await Task.WhenAll(PresentAsync("call"), PresentAsync("call"));
        var presented = presentations[0];
        Assert.IsTrue(JsonElement.DeepEquals(presented, presentations[1]));
        Assert.IsTrue(JsonElement.DeepEquals(presented, await PresentAsync("call")));
        Assert.AreEqual("p_abcdefghijklmnopqrstuv", presented.GetProperty("nextCursor").GetString());
        var result = presented.GetProperty("result");
        Assert.AreEqual(id, result.GetProperty("acquisitionId").GetString());
        Assert.AreEqual(url, result.GetProperty("page").GetProperty("groups")[0].GetString());
        var document = result.GetProperty("page").GetProperty("documents")[0];
        Assert.AreEqual(id, document.GetProperty("revision").GetString());
        Assert.AreEqual(id, document.GetProperty("id").GetString());
        var content = document.GetProperty("value");
        Assert.AreEqual(2, content.GetProperty("count").GetInt32());
        Assert.AreEqual("news", content.GetProperty("label").GetString());
        Assert.AreEqual(@"\[[d:/NAME_1]]", content.GetProperty("literal").GetString());
        Assert.StartsWith(@"\[[d:/NAME_1]] [[d:", content.GetProperty("mixed").GetString()!);
        Assert.EndsWith("/mixed]]", content.GetProperty("mixed").GetString()!);
        var qualified = content.GetProperty("nested").GetProperty("url").GetString()!;
        Assert.StartsWith("[[d:", qualified);
        Assert.EndsWith("/url]]", qualified);
        Assert.DoesNotContain(url, content.GetRawText());
        Assert.HasCount(2, new RuntimeReferenceStream().Read(content.GetProperty("repeat").GetString()!, true)
            .Where(item => item.Kind == RuntimeReferenceKind.Document).ToArray());
        var secondDocument = result.GetProperty("page").GetProperty("documents")[1];
        Assert.AreEqual(otherId, secondDocument.GetProperty("id").GetString());
        var otherHandle = secondDocument.GetProperty("value").GetProperty("nested").GetProperty("url").GetString()!;
        Assert.StartsWith("[[d:", otherHandle);
        Assert.AreNotEqual(qualified, otherHandle);
        Assert.AreEqual(url, await registry.ResolveDocumentAsync(run, otherHandle[4..^2], run.PrincipalId, null, default));
        var reference = qualified[4..^2];
        Assert.IsNull(await registry.ResolveAsync(run, reference[..32], default));
        Assert.IsNull(await registry.ResolveDocumentAsync(run, reference[..32] + "/label", run.PrincipalId, null, default));
        Assert.IsNull(await registry.ResolveDocumentAsync(run with { RootRunId = "foreign" }, reference, run.PrincipalId, null, default));
        Assert.AreEqual(url, await registry.ResolveDocumentAsync(run, reference, run.PrincipalId, null, default));
        var delivery = new RuntimeReferenceDelivery(registry, fixture.Assignments);
        var reader = delivery.Open(run.Scope, RuntimeAssignmentTargetKind.RuntimeRun, run.RootRunId, run.PrincipalId,
            run.PrincipalId, _ => ValueTask.CompletedTask);
        Assert.AreEqual(url, await reader.ReadAsync(qualified + qualified[..8], false, default));
        authority.Enabled = false;
        Assert.AreEqual(RuntimeReferenceDelivery.UnavailableValue, await reader.ReadAsync(qualified[8..], true, default));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => PresentAsync("call"));
        authority.Enabled = true;
        authority.Page = JsonSerializer.SerializeToElement(new[] { new { id, revision = "other", value = new { url } } });
        Assert.IsNull(await registry.ResolveDocumentAsync(run, reference, run.PrincipalId, null, default));
        await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => PresentAsync("call"));
    }

    private sealed class DirectQueryAuthority(JsonElement documents) : IRuntimeDirectQueryAuthority
    {
        public Guid Tool { get; } = Guid.NewGuid();
        public bool Enabled { get; set; } = true;
        public JsonElement Page { get; set; } = documents;
        public Task<RuntimeAuthorizedQueryPage?> ReadAsync(RuntimeDirectQueryRead evidence, RuntimeQuerySourceTool tool, CancellationToken ct)
        {
            Assert.AreEqual(Tool, tool.Uid);
            Assert.AreEqual("sealed-page", evidence.ProtectedPage);
            return Task.FromResult<RuntimeAuthorizedQueryPage?>(Enabled ? new(Page, null) : null);
        }
    }
}
