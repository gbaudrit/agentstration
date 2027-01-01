using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Agentstration.Identity;
using Agentstration.Infrastructure.Runtime;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    [DataRow(false, true, 65_536)]
    [DataRow(true, true, 65_536)]
    [DataRow(false, false, 65_536)]
    [DataRow(false, true, 256)]
    [DataRow(false, true, 800)]
    public async Task ReferenceScenarioUsesOnePolicyPerAuthorizedCallAndRendersOnlyForItsRecipient(bool streaming, bool capture, int captureLength)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var assignment = claim.Assignment;
        var scope = assignment.ExecutionScopeRef;
        var principal = Guid.NewGuid();
        var link = "https://nantes.example.test/rss/" + new string('a', 250) + "/article?id=1";
        var text = link + " " + link;
        var agent = new RuntimeExecutionAgentMaterial("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "prompt-agent", "Agent", "", "", "deterministic", ResourceNamespace.Default, []);
        var material = new RuntimeDirectAgentExecutionMaterial(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest, assignment.WorkspaceId, assignment.TenantId, principal, fixture.RunId,
            new() { Messages = [new(RuntimeMessageRole.User, text)] },
            new() { PersistModelPrompt = true, PersistModelInputBeforeReplacement = capture }, agent);
        var protector = new ReferenceTestProtector();
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, protector, fixture.Clock);
        var evaluator = new ReferencePolicyEvaluator();
        var live = new ScenarioPolicies(evaluator, scope);
        var simulator = new ReferenceSimulator(evaluator);
        var sample = new ReferenceSimulationRequest(scope, text, ReferenceOrigin.UserMessages);
        var preview = simulator.Simulate(live.Current, sample, default);
        Assert.HasCount(2, preview.Matches);
        var pipeline = new RuntimeModelInputPipeline([new RuntimeReferenceInputProcessor(registry)], live);
        using var model = new ReferenceEcho();
        var captureOptions = new ToolExecutionCaptureOptions { MaximumResponseLength = captureLength };
        using var gateway = new RuntimeWorkerOperationGateway(model, null!, null!, fixture.ExecutionStates, null!,
            null!, null!, null!, null!, fixture.Clock, new CurrentRequestContext(), NullLogger<RuntimeWorkerOperationGateway>.Instance,
            runtimeRuns: fixture.Runs, captures: new ToolResponseCaptures(fixture.ExecutionStates, null!), captureOptions: captureOptions);
        var execution = new RuntimeWorkerExecutionService(fixture.Service, new ControlledSuspensionMaterials(material, null),
            gateway, new(), fixture.LeaseGuards, protector, fixture.Clock, modelInputs: pipeline, modelCaptureOptions: captureOptions, references: registry);
        var turn = await fixture.Service.OpenTurnAsync(claim.Ownership, fixture.RunId, null, agent.ParticipantId, default);
        var user = new RuntimeGovernedModelMessage(RuntimeMessageRole.User, [new RuntimeGovernedModelText(text)]);
        var delivery = new RuntimeReferenceDelivery(registry, fixture.Assignments);
        var authorizations = 0;
        ValueTask Check(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            authorizations++;
            return ValueTask.CompletedTask;
        }
        RuntimeReferenceOutputReader Reader(Guid recipient) =>
            delivery.Open(scope, assignment.TargetKind, fixture.RunId, principal, recipient, Check);
        var reader = Reader(principal);
        string rendered;
        if (streaming)
        {
            var stream = await execution.StreamModelAsync(claim.Ownership, agent.ParticipantId, turn.Id, turn.AttemptId, [user], [], default);
            await using var updates = stream.GetAsyncEnumerator();
            Assert.IsTrue(await updates.MoveNextAsync());
            var first = ((RuntimeGovernedModelText)updates.Current.Contents.Single()).Text;
            var early = await reader.ReadAsync(first, false, default);
            Assert.AreEqual("Nantes ", early);
            Assert.AreEqual(0, authorizations);
            Assert.IsFalse(model.Completed);
            Assert.IsTrue(await updates.MoveNextAsync());
            var tail = ((RuntimeGovernedModelText)updates.Current.Contents.Single()).Text;
            rendered = early + await reader.ReadAsync(tail, true, default);
            Assert.IsFalse(await updates.MoveNextAsync());
        }
        else
        {
            var response = await execution.InvokeModelAsync(claim.Ownership, agent.ParticipantId, turn.Id, turn.AttemptId, [user], [], default);
            rendered = await reader.ReadAsync(((RuntimeGovernedModelText)response.Contents.Single()).Text, true, default);
        }
        Assert.AreEqual("Nantes " + text, rendered);
        Assert.AreEqual(2, authorizations);
        Assert.AreEqual(text, ((RuntimeGovernedModelText)user.Contents.Single()).Text);
        var sent = model.Inputs.Single();
        Assert.DoesNotContain(link, sent);
        var aliases = sent.Split(' ');
        Assert.HasCount(2, aliases);
        Assert.IsTrue(aliases.All(alias => alias.StartsWith("[[v:", StringComparison.Ordinal)));
        var denied = await Reader(Guid.NewGuid()).ReadAsync(sent, true, default);
        Assert.AreEqual("[unavailable] [unavailable]", denied);
        Assert.AreEqual(2, authorizations);

        // A hot suspension takes effect in the same Run. Existing evidence and handles survive.
        live.Suspend();
        Assert.AreEqual(text, simulator.Simulate(live.Current, sample, default).Output);
        await execution.InvokeModelAsync(claim.Ownership, agent.ParticipantId, turn.Id, turn.AttemptId, [user], [], default);
        Assert.AreEqual(2, live.Reads);
        Assert.AreEqual(text, model.Inputs[1]);
        Assert.AreEqual(link, await Reader(principal).ReadAsync(aliases[0], true, default));
        var suspendedRevision = live.Current.Revision;

        live.Resume();
        var newLink = link + "&item=2";
        var history = new RuntimeGovernedModelMessage(RuntimeMessageRole.Assistant,
            [new RuntimeGovernedModelText($"{aliases[0]} {newLink}")]);
        await execution.InvokeModelAsync(claim.Ownership, agent.ParticipantId, turn.Id, turn.AttemptId, [history], [], default);
        Assert.AreEqual(3, live.Reads);
        var resumedInput = model.Inputs[2];
        var resumedAliases = resumedInput.Split(' ');
        Assert.HasCount(2, resumedAliases);
        Assert.AreEqual(aliases[0], resumedAliases[0]);
        Assert.DoesNotContain(newLink, resumedInput);
        Assert.AreEqual($"{link} {newLink}", await Reader(principal).ReadAsync(resumedInput, true, default));

        await fixture.Service.RequestCancellationAsync(Workspace, assignment.Id, default);
        Assert.AreEqual(RuntimeReferenceDelivery.UnavailableValue, await Reader(principal).ReadAsync(aliases[0], true, default));
        var events = await fixture.Runs.ListEventsAsync(Workspace, fixture.RunId, 0, default);
        var calls = events.Select(item => item.ModelCall).OfType<RuntimeModelCall>().ToArray();
        Assert.HasCount(3, calls);
        Assert.HasCount(3, calls.Select(call => call.Id).Distinct().ToArray());
        Assert.IsTrue(calls.All(item => item.TurnAttemptId == turn.AttemptId));
        Assert.DoesNotContain(link, JsonSerializer.Serialize(events));
        Assert.AreEqual(12, calls[1].Usage.TotalTokens);
        var snapshots = await fixture.ExecutionStates.ListExactAsync(scope, fixture.RunId, "model-input-comparison", null, default);
        if (!capture)
        {
            Assert.IsEmpty(snapshots);
            Assert.IsTrue(calls.All(call => call.RetainedReplacementCount is null));
            return;
        }
        var retained = snapshots.Select(item => item.Payload.Deserialize<ModelInputComparison>(JsonSerializerOptions.Web)!)
            .ToDictionary(item => item.ModelCallId);
        var before = retained[calls[0].Id];
        Assert.AreEqual(preview.Revision, before.PolicyRevision);
        if (captureLength < 1000)
        {
            var kind = captureLength < text.Length ? ModelInputCaptureLimitKind.ObservationLength : ModelInputCaptureLimitKind.ComparisonLength;
            Assert.IsTrue(before.Truncated);
            Assert.AreEqual(new ModelInputCaptureLimit(kind, captureLength), before.CaptureLimits.Single());
            Assert.IsEmpty(before.Parts);
            Assert.AreEqual(0, calls[0].RetainedReplacementCount);
            return;
        }
        Assert.IsEmpty(before.CaptureLimits);
        Assert.AreEqual(2, calls[0].RetainedReplacementCount);
        var part = before.Parts.Single();
        Assert.AreEqual(text, part.Before);
        Assert.AreEqual(sent, part.Sent);
        CollectionAssert.AreEqual(preview.Matches.Select(match => match.RuleId).ToArray(),
            part.Changes.Select(match => match.RuleId).ToArray());
        var suspended = retained[calls[1].Id];
        Assert.IsFalse(suspended.ReplacementEnabled);
        Assert.AreEqual(suspendedRevision, suspended.PolicyRevision);
        Assert.AreEqual(text, suspended.Parts.Single().Sent);
        Assert.AreEqual(0, calls[1].RetainedReplacementCount);
        var resumed = retained[calls[2].Id];
        Assert.IsTrue(resumed.ReplacementEnabled);
        Assert.AreEqual(live.Current.Revision, resumed.PolicyRevision);
        Assert.AreEqual(resumedInput, resumed.Parts.Single().Sent);
        Assert.AreEqual(1, calls[2].RetainedReplacementCount);
    }

    [TestMethod]
    public async Task ReferenceScenarioValidatesResolvedJsonAndRejectsMissingFieldsAndExpiredAuthority()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var assignment = (await fixture.ClaimRequiredAsync()).Assignment;
        var principal = Guid.NewGuid();
        var run = new RuntimeReferenceRun(assignment.ExecutionScopeRef, fixture.RunId, assignment.Id, principal, false);
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, new ReferenceTestProtector(), fixture.Clock);
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{
                "customer":{"type":"string","maxLength":5,"x-agentstration.presentation":"reference"},
                "note":{"type":"string"}},"required":["customer"]}
            """);
        var agent = new RuntimeExecutionAgentMaterial("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "prompt-agent", "Agent", "", "", "deterministic", ResourceNamespace.Default, [])
        { OutputSchema = schema };
        var material = new RuntimeDirectAgentExecutionMaterial(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest, assignment.WorkspaceId, assignment.TenantId, principal, fixture.RunId,
            new() { Messages = [new(RuntimeMessageRole.User, "customer")] }, new(), agent);
        var finalizer = new RuntimeReferenceFinalizer(fixture.Runs, new ControlledSuspensionMaterials(material, null),
            registry, fixture.Clock);
        var handles = await registry.RegisterAsync(run, [
            new("ToolResults", "/customer", "C1234"), new("ToolResults", "/other", "too-long")], default);
        RuntimeAssignmentTerminalCommand Command(object payload) => new(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid())
        { Candidate = JsonSerializer.SerializeToElement(payload) };
        var valid = Command(new { customer = handles[0] });
        Assert.IsTrue(await finalizer.RequiresValidationAsync(assignment, valid, default));
        var accepted = await finalizer.ValidateAsync(assignment, valid, default);
        Assert.AreEqual(RuntimeAssignmentTerminalOutcome.Succeeded, accepted.Outcome);
        Assert.DoesNotContain("C1234", accepted.Candidate!.Value.GetRawText());
        var delivery = new RuntimeReferenceDelivery(registry, fixture.Assignments);
        var output = await delivery.RenderJsonAsync(accepted.Candidate.Value, run.Scope, assignment.TargetKind, fixture.RunId,
            principal, principal, _ => ValueTask.CompletedTask, default);
        Assert.AreEqual("C1234", output.GetProperty("customer").GetString());
        foreach (var invalid in new[]
        {
            Command(new { customer = handles[1] }), Command(new { note = handles[0] }),
            Command(new { customer = "[[v:missing]]" }), Command(new { customer = "[[s:protected]]" })
        })
        {
            var rejected = await finalizer.ValidateAsync(assignment, invalid, default);
            Assert.AreEqual(RuntimeAssignmentTerminalOutcome.Failed, rejected.Outcome);
            Assert.IsNull(rejected.Candidate);
            Assert.DoesNotContain("too-long", JsonSerializer.Serialize(rejected));
            Assert.DoesNotContain("[[", JsonSerializer.Serialize(rejected));
        }
        fixture.Clock.Advance(TimeSpan.FromDays(1));
        var expired = await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => finalizer.ValidateAsync(assignment, valid, default));
        Assert.AreEqual(RuntimeAssignmentErrorCodes.LeaseExpired, expired.Code);
    }

    [TestMethod]
    public async Task ReferenceScenarioSeparatesStructuredFieldsHistoryPreparedContextAndToolOverrides()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var run = new RuntimeReferenceRun(claim.Assignment.ExecutionScopeRef, fixture.RunId, claim.Assignment.Id, Guid.NewGuid(), false);
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, new ReferenceTestProtector(), fixture.Clock);
        var retained = (await registry.RegisterAsync(run, [new("UserMessages", "/previous", "C1234")], default)).Single();
        var spoof = $"[[v:{Guid.NewGuid():N}]]";
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{
                "customer":{"type":"string","x-agentstration.presentation":"reference"},
                "link":{"type":"string"},"score":{"type":"number"}}}
            """);
        var tool = new RuntimeExecutionToolMaterial("feed", ResourceNamespace.Default, "feed", null,
            schema, schema, false, null, null, null)
        {
            ReferencePresentationPreference = new Dictionary<string, string>(StringComparer.Ordinal) { ["/link"] = "value" }
        };
        var agent = new RuntimeExecutionAgentMaterial("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "prompt-agent", "Agent", "", "", "deterministic", ResourceNamespace.Default, [tool])
        {
            InputSchema = schema,
            ContextPreparations = [new("source", "stamp", tool, JsonSerializer.SerializeToElement(new { }), "/result", 1000)]
        };
        var observation = new RuntimeModelInputObservation(new()
        {
            PersistModelInputBeforeReplacement = true,
            PersistToolResponses = true,
            PersistModelPrompt = true
        }, 65536);
        var context = new RuntimeModelInputContext(run.Scope, run.PrincipalId, fixture.RunId, fixture.RunId, Guid.NewGuid(),
            Guid.NewGuid(), null, agent, false)
        { ReferenceRun = run, Comparison = observation };
        const string url = "https://nantes.example.test/latest";
        const string preparedUrl = "https://nantes.example.test/prepared";
        var source = JsonSerializer.SerializeToElement(new { customer = "opaque", link = url, score = 19 });
        var input = new RuntimeModelInput([
            new(RuntimeMessageRole.User, [new RuntimeGovernedModelText(source.GetRawText())]),
            new(RuntimeMessageRole.Assistant, [new RuntimeGovernedModelText(retained + " " + spoof),
                new RuntimeGovernedModelToolCall("call", tool.Name, JsonSerializer.SerializeToElement(new { }))]),
            new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult("call", source)])
        ], [preparedUrl]);
        var evaluator = new ReferencePolicyEvaluator();
        var processor = new RuntimeReferenceInputProcessor(registry);
        var initial = evaluator.Resolve(run.Scope, "1", new(), [new(ResourceScopeRef.Instance, new())]);
        var result = await processor.ProcessAsync(input, context with { Policy = initial }, default);
        var user = JsonSerializer.Deserialize<JsonElement>(((RuntimeGovernedModelText)result.Messages[0].Contents[0]).Text);
        var history = ((RuntimeGovernedModelText)result.Messages[1].Contents[0]).Text;
        var toolResult = ((RuntimeGovernedModelToolResult)result.Messages[2].Contents[0]).Result;
        Assert.AreEqual(19, user.GetProperty("score").GetInt32());
        StringAssert.StartsWith(user.GetProperty("customer").GetString()!, "[[v:");
        StringAssert.StartsWith(user.GetProperty("link").GetString()!, "[[v:");
        Assert.AreEqual(retained + " " + RuntimeReferenceStream.EscapeLiteral(spoof), history);
        StringAssert.StartsWith(toolResult.GetProperty("customer").GetString()!, "[[v:");
        Assert.AreEqual(url, toolResult.GetProperty("link").GetString());
        Assert.AreEqual("opaque", source.GetProperty("customer").GetString());
        StringAssert.StartsWith(result.PreparedContext.Single(), "[[v:");
        Assert.IsNotNull(observation.Snapshot);
        Assert.IsTrue(observation.Snapshot.Partial);
        Assert.DoesNotContain(preparedUrl, JsonSerializer.Serialize(observation.Snapshot));
        Assert.AreEqual("/customer", observation.Snapshot.Parts.Single(item => item.ToolCallId == "call").Changes.Single().Path);

        var enforced = new ReferencePolicyLayer { Policies = [new("builtin.url", true)] };
        var mandatory = evaluator.Resolve(run.Scope, "2", new(), [new(ResourceScopeRef.Instance, enforced)]);
        var next = await processor.ProcessAsync(input, context with { Policy = mandatory, Comparison = null }, default);
        var imposed = ((RuntimeGovernedModelToolResult)next.Messages[2].Contents[0]).Result;
        StringAssert.StartsWith(imposed.GetProperty("link").GetString()!, "[[v:");
    }

    [TestMethod]
    public async Task LargeRssToolResultsUseTheSameUrlRulesAsSimulation()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var assignment = (await fixture.ClaimRequiredAsync()).Assignment;
        var run = new RuntimeReferenceRun(assignment.ExecutionScopeRef, fixture.RunId, assignment.Id, Guid.NewGuid(), false);
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, new ReferenceTestProtector(), fixture.Clock);
        var tool = new RuntimeExecutionToolMaterial("http.get", ResourceNamespace.Default, "http.get", null,
            JsonSerializer.SerializeToElement(new { type = "object" }), null, false, null, null, null);
        var agent = new RuntimeExecutionAgentMaterial("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "prompt-agent", "Agent", "", "", "deterministic", ResourceNamespace.Default, [tool]);
        var evaluator = new ReferencePolicyEvaluator();
        var policy = evaluator.Resolve(run.Scope, "1", new(), [new(ResourceScopeRef.Instance, new())]);
        var context = new RuntimeModelInputContext(run.Scope, run.PrincipalId, fixture.RunId, fixture.RunId, Guid.NewGuid(),
            Guid.NewGuid(), null, agent, false)
        { ReferenceRun = run, Policy = policy };
        var url = "https://nantes.example.test/rss/" + new string('a', 250);
        var description = new string('x', 800);
        var items = Enumerable.Range(0, 100).Select(index => FormattableString.Invariant(
            $"<item><link>{url}/{index}</link><description>&lt;a href=\"{url}/{index}\"&gt;{description}&lt;/a&gt;</description><source url=\"https://example.test/source\">Source</source></item>"));
        var rss = "<rss><channel>" + string.Concat(items) + "</channel></rss>";
        Assert.IsTrue(rss.Length > 138000);
        var preview = new ReferenceSimulator(evaluator).Simulate(policy,
            new(run.Scope, rss, ReferenceOrigin.ToolResults), default);
        Assert.HasCount(300, preview.Matches);

        var input = new RuntimeModelInput([
            new(RuntimeMessageRole.Assistant, [new RuntimeGovernedModelToolCall("call", tool.Name, JsonSerializer.SerializeToElement(new { }))]),
            new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult("call", JsonSerializer.SerializeToElement(new
            {
                mediaType = "application/xml",
                content = rss
            }))])
        ], []);
        var updated = await new RuntimeReferenceInputProcessor(registry).ProcessAsync(input, context, default);
        var payload = ((RuntimeGovernedModelToolResult)updated.Messages[1].Contents[0]).Result;
        var sent = payload.GetProperty("content").GetString()!;
        Assert.AreEqual("application/xml", payload.GetProperty("mediaType").GetString());
        Assert.DoesNotContain("https://", sent);
        Assert.HasCount(preview.Matches.Count, sent.Split("[[v:", StringSplitOptions.None).Skip(1).ToArray());
        var firstLink = XDocument.Parse(sent).Descendants("link").First().Value;
        var reducedCapacity = policy.Limits with { MaximumEntriesPerRun = 1 };
        var rejected = await Assert.ThrowsExactlyAsync<RuntimeGovernedOperationException>(() =>
            registry.RegisterAsync(run, [new("ToolResults", "another-result", "https://example.test/another")], default, reducedCapacity));
        Assert.AreEqual("reference_limit", rejected.Code);
        Assert.AreEqual(url + "/0", await registry.ResolveAsync(run, firstLink[4..^2], default));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ARealModelCallHonorsRunOverridesAndReappliesAPolicyThatBecomesMandatory(bool flow)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var tenant = Guid.NewGuid();
        if (flow)
            await fixture.Service.CreateAsync(Workspace, tenant, RuntimeAssignmentTargetKind.FlowRun,
                fixture.RunId, "microsoft-agent-framework", "1.0", "1.0", "material", "digest", default);
        else
            await fixture.CreateAssignmentAsync();
        var claim = await fixture.ClaimRequiredAsync();
        var assignment = claim.Assignment;
        var scope = assignment.ExecutionScopeRef;
        const string url = "https://example.test/a";
        const string uuid = "50a75c8a-8da8-4828-b5c1-c8317700b989";
        var text = $"{url} {uuid}";
        var overrides = new ModelInputOverrides { DisabledRules = ["builtin.url"] };
        var agent = new RuntimeExecutionAgentMaterial("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "prompt-agent", "Agent", "", "", "deterministic", ResourceNamespace.Default, []);
        var empty = JsonSerializer.SerializeToElement(new { });
        var principal = Guid.NewGuid();
        RuntimeExecutionMaterial material = flow
            ? new RuntimeRootFlowExecutionMaterial(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
                assignment.ExecutionMaterialDigest, assignment.WorkspaceId, assignment.TenantId, principal, fixture.RunId,
                "flow", "default", "1.0.0", "hash", empty, empty, [agent])
            {
                ContextParticipants = new Dictionary<string, IReadOnlyList<string>> { ["review"] = [agent.ParticipantId] },
                ModelInputOverrides = overrides
            }
            : new RuntimeDirectAgentExecutionMaterial(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
                assignment.ExecutionMaterialDigest, assignment.WorkspaceId, assignment.TenantId, principal, fixture.RunId,
                new() { Messages = [new(RuntimeMessageRole.User, text)] }, new() { ModelInputOverrides = overrides }, agent);
        var protector = new ReferenceTestProtector();
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, protector, fixture.Clock);
        var live = new ScenarioPolicies(new(), scope);
        IRuntimeExecutionMaterialResolver materials = material is RuntimeRootFlowExecutionMaterial flowMaterial
            ? new ContextFlowResolver(flowMaterial)
            : new ControlledSuspensionMaterials((RuntimeDirectAgentExecutionMaterial)material, null);
        var execution = new RuntimeWorkerExecutionService(fixture.Service, materials, fixture.Operations,
            new(), fixture.LeaseGuards, protector, fixture.Clock,
            modelInputs: new([new RuntimeReferenceInputProcessor(registry)], live), references: registry);
        var step = flow ? await execution.OpenStepExecutionAsync(claim.Ownership, Guid.NewGuid(), fixture.RunId, "1.0.0", "hash", "review", default) : null;
        var turn = await execution.OpenTurnAsync(claim.Ownership, Guid.NewGuid(), fixture.RunId, step?.Id, agent.ParticipantId, default);
        var requests = new List<string>();
        fixture.Operations.ModelResponse = request =>
        {
            requests.Add(((RuntimeGovernedModelText)request.Messages.Single().Contents.Single()).Text);
            return new RuntimeGovernedModelResponse([], null, null, null, null);
        };
        var messages = new RuntimeGovernedModelMessage[] { new(RuntimeMessageRole.User, [new RuntimeGovernedModelText(text)]) };
        await execution.InvokeModelAsync(claim.Ownership, agent.ParticipantId, turn.Id, turn.AttemptId, messages, [], default);
        Assert.StartsWith(url + " [[v:", requests.Single());
        Assert.DoesNotContain(uuid, requests[0]);

        live.RequireUrls();
        await execution.InvokeModelAsync(claim.Ownership, agent.ParticipantId, turn.Id, turn.AttemptId, messages, [], default);
        Assert.DoesNotContain(url, requests[1]);
        Assert.DoesNotContain(uuid, requests[1]);
    }

    private sealed class ScenarioPolicies(ReferencePolicyEvaluator evaluator, ResourceScopeRef scope) : IRuntimeReferencePolicies
    {
        public int Reads { get; private set; }
        public ReferencePolicySnapshot Current { get; private set; } =
            evaluator.Resolve(scope, "enabled", new(), [new(ResourceScopeRef.Instance, new())]);

        public void RequireUrls() => Current = evaluator.Resolve(scope, "required", new(),
            [new(ResourceScopeRef.Instance, new() { Policies = [new("builtin.url", true)] })]);

        public void Suspend() => Current = evaluator.Resolve(scope, "suspended", new(),
            [new(ResourceScopeRef.Instance, new() { IssuanceEnabled = false })]);

        public void Resume() => Current = evaluator.Resolve(scope, "resumed", new(), [new(ResourceScopeRef.Instance, new())]);

        public Task<ReferencePolicySnapshot> ReadAsync(ResourceScopeRef target, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.AreEqual(scope, target);
            Reads++;
            return Task.FromResult(Current);
        }

        public ReferencePolicySnapshot Validate(ReferencePolicySnapshot current, ReferencePolicyLayer replacement) => throw new NotSupportedException();
        public Task<ReferencePolicySnapshot> WriteAsync(ResourceScopeRef target, string revision, ReferencePolicyLayer replacement,
            CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class ReferenceEcho : IChatClientResolver, IChatClient
    {
        public List<string> Inputs { get; } = [];
        public bool Completed { get; private set; }
        public ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IChatClient>(this);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Inputs.Add(messages.Single().Text);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Nantes " + Inputs[^1]))
            {
                Usage = new() { InputTokenCount = 10, OutputTokenCount = 2, TotalTokenCount = 12 }
            });
        }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await GetResponseAsync(messages, options, cancellationToken);
            var text = response.Messages.Single().Text;
            const int split = 11;
            yield return new ChatResponseUpdate(ChatRole.Assistant, text[..split]);
            yield return new ChatResponseUpdate(ChatRole.Assistant, text[split..]);
            Completed = true;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
