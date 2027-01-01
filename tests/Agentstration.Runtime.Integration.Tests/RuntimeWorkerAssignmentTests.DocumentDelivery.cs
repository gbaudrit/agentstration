using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Schemas;
using Moq;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    private const string DocumentUri = "https://example.test/today";

    private static JsonElement DocumentUriSchema => JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{
            "link":{"type":"string","format":"uri","maxLength":30,"pattern":"^https://example[.]test/",
                "x-agentstration.acceptReference":true}
        },"required":["link"]}
        """);

    [TestMethod]
    public async Task AgentDocumentUriIsValidatedAfterResolutionAndWithheldOnRevokedReadAndReplay()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync(bufferReferenceResponse: true);
        var claim = await fixture.ClaimRequiredAsync();
        var assignment = claim.Assignment;
        var scope = assignment.ExecutionScopeRef;
        var reader = (await fixture.Runs.GetExactAsync(scope, fixture.RunId, default))!.Value.Scope;
        var (agent, authority, registry, candidate) = await DocumentCandidateAsync(fixture, assignment, reader.TenantId, reader.PrincipalId);
        var material = new RuntimeDirectAgentExecutionMaterial(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest, assignment.WorkspaceId, reader.TenantId, reader.PrincipalId, fixture.RunId,
            new() { Messages = [new(RuntimeMessageRole.User, "news")] }, new(), agent);
        var finalizer = new RuntimeReferenceFinalizer(fixture.Runs, new ControlledSuspensionMaterials(material, null),
            registry, fixture.Clock);
        var command = new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid(), candidate.GetRawText())
        { Candidate = candidate };
        var accepted = await fixture.Service.CompleteAsync(claim.Ownership, command, default, finalizer);
        Assert.AreEqual(RuntimeAssignmentState.Succeeded, accepted.Assignment.State, accepted.Assignment.CurrentAttempt?.ErrorCode);
        var final = (await fixture.Runs.GetExactAsync(scope, fixture.RunId, default))!;
        var service = new RuntimeRunService(fixture.Runs, null!, Mock.Of<IRuntimeRunExecutionScope>(), null!, null!, null!,
            null!, TimeProvider.System, referenceDelivery: new(registry, fixture.Assignments));
        async Task<string?> ReplayAsync() => (await service.ObserveResponseAsync(final, reader, 0, default).ToListAsync())
            .Single(e => e.Kind == RuntimeRunEventKind.RunCompleted).ResponseTail;
        var expected = JsonSerializer.Serialize(new { link = DocumentUri });
        Assert.AreEqual(expected, (await service.PresentResponseAsync(final, reader, default)).Value.Status.Response);
        Assert.AreEqual(expected, await ReplayAsync());
        authority.Enabled = false;
        Assert.IsNull((await service.PresentResponseAsync(final, reader, default)).Value.Status.Response);
        Assert.IsNull(await ReplayAsync());
        Assert.AreEqual(candidate.GetRawText(), (await fixture.Runs.GetExactAsync(scope, fixture.RunId, default))!.Value.Status.Response);
    }

    [TestMethod]
    public async Task RootFlowDocumentUriIsValidatedAfterResolutionAndWithheldOnRevokedReadAndReplay()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        const string runId = "flow-document-uri";
        var tenant = Guid.NewGuid();
        var principal = Guid.NewGuid();
        await fixture.Service.CreateAsync(Workspace, tenant, RuntimeAssignmentTargetKind.FlowRun,
            runId, "microsoft-agent-framework", "1.0", "1.0", $"material-{runId}", "reference-output", default);
        var claim = await fixture.ClaimRequiredAsync();
        var assignment = claim.Assignment;
        var scope = assignment.ExecutionScopeRef;
        var (_, authority, registry, candidate) = await DocumentCandidateAsync(fixture, assignment, tenant, principal);
        var materials = new ContextFlowResolver(new(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest, assignment.WorkspaceId, tenant, principal, runId,
            "flow", "default", "1", "flow", JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), []));
        var contract = DataContracts.Declared(DocumentUriSchema, "flow/output")!;
        var finalizer = new RuntimeReferenceFinalizer(fixture.Runs, materials, registry, fixture.Clock,
            new TestFlowOutputContracts(scope, runId, contract));
        await fixture.Service.AppendEventsAsync(claim.Ownership, [new RuntimeAssignmentExecutionEvent
        {
            EventId = Guid.NewGuid(), AttemptEventSequence = 1, OccurredAt = fixture.Clock.GetUtcNow(),
            Kind = "RunCompleted", RunId = runId, Payload = JsonSerializer.SerializeToElement(new { outputName = "result", output = candidate })
        }], default);
        var accepted = await fixture.Service.CompleteAsync(claim.Ownership,
            new(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid()), default, finalizer);
        Assert.AreEqual(RuntimeAssignmentState.Succeeded, accepted.Assignment.State, accepted.Assignment.CurrentAttempt?.ErrorCode);
        var final = PreparedGraph(assignment, principal) with { ContractContext = new(ExpectedOutput: contract), Output = candidate };
        var service = new FlowRunReferencePresentation(new(registry, fixture.Assignments), registry, Mock.Of<IFlowRunExecutionScope>());
        var completed = new FlowRunEvent(scope, runId, 2, FlowRunEventType.FlowRunCompleted, null, candidate, assignment.CreatedAt);
        async Task<JsonElement?> ReplayAsync() =>
            (await service.PresentEventsAsync(final, final.Scope, [completed], 1, default)).Single().Payload;
        Assert.AreEqual(DocumentUri, (await service.PresentAsync(final, final.Scope, default)).Output!.Value.GetProperty("link").GetString());
        Assert.AreEqual(DocumentUri, (await ReplayAsync())!.Value.GetProperty("link").GetString());
        authority.Enabled = false;
        Assert.IsNull((await service.PresentAsync(final, final.Scope, default)).Output);
        Assert.IsNull(await ReplayAsync());
        var persisted = (await fixture.Assignments.GetExactAsync(scope, assignment.Id, default))!.Value;
        Assert.AreEqual(candidate.GetRawText(), persisted.ExecutionEvents.Single().Payload!.Value.GetProperty("output").GetRawText());
    }

    private static async Task<(RuntimeExecutionAgentMaterial Agent, DirectQueryAuthority Authority,
        RuntimeReferenceRegistry Registry, JsonElement Candidate)> DocumentCandidateAsync(
        AssignmentFixture fixture, RuntimeWorkerAssignment assignment, Guid tenant, Guid principal)
    {
        var run = new RuntimeReferenceRun(assignment.ExecutionScopeRef, assignment.TargetRunId, assignment.Id, principal, false);
        var documents = JsonSerializer.SerializeToElement(new[] { new { id = "article", revision = "1", value = new { link = DocumentUri } } });
        var page = JsonSerializer.SerializeToElement(new { result = new { page = new { documents } } });
        var authority = new DirectQueryAuthority(documents);
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, new ReferenceTestProtector(), fixture.Clock,
            executionScopes: Mock.Of<IRuntimeRunExecutionScope>(), queryAuthority: authority);
        var tool = new RuntimeExecutionToolMaterial("news", ResourceNamespace.Default, "news", null,
            JsonSerializer.SerializeToElement(new { }), null, false, null, null, null)
        { Uid = authority.Tool, Generation = 1, ProviderUid = Guid.NewGuid(), ProviderGeneration = 1, ScopeRef = run.Scope, UsesDataSourceQueryCursor = true };
        var agent = new RuntimeExecutionAgentMaterial("agent", "main", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "handler", "display", "description", "instructions", "profile", ResourceNamespace.Default, [tool])
        { OutputSchema = DocumentUriSchema };
        using (var capture = RuntimeDocumentReadCapture.Begin())
        {
            RuntimeDocumentReadCapture.ObserveDirectQuery(page, new(tenant, Workspace.Value, principal, run.Scope, "query-id",
                Guid.NewGuid(), "definition", "contract", "acquisition", Guid.NewGuid(), "acquisition", "sealed-page"));
            await capture.CompleteAsync(registry, run, agent, tool, null, RuntimeToolCallIdentity.FromModelCallId("read"), page, default);
        }
        var context = new RuntimeModelInputContext(run.Scope, principal, run.RootRunId, run.RootRunId, Guid.NewGuid(), Guid.NewGuid(),
            null, agent, false)
        { ReferenceRun = run, Policy = new ReferencePolicyEvaluator().Resolve(ResourceScopeRef.Instance, "revision", new(), []) };
        var presented = await new RuntimeReferenceInputProcessor(registry).ProcessAsync(new([
            new(RuntimeMessageRole.Assistant, [new RuntimeGovernedModelToolCall("read", tool.Name, tool.InputSchema)]),
            new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult("read", page)])], []), context, default);
        var result = ((RuntimeGovernedModelToolResult)presented.Messages[1].Contents[0]).Result;
        var candidate = result.GetProperty("result").GetProperty("page").GetProperty("documents")[0].GetProperty("value");
        Assert.StartsWith("[[d:", candidate.GetProperty("link").GetString()!);
        Assert.DoesNotContain(DocumentUri, candidate.GetRawText());
        return (agent, authority, registry, candidate);
    }
}
