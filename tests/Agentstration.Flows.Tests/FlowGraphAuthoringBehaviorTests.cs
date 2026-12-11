using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Resources;
using static Agentstration.TestFixtures.FlowAuthoringGraphFixtures;

namespace Agentstration.Flows.Tests;

[TestClass]
public sealed class FlowGraphAuthoringBehaviorTests
{
    [TestMethod]
    [TestCategory("Component")]
    [DataRow("\"${transition.output.content}\"")]
    [DataRow("{\"title\":\"Nantes\"}")]
    public async Task CalledTextFlowAcceptsASelectedTextPropertyOrSerializableObject(string mapping)
    {
        var resolver = new FlowCallResolverStub(new(new("text-child"), "1.0.0", FlowInputValues.StringSchema, FlowInputValues.StringSchema));
        var graph = Graph(new FlowCallStepDefinition { Name = "text", Flow = new("text-child"), InputMapping = JsonSerializer.Deserialize<JsonElement>(mapping) });
        var result = await new FlowGraphValidator(resolver).ValidateAsync(graph,
            new FlowValidationContext(true, TestScope.WorkspaceId, new("parent")), default);
        Assert.IsTrue(result.IsValid, string.Join(Environment.NewLine, result.Issues.Select(issue => issue.Message)));
    }

