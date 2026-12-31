using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Moq;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    public void OutputProcessorsRequireUniqueIdsAndSelectAStableOrder()
    {
        var alpha = new TestOutputProcessor("alpha", 1, value => value);
        var beta = new TestOutputProcessor("beta", 1, value => value);
        Assert.ThrowsExactly<InvalidOperationException>(() => new RuntimeOutputPipeline([alpha, alpha]));
        Assert.IsNull(new RuntimeOutputPipeline([]).Plan(RuntimeAssignmentTargetKind.RuntimeRun));
        var pipeline = new RuntimeOutputPipeline([beta, alpha]);
        CollectionAssert.AreEqual(new[] { "alpha", "beta" }, pipeline.Plan(RuntimeAssignmentTargetKind.FlowRun)!.ToArray());
    }

    [TestMethod]
    [DataRow("success", null)]
    [DataRow("throw", "output_processor_failed")]
    [DataRow("removed", "output_processor_unavailable")]
    [DataRow("type", "output_processor_failed")]
    public async Task OutputProcessorsHoldPlainDeltasAndCommitOnlySymbolicSuccess(string behavior, string? error)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var trim = new TestOutputProcessor("trim-v1", 1, value =>
            JsonSerializer.SerializeToElement(value.GetString()!.Trim()));
        var strip = new TestOutputProcessor("strip-v1", 2, value => behavior switch
        {
            "throw" => throw new InvalidOperationException("private processor details"),
            "type" => JsonSerializer.SerializeToElement(1234),
            _ => JsonSerializer.SerializeToElement(value.GetString()!["prefix:".Length..])
        });
        var pipeline = new RuntimeOutputPipeline([strip, trim]);
        await fixture.CreateAssignmentAsync(outputPipeline: pipeline);
        var claim = await fixture.ClaimRequiredAsync();
        var assignment = claim.Assignment;
        var scope = assignment.ExecutionScopeRef;
        var stored = (await fixture.Runs.GetExactAsync(scope, fixture.RunId, default))!;
        var principal = stored.Value.Scope.PrincipalId;
        Assert.IsTrue(stored.Value.Properties.RequiresFullResponse);
        Assert.IsFalse(stored.Value.Properties.BufferReferenceResponse);
        CollectionAssert.AreEqual(new[] { trim.Id, strip.Id }, stored.Value.Properties.FullResponseProcessorIds!.ToArray());
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, new ReferenceTestProtector(), fixture.Clock);
        var run = new RuntimeReferenceRun(scope, fixture.RunId, assignment.Id, principal, false);
        var alias = (await registry.RegisterAsync(run, [new("UserMessages", "/url", "https://private.example.test/")], default)).Single();
        var agent = new RuntimeExecutionAgentMaterial("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "prompt-agent", "Agent", "", "", "deterministic", ResourceNamespace.Default, []);
        var material = new RuntimeDirectAgentExecutionMaterial(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest, assignment.WorkspaceId, assignment.TenantId, principal, fixture.RunId,
            new() { Messages = [new(RuntimeMessageRole.User, "test")] }, new(), agent);
        var resumed = new RuntimeOutputPipeline(behavior == "removed" ? [trim] : [strip, trim,
            new TestOutputProcessor("added-v2", 0, _ => throw new InvalidOperationException())]);
        var finalizer = new RuntimeReferenceFinalizer(fixture.Runs, new ControlledSuspensionMaterials(material, null),
            registry, fixture.Clock, outputPipeline: resumed);
        var service = new RuntimeRunService(fixture.Runs, null!, Mock.Of<IRuntimeRunExecutionScope>(), null!, null!, null!,
            null!, TimeProvider.System, referenceDelivery: new(registry, fixture.Assignments), outputPipeline: resumed);
        var raw = "  prefix:" + alias + "   ";
        var delta = await fixture.Runs.AppendEventAsync(new()
        {
            RunId = fixture.RunId,
            ScopeRef = scope,
            Kind = RuntimeRunEventKind.ResponseDelta,
            Timestamp = fixture.Clock.GetUtcNow(),
            EventId = Guid.NewGuid(),
            Content = raw
        }, default);
        await using var live = service.ObserveResponseAsync(stored, stored.Value.Scope, delta.Sequence - 1, default).GetAsyncEnumerator();
        Assert.IsTrue(await live.MoveNextAsync());
        Assert.AreEqual(RuntimeRunEventKind.ResponseDelta, live.Current.Kind);
        Assert.IsNull(live.Current.Content);

        var command = new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid(), raw)
        { Candidate = JsonSerializer.SerializeToElement(raw) };
        Assert.IsTrue(await finalizer.RequiresValidationAsync(assignment,
            command with { Candidate = JsonSerializer.SerializeToElement("plain text") }, default));
        var result = await fixture.Service.CompleteAsync(claim.Ownership, command, default, finalizer);
        Assert.AreEqual(error, result.Assignment.CurrentAttempt!.ErrorCode);
        Assert.AreEqual(error is null ? RuntimeAssignmentState.Succeeded : RuntimeAssignmentState.Failed, result.Assignment.State);
        var final = (await fixture.Runs.GetExactAsync(scope, fixture.RunId, default))!;
        Assert.AreEqual(error is null ? alias : null, final.Value.Status.Response);
        Assert.DoesNotContain("private processor details", JsonSerializer.Serialize(result));
        Assert.DoesNotContain("private.example.test", JsonSerializer.Serialize(final.Value));
        var events = await service.ObserveResponseAsync(stored, stored.Value.Scope, delta.Sequence, default).ToListAsync();
        Assert.AreEqual(error is null ? "https://private.example.test/" : null,
            events.Single(item => item.Kind == RuntimeRunEventKind.RunCompleted).ResponseTail);
        await fixture.Service.CompleteAsync(claim.Ownership, command, default, finalizer);
        Assert.AreEqual(1, trim.Calls);
    }

    private sealed class TestOutputProcessor(string id, int order, Func<JsonElement, JsonElement> transform)
        : IRuntimeFullResponseProcessor
    {
        public string Id => id;
        public int Order => order;
        public int Calls { get; private set; }
        public bool AppliesTo(RuntimeAssignmentTargetKind target) => true;
        public ValueTask<JsonElement> ProcessAsync(JsonElement candidate, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return ValueTask.FromResult(transform(candidate));
        }
    }
}
