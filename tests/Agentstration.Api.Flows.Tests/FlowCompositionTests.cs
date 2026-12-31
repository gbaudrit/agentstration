using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task CompositionDiagnosticsIdentifyTheFailingBoundaryWithoutCopyingInputValues()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var union = JsonSerializer.Deserialize<JsonElement>("""{"type":["object","array","string","number","boolean","null"]}""");
        var child = CompositionChild() with { OutputSchema = union };
        child = child with { Steps = child.Steps.Select(step => step is OutputFlowStepDefinition output ? output with { Schema = union } : step).ToArray() };
        await CreatePublishedGraphAsync(fixture, "union-output", child);
        var parent = await CreatePublishedGraphAsync(fixture, "typed-boundary", CompositionTemplate());
        var template = (await fixture.Service.GetVersionAsync(TestScope.WorkspaceId, parent.Value.Id, "1.0.0", default))!.Value;
        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => new FlowCompositionService(fixture.Service).ResolveAsync(template,
            new Dictionary<string, IReadOnlyList<FlowCompositionCall>>
            {
                ["prepare"] = [new() { Flow = new("union-output"),
                Parameters = JsonSerializer.SerializeToElement(new { label = "private-instance-value" }) }]
            }, TestScope.AccessScopeRef, default));
        Assert.AreEqual("flow_composition_contract_incompatible", error.Code);
        Assert.IsNotNull(error.CompositionDiagnostic);
        Assert.AreEqual("prepare", error.CompositionDiagnostic.Point);
        Assert.AreEqual("output", error.CompositionDiagnostic.Boundary);
        Assert.AreEqual("1.0.0", error.CompositionDiagnostic.Version);
        Assert.AreEqual("object|array|string|number|boolean|null", error.CompositionDiagnostic.ActualType);
        Assert.AreEqual("object", error.CompositionDiagnostic.ExpectedType);
        Assert.DoesNotContain("private-instance-value", JsonSerializer.Serialize(error.CompositionDiagnostic));
    }

    [TestMethod]
    public async Task ChildValidationRejectionsRemainGovernedFailuresAndAllowAValidRetry()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        await CreatePublishedGraphAsync(fixture, "child", ChildGraph());
        var parent = await CreatePublishedGraphAsync(fixture, "parent", ParentGraph());
        var runs = Service(fixture, new TestFlowRunQueue());
        var input = JsonSerializer.SerializeToElement(new { article = "valid" });
        var root = await runs.CreateAsync(parent.Value.Id, "1.0.0", "local", FlowRunTrigger.Manual, "tester", "validation", input, TestScope, default);
        var gateway = new RuntimeWorkerOperationGateway(null!, null!, null!, null!, fixture.Repository, null!, null!, null!, runs,
            TimeProvider.System, new Agentstration.Identity.CurrentRequestContext(), NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var error = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() => gateway.CreateOrGetChildFlowAsync(
            TestScope.ScopeRef, TestScope.WorkspaceId, root.Value.Id, "analyze", JsonSerializer.SerializeToElement(new { article = 42 }), "flowCall", null, default));
        Assert.AreEqual("flow_input_type_invalid", error.Code);
        Assert.IsInstanceOfType<FlowValidationException>(error.InnerException);
        Assert.HasCount(1, (await runs.ListAsync(null, null, 0, 20, TestScope, default)).Items);
        var child = await gateway.CreateOrGetChildFlowAsync(TestScope.ScopeRef, TestScope.WorkspaceId, root.Value.Id, "analyze", input, "flowCall", null, default);
        Assert.IsFalse(string.IsNullOrWhiteSpace(child.RunId));
        Assert.HasCount(2, (await runs.ListAsync(null, null, 0, 20, TestScope, default)).Items);
    }

    [TestMethod]
    [DataRow(false, true, true)]
    [DataRow(true, false, false)]
    [DataRow(true, true, false)]
    [DataRow(true, false, true)]
    [DataRow(true, true, true)]
    [DataRow(false, false, null)]
    public async Task ChildFlowInheritsTheParentBeforeReplacementCaptureChoice(bool before, bool prompts, bool? responses)
    {
        await using var fixture = await FlowFixture.CreateAsync();
        await CreatePublishedGraphAsync(fixture, "child", ChildGraph());
        var parent = await CreatePublishedGraphAsync(fixture, "parent", ParentGraph());
        var runs = Service(fixture, new TestFlowRunQueue());
        var input = JsonSerializer.SerializeToElement(new { article = "valid" });
        var command = new EnsureRootFlowRunCommand("flowrun-capture", parent.Value.Id, "1.0.0", "local",
            FlowRunTrigger.Manual, FlowInvocationOrigin.Api, "tester", null, null, "capture", input,
            "work-capture", false, null, null, null, null, TestScope)
        {
            PersistModelInputBeforeReplacement = before,
            PersistModelPrompt = prompts,
            PersistToolResponses = responses
        };
        var root = await runs.EnsureRootAsync(command, default);
        var gateway = new RuntimeWorkerOperationGateway(null!, null!, null!, null!, fixture.Repository, null!, null!, null!, runs,
            TimeProvider.System, new Agentstration.Identity.CurrentRequestContext(), NullLogger<RuntimeWorkerOperationGateway>.Instance);
        var child = await gateway.CreateOrGetChildFlowAsync(TestScope.ScopeRef, TestScope.WorkspaceId,
            root.Value.Id, "analyze", input, "flowCall", null, default);
        var reloaded = await runs.GetAsync(child.RunId, TestScope, default);
        var retry = await gateway.CreateOrGetChildFlowAsync(TestScope.ScopeRef, TestScope.WorkspaceId,
            root.Value.Id, "analyze", input, "flowCall", null, default);

        Assert.IsNotNull(reloaded);
        Assert.AreEqual(child.RunId, retry.RunId);
        Assert.AreEqual(before, reloaded.Value.PersistModelInputBeforeReplacement);
        Assert.AreEqual(prompts, reloaded.Value.PersistModelPrompt);
        Assert.AreEqual(responses, reloaded.Value.PersistToolResponses);
    }

    [TestMethod]
    public async Task CompositionPinsOrderedCallsAndLiteralParametersWithoutRemovingFixedSteps()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        await CreatePublishedGraphAsync(fixture, "composed-child", CompositionChild());
        var parent = await CreatePublishedGraphAsync(fixture, "composed-parent", CompositionTemplate());
        var template = (await fixture.Service.GetVersionAsync(TestScope.WorkspaceId, parent.Value.Id, "1.0.0", default))!.Value;
        var compiler = new FlowCompositionService(fixture.Service);
        var calls = new FlowCompositionCall[]
        {
            new() { Flow = new("composed-child"), Parameters = JsonSerializer.SerializeToElement(new { label = "${input.keepLiteral}" }) },
            new() { Flow = new("composed-child"), Parameters = JsonSerializer.SerializeToElement(new { label = "second" }) }
        };
        var accepted = await compiler.ResolveAsync(template, new Dictionary<string, IReadOnlyList<FlowCompositionCall>> { ["prepare"] = calls }, TestScope.AccessScopeRef, default);
        var pinned = accepted.Receipt!.Bindings["prepare"];
        Assert.HasCount(2, pinned);
        Assert.IsTrue(pinned.All(call => call.Flow is { VersionStrategy: FlowCallVersionStrategy.Exact, Version: "1.0.0", ResourceUid: not null, DefinitionHash: not null }));
        var generated = accepted.Definition.Graph!.Steps.OfType<FlowCallStepDefinition>().ToArray();
        Assert.HasCount(2, generated);
        Assert.AreEqual("${input.keepLiteral}", generated[0].CompositionParameters?.GetProperty("label").GetString());
        Assert.AreEqual("${steps.anonymize.output}", generated[0].InputMapping?.GetString());
        Assert.IsTrue(accepted.Definition.Graph.Steps.Any(step => step.Name == "anonymize"));
        Assert.AreEqual(generated[1].Name, accepted.Definition.Graph.Transitions.Single(transition => transition.FromStep == generated[0].Name).ToStep);
        Assert.AreNotEqual(accepted.Receipt.TemplateHash, accepted.Receipt.ExecutableHash);
        var child = (await fixture.Service.GetAsync(TestScope.WorkspaceId, new("composed-child"), default))!;
        await fixture.Service.UpdateAsync(TestScope.WorkspaceId, child.Value.Id, new(null, "2.0.0", true, child.Value.Definition, Graph: CompositionChild()), child.ETag, default);
        await fixture.Service.PublishVersionAsync(TestScope.WorkspaceId, child.Value.Id, "2.0.0", true, default);
        var resumed = await compiler.ResolveAsync(template, accepted.Receipt.Bindings, TestScope.AccessScopeRef, default);
        Assert.AreEqual(accepted.Receipt.ExecutableHash, resumed.Receipt!.ExecutableHash);
        var next = await compiler.ResolveAsync(template, new Dictionary<string, IReadOnlyList<FlowCompositionCall>> { ["prepare"] = calls }, TestScope.AccessScopeRef, default);
        Assert.AreEqual("2.0.0", next.Receipt!.Bindings["prepare"][0].Flow!.Version);
    }

    [TestMethod]
    public async Task EmptyCompositionPreservesFixedAnonymizationAndRequiredPointRefusesAdmission()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var parent = await CreatePublishedGraphAsync(fixture, "identity-composition", CompositionTemplate());
        var template = (await fixture.Service.GetVersionAsync(TestScope.WorkspaceId, parent.Value.Id, "1.0.0", default))!.Value;
        var compiler = new FlowCompositionService(fixture.Service);
        var empty = new Dictionary<string, IReadOnlyList<FlowCompositionCall>>();
        var compiled = await compiler.ResolveAsync(template, empty, TestScope.AccessScopeRef, default);
        Assert.HasCount(0, compiled.Definition.Graph!.Steps.OfType<FlowCallStepDefinition>().ToArray());
        Assert.AreEqual("${steps.anonymize.output}", compiled.Definition.Graph.Steps.OfType<TransformFlowStepDefinition>().Single(step => step.Name == "extensions").Mapping?.GetString());
        var required = template with { Graph = template.Graph! with { Steps = template.Graph.Steps.Select(step => step is FlowCompositionPointStepDefinition point ? point with { AllowEmpty = false } : step).ToArray() } };
        var missing = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => compiler.ResolveAsync(required, empty, TestScope.AccessScopeRef, default));
        Assert.AreEqual("flow_composition_binding_required", missing.Code);
        var unknown = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => compiler.ResolveAsync(template, new Dictionary<string, IReadOnlyList<FlowCompositionCall>> { ["unknown"] = [] }, TestScope.AccessScopeRef, default));
        Assert.AreEqual("flow_composition_point_unknown", unknown.Code);
    }

    private static FlowGraphDefinition CompositionTemplate()
    {
        var value = JsonSerializer.SerializeToElement(new { type = "object" });
        return new()
        {
            EntryStep = "input",
            InputSchema = value,
            OutputSchema = value,
            Steps = [new InputFlowStepDefinition { Name = "input", Schema = value },
                new TransformFlowStepDefinition { Name = "anonymize", Mapping = JsonSerializer.SerializeToElement(new { redacted = true }), Schema = value },
                new FlowCompositionPointStepDefinition { Name = "extensions", Point = "prepare", InputSchema = value, OutputSchema = value, InputMapping = JsonSerializer.SerializeToElement("${steps.anonymize.output}") },
                new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success, Schema = value, OutputMapping = JsonSerializer.SerializeToElement("${transition.output}") }],
            Transitions = [new("input-fixed", "input", "completed", "anonymize"), new("fixed-point", "anonymize", "completed", "extensions"), new("point-output", "extensions", "completed", "completed")]
        };
    }
    private static FlowGraphDefinition CompositionChild()
    {
        var value = JsonSerializer.SerializeToElement(new { type = "object" });
        var input = JsonSerializer.SerializeToElement(new { type = "object", properties = new { value, parameters = new { type = "object", properties = new { label = new { type = "string" } }, required = new[] { "label" }, additionalProperties = false } }, required = new[] { "value", "parameters" }, additionalProperties = false });
        return new()
        {
            EntryStep = "input",
            InputSchema = input,
            OutputSchema = value,
            Steps = [new InputFlowStepDefinition { Name = "input", Schema = input }, new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success, Schema = value, OutputMapping = JsonSerializer.SerializeToElement("${input.value}") }],
            Transitions = [new("next", "input", "completed", "completed")]
        };
    }
}