    [TestMethod]
    [TestCategory("Component")]
    public void NamedOutputsRoundTripThroughJsonAndYamlAndExposeEffectiveSchemas()
    {
        var successSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { answer = new { type = "string" } } });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new OutputFlowStepDefinition
                {
                    Name = "approved",
                    DisplayName = "Approved",
                    Outcome = FlowOutputOutcome.Success,
                    Schema = successSchema,
                    OutputMapping = JsonSerializer.SerializeToElement("${transition.output}")
                },
                new OutputFlowStepDefinition
                {
                    Name = "rejected",
                    DisplayName = "Rejected",
                    Outcome = FlowOutputOutcome.Error,
                    Code = "REJECTED",
                    Message = "The request was rejected."
                }
            ],
            Transitions = [new("input-approved", "input", "completed", "approved")]
        };

        var json = JsonSerializer.Serialize(graph, JsonOptions);
        var jsonRestored = JsonSerializer.Deserialize<FlowGraphDefinition>(json, JsonOptions)!;
        var yaml = FlowDraftService.ToYaml(graph);
        var yamlRestored = new FlowDraftService(null!, null!, null!, TimeProvider.System).ParseSource(yaml, "yaml");

        CollectionAssert.AreEquivalent(new[] { "approved", "rejected" }, jsonRestored.GetOutputs().Select(output => output.Name).ToArray());
        Assert.AreEqual(FlowOutputOutcome.Success, jsonRestored.GetOutputs().Single(output => output.Name == "approved").Outcome);
        Assert.AreEqual("string", yamlRestored.GetOutputs().Single(output => output.Name == "approved").Schema?.GetProperty("properties").GetProperty("answer").GetProperty("type").GetString());
        StringAssert.Contains(json, "\"outcome\":\"success\"");
        StringAssert.Contains(yaml, "outcome: success");
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task OutputSchemaInferenceRejectsIncompatibleIncomingContracts()
    {
        var firstSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { first = new { type = "string" } } });
        var secondSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { second = new { type = "number" } } });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "first",
            Steps =
            [
                new InputFlowStepDefinition { Name = "first", Schema = firstSchema },
                new InputFlowStepDefinition { Name = "second", Schema = secondSchema },
                new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success }
            ],
            Transitions =
            [
                new("first-completed", "first", "completed", "completed"),
                new("second-completed", "second", "completed", "completed")
            ]
        };

        var result = await new FlowGraphValidator(new FlowCallResolverStub(null!)).ValidateAsync(
            graph,
            new FlowValidationContext(ResolveResources: false),
            default);

        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "flow_output_schema_ambiguous"));
        Assert.IsNull(graph.GetOutputs().Single(output => output.Name == "completed").Schema);
    }

    [TestMethod]
    [TestCategory("Component")]
    public void FlowCallRoundTripsThroughJsonAndYamlAndContributesToTheDefinitionHash()
    {
        var graph = Graph(new FlowCallStepDefinition
        {
            Name = "analyze",
            Flow = new("news-analysis", FlowCallVersionStrategy.Exact, "2.1.0", new("pack.news")),
            InputMapping = JsonSerializer.SerializeToElement(new { article = "${input.article}" })
        });

        var json = JsonSerializer.Serialize(graph, JsonOptions);
        var restored = JsonSerializer.Deserialize<FlowGraphDefinition>(json, JsonOptions)!;
        var yaml = FlowDraftService.ToYaml(graph);
        var parser = new FlowDraftService(null!, null!, null!, TimeProvider.System);
        var yamlRestored = parser.ParseSource(yaml, "yaml");

        StringAssert.Contains(json, "\"type\":\"flow\"");
        StringAssert.Contains(json, "\"versionStrategy\":\"exact\"");
        var call = Assert.IsInstanceOfType<FlowCallStepDefinition>(restored.Steps[1]);
        Assert.AreEqual(FlowCallVersionStrategy.Exact, call.Flow.VersionStrategy);
        Assert.AreEqual("pack.news", call.Flow.Namespace?.Value);
        Assert.AreEqual(FlowDefinitionHash.Compute(graph), FlowDefinitionHash.Compute(yamlRestored));
        Assert.AreNotEqual(FlowDefinitionHash.Compute(graph), FlowDefinitionHash.Compute(graph with
        {
            Steps = graph.Steps.Select(step => step is FlowCallStepDefinition current
                ? current with { Flow = current.Flow with { Version = "2.2.0" } }
                : step).ToArray()
        }));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task FlowCallValidationUsesWorkspaceVersionSchemasAndRejectsIncompatibleMappings()
    {
        var inputSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { article = new { type = "string" }, locale = new { type = "string" } },
            required = new[] { "article" }
        });
        var resolver = new FlowCallResolverStub(new(new("analysis", new("pack.news")), "3.0.0", inputSchema, JsonSerializer.SerializeToElement(new { type = "object" })));
        var graph = Graph(new FlowCallStepDefinition
        {
            Name = "analyze",
            Flow = new("analysis", FlowCallVersionStrategy.Active, Namespace: new("pack.news")),
            InputMapping = JsonSerializer.SerializeToElement(new { unexpected = "${input.article}" })
        });

        var result = await new FlowGraphValidator(resolver).ValidateAsync(
            graph,
            new FlowValidationContext(true, TestScope.WorkspaceId, new("parent")),
            default);

        Assert.IsFalse(result.IsValid);
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "flow_input_mapping_unknown"));
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "flow_input_mapping_required"));
        Assert.AreEqual(TestScope.WorkspaceId, resolver.WorkspaceId);
        Assert.AreEqual(ResourceNamespace.Default, resolver.OwnerNamespace);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("${input}")]
    [DataRow("${transition.output}")]
    public async Task FlowCallValidationAcceptsCompleteInputPassthrough(string inputMapping)
    {
        var inputSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { article = new { type = "string" } },
            required = new[] { "article" }
        });
        var resolver = new FlowCallResolverStub(new(new("analysis"), "3.0.0", inputSchema, JsonSerializer.SerializeToElement(new { type = "object" })));
        var graph = Graph(new FlowCallStepDefinition
        {
            Name = "analyze",
            Flow = new("analysis"),
            InputMapping = JsonSerializer.SerializeToElement(inputMapping)
        });

        var result = await new FlowGraphValidator(resolver).ValidateAsync(
            graph,
            new FlowValidationContext(true, TestScope.WorkspaceId, new("parent")),
            default);

        Assert.IsTrue(result.IsValid, string.Join(Environment.NewLine, result.Issues.Select(issue => issue.Message)));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task FlowCallValidationRejectsTransitionsThatDoNotMatchNamedOutputs()
    {
        var outputs = new[]
        {
            new FlowOutputDefinition("completed", "Completed", FlowOutputOutcome.Success, null),
            new FlowOutputDefinition("error", "Error", FlowOutputOutcome.Error, null)
        };
        var resolver = new FlowCallResolverStub(new(new("analysis"), "3.0.0", null, null, outputs));
        var graph = Graph(new FlowCallStepDefinition { Name = "analyze", Flow = new("analysis") });
        graph = graph with
        {
            Transitions = graph.Transitions
                .Select(transition => transition.Id == "call-output" ? transition with { Event = "failed" } : transition)
                .ToArray()
        };

        var result = await new FlowGraphValidator(resolver).ValidateAsync(
            graph,
            new FlowValidationContext(true, TestScope.WorkspaceId, new("parent")),
            default);

        var issue = result.Issues.Single(issue => issue.Code == "transition_event_invalid");
        Assert.AreEqual("call-output", issue.TransitionId);
        Assert.AreEqual("analyze", issue.StepId);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task FlowCallValidationAcceptsRenamedErrorOutputAndRequiresItsConnection()
    {
        var outputs = new[]
        {
            new FlowOutputDefinition("completed", "Completed", FlowOutputOutcome.Success, null),
            new FlowOutputDefinition("Validation", "Validation", FlowOutputOutcome.Error, null)
        };
        var resolver = new FlowCallResolverStub(new(new("analysis"), "3.0.0", null, null, outputs));
        var graph = Graph(new FlowCallStepDefinition { Name = "analyze", Flow = new("analysis") });
        graph = graph with
        {
            Transitions = graph.Transitions
                .Select(transition => transition.Id == "call-error" ? transition with { Event = "Validation" } : transition)
                .ToArray()
        };

        var connected = await new FlowGraphValidator(resolver).ValidateAsync(
            graph,
            new FlowValidationContext(true, TestScope.WorkspaceId, new("parent")),
            default);

        Assert.IsFalse(connected.Issues.Any(issue => issue.Code is "transition_event_invalid" or "error_transition_required"));

        var disconnected = await new FlowGraphValidator(resolver).ValidateAsync(
            graph with { Transitions = graph.Transitions.Where(transition => transition.Id != "call-error").ToArray() },
            new FlowValidationContext(true, TestScope.WorkspaceId, new("parent")),
            default);

        Assert.IsTrue(disconnected.Issues.Any(issue => issue.Code == "error_transition_required" && issue.StepId == "analyze"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("empty")]
    [DataRow("sequential")]
    public void NewDraftTemplatesUseTheIncomingTransitionOutput(string template)
    {
        var graph = FlowDraftTemplates.Create(template);
        var output = graph.Steps.OfType<OutputFlowStepDefinition>().Single(step => step.Outcome is not FlowOutputOutcome.Error);
        var error = graph.Steps.OfType<OutputFlowStepDefinition>().Single(step => step.Outcome == FlowOutputOutcome.Error);

        Assert.AreEqual("${transition.output}", output.OutputMapping?.GetString());
        Assert.AreEqual("error", error.Name);
    }

    [TestMethod]
    [TestCategory("Component")]
    public void RepeatRoundTripsThroughJsonAndYamlAndContributesToTheDefinitionHash()
    {
        var graph = RepeatGraph(3);

        var json = JsonSerializer.Serialize(graph, JsonOptions);
        var restored = JsonSerializer.Deserialize<FlowGraphDefinition>(json, JsonOptions)!;
        var yaml = FlowDraftService.ToYaml(graph);
        var yamlRestored = new FlowDraftService(null!, null!, null!, TimeProvider.System).ParseSource(yaml, "yaml");

        StringAssert.Contains(json, "\"type\":\"repeat\"");
        var repeat = Assert.IsInstanceOfType<RepeatFlowStepDefinition>(restored.Steps[1]);
        Assert.AreEqual(3, repeat.MaximumIterations);
        Assert.AreEqual("${steps.read.output.endOfContent == true}", repeat.Until);
        Assert.AreEqual(
            FlowDefinitionHash.Compute(graph),
            FlowDefinitionHash.Compute(yamlRestored),
            $"{json}{Environment.NewLine}{JsonSerializer.Serialize(yamlRestored, JsonOptions)}");
        Assert.AreNotEqual(FlowDefinitionHash.Compute(graph), FlowDefinitionHash.Compute(RepeatGraph(4)));
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(0)]
    [DataRow(1001)]
    public async Task RepeatValidationRejectsAnUnsafeIterationLimit(int maximumIterations)
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { offset = new { type = "integer" } },
            required = new[] { "offset" }
        });
        var resolver = new FlowCallResolverStub(new(new("chunk-reader"), "1.0.0", schema, JsonSerializer.SerializeToElement(new { type = "object" })));

        var result = await new FlowGraphValidator(resolver).ValidateAsync(
            RepeatGraph(maximumIterations),
            new FlowValidationContext(true, TestScope.WorkspaceId, new("parent")),
            default);

        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "flow_repeat_iterations_invalid"));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task TypedGraphValidationReportsStructuralAndExpressionIssues()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new ConditionFlowStepDefinition { Name = "decision", Mode = "Advanced", Expression = "${system.now()}" },
                new OutputFlowStepDefinition { Name = "output" }
            ],
            Transitions =
            [
                new("to-decision", "input", "completed", "decision"),
                new("cycle", "decision", "true", "input")
            ]
        };

        var result = await new FlowGraphValidator(new ExistingResourceResolver()).ValidateAsync(graph, new FlowValidationContext(false), default);

        Assert.IsFalse(result.IsValid);
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "expression_invalid" && issue.StepId == "decision"));
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "flow_cycle_not_supported"));
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "step_unreachable" && issue.StepId == "output"));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task TypedGraphValidationResolvesAnExactlyScopedAgentReferenceWithoutFallingBackToItsName()
    {
        var scopeRef = ResourceScopeRef.Tenant(Guid.NewGuid());
        var resolver = new ExactAgentResourceResolver(scopeRef, "duplicate-agent");
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition
                {
                    Name = "agent",
                    Agent = new FlowResourceReference("duplicate-agent", ScopeRef: scopeRef)
                },
                new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success },
                new OutputFlowStepDefinition { Name = "error", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-completed", "agent", "success", "completed"),
                new("agent-error", "agent", "error", "error")
            ]
        };

        var result = await new FlowGraphValidator(resolver).ValidateAsync(graph, new(), default);

        Assert.IsTrue(result.IsValid);
        Assert.AreEqual(1, resolver.ExactCalls);
        Assert.AreEqual(0, resolver.UnscopedCalls);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ArtifactOutputIsValidatedAndRoundTripsAsPartOfExecutableSteps()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition
                {
                    Name = "input",
                    ArtifactOutput = new() { FileName = "not-allowed.json" }
                },
                new ToolFlowStepDefinition
                {
                    Name = "fetch",
                    Tool = new("http.get"),
                    ArtifactOutput = new()
                    {
                        FileName = "response.json",
                        MediaType = "application/json",
                        ContentMapping = JsonSerializer.SerializeToElement("${step.output.body}"),
                        StorageFlow = new("artifact-storage-filesystem-write-builtin",
                            FlowCallVersionStrategy.Active, Namespace: ResourceNamespace.Default),
                        Clean = FlowStepArtifactCleanupMode.Always
                    }
                },
                new OutputFlowStepDefinition { Name = "output" }
            ],
            Transitions =
            [
                new("to-fetch", "input", "completed", "fetch"),
                new("to-output", "fetch", "success", "output"),
                new("fetch-error", "fetch", "error", "output")
            ]
        };

        var result = await new FlowGraphValidator(new ExistingResourceResolver())
            .ValidateAsync(graph, new FlowValidationContext(false), default);

        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "step_artifact_output_unsupported" && issue.StepId == "input"));
        Assert.IsFalse(result.Issues.Any(issue => issue.Code.StartsWith("step_artifact_", StringComparison.Ordinal) && issue.StepId == "fetch"));
        var json = JsonSerializer.Serialize(graph, JsonOptions);
        var restored = JsonSerializer.Deserialize<FlowGraphDefinition>(json, JsonOptions)!;
        var artifact = restored.Steps.OfType<ToolFlowStepDefinition>().Single().ArtifactOutput!;
        Assert.AreEqual("response.json", artifact.FileName);
        Assert.AreEqual("application/json", artifact.MediaType);
        Assert.AreEqual("${step.output.body}", artifact.ContentMapping!.Value.GetString());
        Assert.AreEqual("artifact-storage-filesystem-write-builtin", artifact.StorageFlow!.ResourceId);
        Assert.AreEqual(FlowCallVersionStrategy.Active, artifact.StorageFlow.VersionStrategy);
        Assert.AreEqual(FlowStepArtifactCleanupMode.Always, artifact.Clean);
        var yaml = FlowDraftService.ToYaml(graph);
        var yamlRestored = new FlowDraftService(null!, null!, null!, TimeProvider.System).ParseSource(yaml, "yaml");
        StringAssert.Contains(yaml, "artifactOutput:");
        StringAssert.Contains(yaml, "clean: true");
        Assert.AreEqual(FlowDefinitionHash.Compute(graph), FlowDefinitionHash.Compute(yamlRestored));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task TypedGraphValidationRequiresEveryDeclaredErrorOutputToBeConnected()
    {
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "agent", Agent = new("sample-agent") },
                new ToolFlowStepDefinition { Name = "tool", Tool = new("sample-tool") },
                new FlowCallStepDefinition { Name = "child", Flow = new("sample-flow") },
                new OutputFlowStepDefinition { Name = "output" },
                new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-tool", "agent", "success", "tool"),
                new("tool-output", "tool", "success", "output")
            ]
        };
        var validator = new FlowGraphValidator(new ExistingResourceResolver());

        var missing = await validator.ValidateAsync(graph, new FlowValidationContext(false), default);

        CollectionAssert.AreEquivalent(
            new[] { "agent", "tool" },
            missing.Issues.Where(issue => issue.Code == "error_transition_required").Select(issue => issue.StepId).ToArray());

        var connected = await validator.ValidateAsync(graph with
        {
            Transitions =
            [
                .. graph.Transitions,
                new("agent-error", "agent", "error", "failure"),
                new("tool-error", "tool", "error", "failure"),
                new("child-error", "child", "error", "failure")
            ]
        }, new FlowValidationContext(false), default);

        Assert.IsFalse(connected.Issues.Any(issue => issue.Code == "error_transition_required"));
    }

    private sealed class FlowCallResolverStub(ResolvedFlowCall resolved) : IFlowResourceReferenceResolver
    {
        public WorkspaceId? WorkspaceId { get; private set; }
        public ResourceNamespace? OwnerNamespace { get; private set; }
        public Task<bool> ExistsAsync(string resourceId, ResourceNamespace? @namespace, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<ResolvedFlowCall?> ResolveFlowAsync(WorkspaceId workspaceId, ResourceNamespace ownerNamespace, FlowCallReference reference, CancellationToken cancellationToken)
        {
            WorkspaceId = workspaceId;
            OwnerNamespace = ownerNamespace;
            return Task.FromResult<ResolvedFlowCall?>(resolved);
        }
    }

    private sealed class ExactAgentResourceResolver(ResourceScopeRef expectedScopeRef, string expectedName)
        : IFlowResourceReferenceResolver
    {
        public int ExactCalls { get; private set; }
        public int UnscopedCalls { get; private set; }

        public Task<bool> ExistsAsync(string resourceId, ResourceNamespace? @namespace,
            CancellationToken cancellationToken)
        {
            UnscopedCalls++;
            return Task.FromResult(false);
        }

        public Task<bool> ExistsExactAsync(ResourceScopeRef scopeRef, string resourceId,
            ResourceNamespace? @namespace, CancellationToken cancellationToken)
        {
            ExactCalls++;
            return Task.FromResult(scopeRef == expectedScopeRef
                && resourceId == expectedName
                && (@namespace ?? ResourceNamespace.Default) == ResourceNamespace.Default);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static FlowRunScope TestScope { get; } = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), new(Guid.Parse("22222222-2222-2222-2222-222222222222")), Guid.Parse("33333333-3333-3333-3333-333333333333"));

    private sealed class ExistingResourceResolver : IFlowResourceReferenceResolver
    {
        public Task<bool> ExistsAsync(string resourceId, ResourceNamespace? @namespace, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
