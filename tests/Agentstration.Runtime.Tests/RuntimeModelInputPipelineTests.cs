using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class RuntimeModelInputPipelineTests
{
    [TestMethod]
    public async Task ProcessesInStableOrderAndPassesPreviousResultWithExecutionIdentity()
    {
        var source = new RuntimeModelInput([new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("Question")])], ["Context"]);
        var context = CreateContext();
        var pipeline = new RuntimeModelInputPipeline([
            new Processor("b", 20, Append),
            new Processor("a", 20, Append),
            new Processor("first", 10, Append)
        ]);

        var result = await pipeline.ProcessAsync(source, context, TestContext.CancellationToken);

        Assert.AreSame(source.Messages, result.Messages);
        Assert.AreEqual("Context:first:a:b", result.PreparedContext.Single());
        Assert.AreEqual("Context", source.PreparedContext.Single());

        ValueTask<RuntimeModelInput> Append(string id, RuntimeModelInput input, RuntimeModelInputContext actual,
            CancellationToken cancellationToken)
        {
            Assert.AreSame(context, actual);
            Assert.AreEqual(TestContext.CancellationToken, cancellationToken);
            return ValueTask.FromResult(input with { PreparedContext = [input.PreparedContext.Single() + ":" + id] });
        }
    }

    [TestMethod]
    public void ObservationHonorsBoundariesAndNeverRecoversExcludedContent()
    {
        var input = new RuntimeModelInput([
            new(RuntimeMessageRole.User, [new RuntimeGovernedModelText("allowed"), new RuntimeGovernedModelText("protected")]),
            new(RuntimeMessageRole.User, [new RuntimeGovernedModelText(new string('x', 500))])
        ], ["omitted"]);
        var observation = new RuntimeModelInputObservation(new()
        {
            PersistModelInputBeforeReplacement = true,
            PersistModelPrompt = true
        }, 64);
        observation.Begin(input, false, "v2");
        observation.Exclude(0, 1);
        observation.Record(0, 1, "/excluded", "builtin.url", "[[v:18]]");
        observation.End(input);
        Assert.IsNotNull(observation.Snapshot);
        Assert.IsFalse(observation.Snapshot.ReplacementEnabled);
        Assert.IsTrue(observation.Snapshot.Partial);
        Assert.IsTrue(observation.Snapshot.Truncated);
        Assert.AreEqual(new ModelInputCaptureLimit(ModelInputCaptureLimitKind.ObservationLength, 64),
            observation.Snapshot.CaptureLimits.Single());
        Assert.AreEqual("allowed", observation.Snapshot.Parts.Single().Before);
        Assert.IsEmpty(observation.Snapshot.Parts.Single().Changes);
        var off = new RuntimeModelInputObservation(new(), 64);
        off.Begin(input, true, "v1");
        off.End(input);
        Assert.IsNull(off.Snapshot);
    }

    [TestMethod]
    public void CaptureReportsThePartCeilingSeparatelyFromTheLengthBudget()
    {
        var input = new RuntimeModelInput(
            [new(RuntimeMessageRole.User, Enumerable.Repeat<RuntimeGovernedModelContent>(new RuntimeGovernedModelText("x"), 513).ToArray())], []);
        var observation = new RuntimeModelInputObservation(new()
        {
            PersistModelInputBeforeReplacement = true,
            PersistModelPrompt = true
        }, 4096);

        observation.Begin(input, true, "v1");
        observation.End(input);

        Assert.IsNotNull(observation.Snapshot);
        Assert.IsTrue(observation.Snapshot.Truncated);
        Assert.HasCount(512, observation.Snapshot.Parts);
        Assert.AreEqual(new ModelInputCaptureLimit(ModelInputCaptureLimitKind.ObservedPartCount, 512),
            observation.Snapshot.CaptureLimits.Single());
    }

    [TestMethod]
    public async Task RequiredInputRuleStopsDispatchWhenReferencesAreIncompatibleWithTheOutputContract()
    {
        var scope = ResourceScopeRef.Instance;
        const string url = "https://example.test/record";
        var policy = new ReferencePolicyEvaluator().Resolve(scope, "required", new()
        {
            Policies = [new("builtin.url", Contexts: new Dictionary<ReferenceOrigin, bool> { [ReferenceOrigin.UserMessages] = true })]
        }, []);
        var context = CreateContext() with { Scope = scope, Policy = policy };
        var input = new RuntimeModelInput([new(RuntimeMessageRole.User, [new RuntimeGovernedModelText(url)])], []);
        var processor = new RuntimeReferenceInputProcessor(null!);
        var failure = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(async () =>
            await processor.ProcessAsync(input, context, TestContext.CancellationToken));
        Assert.AreEqual("required_reference_unavailable", failure.Code);

        var suspended = await processor.ProcessAsync(input, context with { Policy = policy with { IssuanceEnabled = false } },
            TestContext.CancellationToken);
        Assert.AreEqual(url, ((RuntimeGovernedModelText)suspended.Messages.Single().Contents.Single()).Text);
    }

    [TestMethod]
    public async Task EmptyPipelinePreservesInput()
    {
        var input = new RuntimeModelInput([], []);
        var result = await new RuntimeModelInputPipeline([]).ProcessAsync(input, CreateContext(), TestContext.CancellationToken);
        Assert.AreSame(input, result);
    }

    [TestMethod]
    public async Task FailureAndCancellationPreventSubsequentProcessors()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        Processor never = new("later", 20, (_, _, _, _) => throw new AssertFailedException("Unexpected processor execution."));
        Processor fails = new("fails", 10, (_, _, _, _) => throw new InvalidOperationException("Processing failed."));
        Processor cancels = new("cancels", 10, (_, input, _, _) =>
        {
            cancellation.Cancel();
            return ValueTask.FromResult(input);
        });

        RuntimeModelInput input = new([], []);
        var context = CreateContext();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await new RuntimeModelInputPipeline([never, fails]).ProcessAsync(input, context, TestContext.CancellationToken));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
            await new RuntimeModelInputPipeline([never, cancels]).ProcessAsync(input, context, cancellation.Token));
    }

    [TestMethod]
    public void RejectsDuplicateProcessorIds()
    {
        var processor = new Processor("same", 0, (_, input, _, _) => ValueTask.FromResult(input));
        Assert.ThrowsExactly<InvalidOperationException>(() => new RuntimeModelInputPipeline([processor, processor]));
    }

    private static RuntimeModelInputContext CreateContext() => new(
        ResourceScopeRef.Tenant(Guid.NewGuid()), Guid.NewGuid(), "nested", "root",
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        new("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "prompt-agent", "Agent", "", "", "deterministic", ResourceNamespace.Default, []),
        false);

    public TestContext TestContext { get; set; } = null!;

    private sealed record Processor(string Id, int Order,
        Func<string, RuntimeModelInput, RuntimeModelInputContext, CancellationToken, ValueTask<RuntimeModelInput>> Apply)
        : IRuntimeModelInputProcessor
    {
        public ValueTask<RuntimeModelInput> ProcessAsync(RuntimeModelInput input, RuntimeModelInputContext context,
            CancellationToken cancellationToken) => Apply(Id, input, context, cancellationToken);
    }
}
