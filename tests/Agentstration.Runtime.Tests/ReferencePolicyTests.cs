using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class ReferencePolicyTests
{
    private readonly ReferencePolicyEvaluator evaluator = new();
    private static readonly ResourceScopeRef Tenant = ResourceScopeRef.Tenant(Guid.NewGuid());
    private static readonly ResourceScopeRef Workspace = ResourceScopeRef.Workspace(Guid.NewGuid());
    private static readonly ReferenceRuleDefinition Custom = new("crm-client", "Client IDs", @"\bCLI-[0-9]{10}\b");
    private const string Url = "https://example.test/50a75c8a-8da8-4828-b5c1-c8317700b989";
    public TestContext TestContext { get; set; } = null!;

    private ReferencePolicySnapshot Resolve(ReferencePolicyLayer instance, ReferencePolicyLayer? tenant = null,
        ReferencePolicyLayer? workspace = null) =>
        evaluator.Resolve(Workspace, "reviewed", workspace ?? new(),
            [new(ResourceScopeRef.Instance, instance), new(Tenant, tenant ?? new())]);

    [TestMethod]
    public void DefaultsAllowOverridesAndRuleActivationDoesNotLockImplicitContexts()
    {
        var local = new ReferencePolicyLayer { Policies = [new("builtin.uuid", true)] };
        var snapshot = Resolve(new() { BuiltinsDefaultEnabled = false }, local);
        var uuid = snapshot.Rules.Single(x => x.Rule.Id == "builtin.uuid");
        Assert.IsTrue(uuid.Activation.Enabled);
        Assert.AreEqual(Tenant, uuid.Activation.Owner);
        var rejected = Assert.ThrowsExactly<ReferencePolicyException>(() =>
            evaluator.Validate(snapshot, new() { Policies = [new("builtin.uuid", false)] }));
        Assert.AreEqual("locked_policy", rejected.Code);
        var changed = evaluator.Validate(snapshot, new()
        {
            Policies = [new("builtin.uuid", null, new Dictionary<ReferenceOrigin, bool> { [ReferenceOrigin.UserMessages] = false })]
        });
        Assert.IsFalse(changed.Rules.Single(x => x.Rule.Id == "builtin.uuid").Contexts[ReferenceOrigin.UserMessages].Enabled);
        Assert.IsTrue(changed.Rules.Single(x => x.Rule.Id == "builtin.uuid").Contexts[ReferenceOrigin.ToolResults].Enabled);
    }

    [TestMethod]
    public void ANewParentLockSuspendsExistingChoicesAndRejectsIndirectBypass()
    {
        var parent = new ReferencePolicyLayer
        {
            Policies = [new("builtin.url", null, new Dictionary<ReferenceOrigin, bool> { [ReferenceOrigin.ToolResults] = true })]
        };
        var disabled = new ReferencePolicyLayer { Policies = [new("builtin.url", false)] };
        Assert.ThrowsExactly<ReferencePolicyException>(() => evaluator.Validate(Resolve(parent), disabled));
        Assert.ThrowsExactly<ReferencePolicyException>(() =>
            evaluator.Validate(Resolve(parent), new() { Processors = [new("references", false)] }));
        Assert.ThrowsExactly<ReferencePolicyException>(() => evaluator.Validate(Resolve(parent), new()
        {
            Processors = [new("references", Contexts: new Dictionary<ReferenceOrigin, bool> { [ReferenceOrigin.ToolResults] = false })]
        }));
        var snapshot = Resolve(parent, disabled);
        Assert.HasCount(1, ReferenceMatcher.Match(Url, snapshot, ReferenceOrigin.ToolResults, binding: ReferencePresentation.Value));
        Assert.IsEmpty(ReferenceMatcher.Match(Url, snapshot, ReferenceOrigin.UserMessages, binding: ReferencePresentation.Value));
        Assert.IsEmpty(ReferenceMatcher.Match(Url, Resolve(new(), disabled), ReferenceOrigin.ToolResults, field: ReferencePresentation.Value));
        var allOff = Resolve(new() { BuiltinsEnabled = false });
        Assert.ThrowsExactly<ReferencePolicyException>(() =>
            evaluator.Validate(allOff, new() { Policies = [new("builtin.url", true)] }));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void WorkspaceInheritsEffectiveTenantProcessorWhenAnInstanceRequirementChanges(bool disableProcessor)
    {
        var tenant = new ReferencePolicyLayer
        {
            Processors = disableProcessor ? [new("references", false)] :
                [new("references", Contexts: new Dictionary<ReferenceOrigin, bool> { [ReferenceOrigin.ToolResults] = false })]
        };
        var instance = new ReferencePolicyLayer
        {
            Policies = [new("builtin.url", Contexts: new Dictionary<ReferenceOrigin, bool> { [ReferenceOrigin.ToolResults] = true })]
        };

        Assert.IsEmpty(ReferenceMatcher.Match(Url, Resolve(new(), tenant), ReferenceOrigin.ToolResults));
        Assert.AreEqual("builtin.url", ReferenceMatcher.Match(Url, Resolve(instance, tenant), ReferenceOrigin.ToolResults,
            binding: ReferencePresentation.Value).Single().RuleId);
        Assert.IsEmpty(ReferenceMatcher.Match(Url, Resolve(new(), tenant), ReferenceOrigin.ToolResults));
    }

    [TestMethod]
    public void ImmutableIdentitiesRetirePermanentlyAndCannotShadowAnotherScope()
    {
        var catalog = Resolve(new(), workspace: new() { Rules = [Custom], Policies = [new(Custom.Id, false)] });
        var renamed = evaluator.Validate(catalog, catalog.Local with { Rules = [Custom with { DisplayName = "Clients" }] });
        Assert.IsFalse(renamed.Rules.Single(x => x.Rule.Id == Custom.Id).Activation.Enabled);
        Assert.ThrowsExactly<ReferencePolicyException>(() => evaluator.Validate(catalog, new() { Rules = [Custom with { Id = "other" }] }));
        Assert.ThrowsExactly<ReferencePolicyException>(() => evaluator.Validate(Resolve(new() { Rules = [Custom] }), catalog.Local));
        Assert.ThrowsExactly<ReferencePolicyException>(() => evaluator.Validate(Resolve(new()), new() { Rules = [Custom with { Id = "builtin.other" }] }));
        var retired = evaluator.Validate(renamed, new() { Rules = [Custom with { Retired = true }] });
        Assert.ThrowsExactly<ReferencePolicyException>(() => evaluator.Validate(retired, catalog.Local));
    }

    [TestMethod]
    public void SimulationAndMatcherPreserveRepeatedValuesPunctuationAndTypes()
    {
        var policy = Resolve(new() { Rules = [Custom] });
        var text = $"Été ({Url}), {Url}. CLI-1234567890 [[v:17]]";
        var simulation = new ReferenceSimulator(evaluator).Simulate(policy,
            new(Workspace, JsonSerializer.Serialize(new { values = new object?[] { text, 1, null, false } }),
                ReferenceOrigin.Knowledge, true), TestContext.CancellationToken);
        var values = JsonDocument.Parse(simulation.Output).RootElement.GetProperty("values");
        Assert.AreEqual("Été ([[v:1]]), [[v:2]]. [[v:3]] [[v:17]]", values[0].GetString());
        Assert.AreEqual(1, values[1].GetInt32());
        Assert.AreEqual(JsonValueKind.Null, values[2].ValueKind);
        Assert.IsFalse(values[3].GetBoolean());
        Assert.HasCount(3, simulation.Matches);
        Assert.AreEqual("/values/0", simulation.Matches[2].Path);
        Assert.IsTrue(simulation.Explanations.Any(x => x.RuleId == "builtin.uuid" && x.Reason == "overlap"));
        Assert.HasCount(3, ReferenceMatcher.Match(text, policy, ReferenceOrigin.Knowledge));
        Assert.HasCount(1, ReferenceMatcher.Match("opaque", policy, ReferenceOrigin.FlowInputs, ReferencePresentation.Reference));
        Assert.IsEmpty(ReferenceMatcher.Match("opaque", policy, ReferenceOrigin.FlowInputs, ReferencePresentation.Reference, ReferencePresentation.Value));
    }

    [TestMethod]
    public void IsolationIsHypotheticalAndRefusesMalformedOrUnboundedInput()
    {
        var policy = Resolve(new() { IssuanceEnabled = false, Rules = [Custom], Policies = [new(Custom.Id, false)] });
        var tester = new ReferenceSimulator(evaluator);
        var sample = new ReferenceSimulationRequest(Workspace, "CLI-1234567890", ReferenceOrigin.UserMessages);
        var ct = TestContext.CancellationToken;
        Assert.AreEqual(sample.Input, tester.Simulate(policy, sample, ct).Output);
        Assert.AreEqual("[[v:1]]", tester.Simulate(policy, sample with { RuleId = Custom.Id }, ct).Output);
        Assert.ThrowsExactly<ReferencePolicyException>(() => tester.Simulate(policy, sample with { Json = true }, ct));
        Assert.ThrowsExactly<ReferencePolicyException>(() =>
            tester.Simulate(policy, sample with { Draft = Custom with { Pattern = "(" } }, ct));
        Assert.ThrowsExactly<ReferencePolicyException>(() =>
            tester.Simulate(policy, sample with { Input = new string('a', policy.Limits.MaximumInputLength + 1) }, ct));
        Assert.ThrowsExactly<OperationCanceledException>(() => tester.Simulate(policy, sample, new(true)));
    }

    [TestMethod]
    public void InstanceLimitsOverrideDeploymentDefaultsForMatchingAndSimulation()
    {
        var configured = new ReferencePolicyEvaluator(options: new() { Limits = new() { MaximumInputLength = 256, MaximumMatches = 2 } });
        var instance = configured.Resolve(ResourceScopeRef.Instance, "reviewed", new()
        {
            LimitOverrides = new Dictionary<ReferenceProcessingLimit, int> { [ReferenceProcessingLimit.MaximumInputLength] = 128 }
        }, []);
        var ancestors = new[] { new ScopedReferencePolicy(ResourceScopeRef.Instance, instance.Local) };
        var workspace = configured.Resolve(Workspace, "reviewed", new(), ancestors);
        Assert.AreEqual(128, workspace.Limits.MaximumInputLength);
        Assert.AreEqual(256, workspace.DeploymentLimits.MaximumInputLength);
        Assert.AreEqual(2, workspace.Limits.MaximumMatches);
        var input = new string('a', 129);
        var ct = TestContext.CancellationToken;
        var simulator = new ReferenceSimulator(configured);
        Assert.AreEqual("input_limit", Assert.ThrowsExactly<ReferencePolicyException>(() =>
            ReferenceMatcher.Match(input, workspace, ReferenceOrigin.ToolResults)).Code);
        Assert.AreEqual("input_limit", Assert.ThrowsExactly<ReferencePolicyException>(() =>
            simulator.Simulate(workspace, new(Workspace, input, ReferenceOrigin.ToolResults, RuleId: "builtin.url"), ct)).Code);
        Assert.AreEqual("instance_only", Assert.ThrowsExactly<ReferencePolicyException>(() => configured.Validate(workspace, instance.Local)).Code);
        Assert.AreEqual(256, configured.Validate(instance, new()).Limits.MaximumInputLength);
        var maximum = instance.MaximumLimits.MaximumInputLength;
        var oversized = new ReferencePolicyLayer
        {
            LimitOverrides = new Dictionary<ReferenceProcessingLimit, int> { [ReferenceProcessingLimit.MaximumInputLength] = maximum + 1 }
        };
        Assert.AreEqual("invalid_limits", Assert.ThrowsExactly<ReferencePolicyException>(() => configured.Validate(instance, oversized)).Code);
        var savedBeforeHostChange = configured.Resolve(ResourceScopeRef.Instance, "old", oversized, []);
        Assert.AreEqual(maximum, savedBeforeHostChange.Limits.MaximumInputLength);
        Assert.IsFalse(configured.Validate(savedBeforeHostChange, oversized with { IssuanceEnabled = false }).IssuanceEnabled);
        Assert.AreEqual(256, configured.Validate(savedBeforeHostChange, new()).Limits.MaximumInputLength);
    }

    [TestMethod]
    public void ASelectedEffectiveSimulationHonorsPolicyAndValidatesTheSelection()
    {
        var policy = Resolve(new());
        var tester = new ReferenceSimulator(evaluator);
        var ct = TestContext.CancellationToken;
        var request = new ReferenceSimulationRequest(Workspace, Url, ReferenceOrigin.UserMessages)
        {
            SelectedRuleIds = ["builtin.uuid"]
        };
        var report = tester.Simulate(policy, request, ct);
        Assert.IsFalse(report.Isolated);
        Assert.AreEqual("https://example.test/[[v:1]]", report.Output);
        Assert.AreEqual("builtin.uuid", report.Matches.Single().RuleId);
        Assert.AreEqual(Url, tester.Simulate(policy with { IssuanceEnabled = false }, request, ct).Output);
        Assert.ThrowsExactly<ReferencePolicyException>(() => tester.Simulate(policy, request with { RuleId = "builtin.url" }, ct));
        Assert.ThrowsExactly<ReferencePolicyException>(() => tester.Simulate(policy, request with { SelectedRuleIds = ["missing"] }, ct));
        Assert.ThrowsExactly<ReferencePolicyException>(() => tester.Simulate(policy, request with { SelectedRuleIds = ["builtin.url", "builtin.url"] }, ct));
    }

    [TestMethod]
    public void RunOverridesApplyOnlyToOptionalRulesAndRespectNewLocks()
    {
        var policy = Resolve(new());
        var individual = new ModelInputOverrides { DisabledRules = ["builtin.url"] };
        var all = new ModelInputOverrides { DisabledProcessors = ["references"], DisabledRules = ["builtin.url", "builtin.uuid"] };
        var individualPolicy = ModelInputOverridePolicy.Apply(policy, ModelInputOverridePolicy.Validate(individual, policy));
        Assert.AreEqual("builtin.uuid", ReferenceMatcher.Match(Url, individualPolicy, ReferenceOrigin.ToolResults).Single().RuleId);
        Assert.IsEmpty(ReferenceMatcher.Match(Url, ModelInputOverridePolicy.Apply(policy, ModelInputOverridePolicy.Validate(all, policy)),
            ReferenceOrigin.ToolResults));
        Assert.AreEqual("builtin.url", ReferenceMatcher.Match(Url, policy, ReferenceOrigin.ToolResults).Single().RuleId);

        var locked = Resolve(new() { Policies = [new("builtin.url", Contexts: new Dictionary<ReferenceOrigin, bool> { [ReferenceOrigin.ToolResults] = true })] });
        Assert.AreEqual("model_input_override_locked", Assert.ThrowsExactly<ModelInputOverrideException>(
            () => ModelInputOverridePolicy.Validate(individual, locked)).Code);
        Assert.AreEqual("model_input_override_locked", Assert.ThrowsExactly<ModelInputOverrideException>(
            () => ModelInputOverridePolicy.Validate(all, locked)).Code);
        Assert.AreEqual("builtin.url", ReferenceMatcher.Match(Url, ModelInputOverridePolicy.Apply(locked, all),
            ReferenceOrigin.ToolResults, binding: ReferencePresentation.Value).Single().RuleId);
        Assert.AreEqual("model_input_override_invalid", Assert.ThrowsExactly<ModelInputOverrideException>(() =>
            ModelInputOverridePolicy.Validate(new() { DisabledRules = ["unknown"] }, policy)).Code);
    }

    [TestMethod]
    public void IncompatiblePartialMandatorySpansCannotSilentlyExposeEitherValue()
    {
        var snapshot = Resolve(new()
        {
            Rules = [new("left", "Left", "abc"), new("right", "Right", "bcd")],
            Policies = [new("left", true), new("right", true)]
        });
        Assert.ThrowsExactly<ReferencePolicyException>(() =>
            ReferenceMatcher.Match("abcd", snapshot, ReferenceOrigin.UserMessages));
    }
}
