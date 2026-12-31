using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Resources;
using Agentstration.Schemas;
using Moq;

namespace Agentstration.Flows.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class FlowToolStepTests
{
    [TestMethod]
    public async Task ToolRouteStepPinsAnExactToolSetVersionAndValidatesTheSelectedToolSchema()
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { query = new { type = "string" } },
            required = new[] { "query" }
        });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new ToolRouteFlowStepDefinition
                {
                    Name = "search",
                    ToolSet = new("docs", "1.0.0", ScopeRef: ResourceScopeRef.Instance),
                    Capability = "knowledge.search",
                    Route = "search",
                    ArgumentsMapping = JsonSerializer.SerializeToElement(new { query = "${input.query}" })
                },
                new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.search.output}") }
            ],
            Transitions =
            [
                new("input-search", "input", "completed", "search"),
                new("search-output", "search", "success", "output"),
                new("search-error", "search", "error", "output")
            ]
        };
        var yaml = FlowDraftService.ToYaml(graph);
        var restored = new FlowDraftService(null!, null!, null!, TimeProvider.System).ParseSource(yaml, "yaml");
        var route = Assert.IsInstanceOfType<ToolRouteFlowStepDefinition>(restored.Steps[1]);
        Assert.AreEqual("1.0.0", route.ToolSet.Version);
        Assert.AreEqual(ResourceScopeRef.Instance, route.ToolSet.ScopeRef);
        var result = await new FlowGraphValidator(new ToolResolver(schema)).ValidateAsync(
            restored, new(true, Workspace, new FlowId("parent")), default);
        Assert.IsTrue(result.IsValid, string.Join(Environment.NewLine, result.Issues.Select(issue => issue.Message)));
    }

    [TestMethod]
    public void YamlInputSchemaPreservesBooleanAndNumericConstraintTypes()
    {
        const string yaml = """
            entryStep: input
            inputSchema:
              type: object
              properties:
                prompt:
                  type: string
                  minLength: 1
                  maxLength: 16000
              required:
              - prompt
              additionalProperties: false
            steps:
            - type: input
              name: input
            transitions: []
            """;

        var graph = new FlowDraftService(null!, null!, null!, TimeProvider.System).ParseSource(yaml, "yaml");
        var schema = graph.InputSchema!.Value;
        var prompt = schema.GetProperty("properties").GetProperty("prompt");

        Assert.AreEqual(JsonValueKind.Number, prompt.GetProperty("minLength").ValueKind);
        Assert.AreEqual(1, prompt.GetProperty("minLength").GetInt32());
        Assert.AreEqual(JsonValueKind.Number, prompt.GetProperty("maxLength").ValueKind);
        Assert.AreEqual(16000, prompt.GetProperty("maxLength").GetInt32());
        Assert.AreEqual(JsonValueKind.False, schema.GetProperty("additionalProperties").ValueKind);
    }

    [TestMethod]
    public async Task ToolStepRoundTripsAndValidatesMappedSchema()
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { message = new { type = "string" } },
            required = new[] { "message" }
        });
        var graph = Graph(JsonSerializer.SerializeToElement(new { message = "${input.text}" }));
        var yaml = FlowDraftService.ToYaml(graph);
        var restored = new FlowDraftService(null!, null!, null!, TimeProvider.System).ParseSource(yaml, "yaml");
        var step = Assert.IsInstanceOfType<ToolFlowStepDefinition>(restored.Steps[1]);
        Assert.AreEqual("notification.send", step.Tool.ResourceId);
        Assert.AreEqual(ResourceScopeRef.Instance, step.Tool.ScopeRef);

        var validator = new FlowGraphValidator(new ToolResolver(schema));
        var valid = await validator.ValidateAsync(restored, new(true, Workspace, new FlowId("parent")), default);
        Assert.IsTrue(valid.IsValid, string.Join(Environment.NewLine, valid.Issues.Select(issue => issue.Message)));

        var invalid = Graph(JsonSerializer.SerializeToElement(new { unexpected = "value" }));
        var result = await validator.ValidateAsync(invalid, new(true, Workspace, new FlowId("parent")), default);
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "tool_argument_unknown"));
        Assert.IsTrue(result.Issues.Any(issue => issue.Code == "tool_argument_required"));
    }

    [TestMethod]
    public async Task ToolStepAcceptsTheCompleteIncomingTransitionOutput()
    {
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { message = new { type = "string" } },
            required = new[] { "message" }
        });
        var graph = Graph(JsonSerializer.SerializeToElement("${transition.output}"));

        var result = await new FlowGraphValidator(new ToolResolver(schema)).ValidateAsync(
            graph,
            new(true, Workspace, new FlowId("parent")),
            default);

        Assert.IsFalse(result.Issues.Any(issue => issue.Code.StartsWith("tool_argument_", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, result.Issues.Select(issue => issue.Message)));
    }

    [TestMethod]
    [DataRow(true, "string", null, true)]
    [DataRow(true, "integer", null, false)]
    [DataRow(false, "string", null, true)]
    [DataRow(false, "integer", null, false)]
    [DataRow(true, "string", "object", true)]
    [DataRow(true, "integer", "object", false)]
    [DataRow(true, "string", "string", false)]
    public async Task HandoffChecksBusinessFieldsBeforeTheRuntimeBindsOutputContract(
        bool passThrough, string type, string? explicitContractType, bool valid)
    {
        var input = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { title = new { type = "string" }, outputContract = new { type = "object" } },
            required = new[] { "title", "outputContract" },
            additionalProperties = false
        });
        var output = JsonSerializer.SerializeToElement(new { type = "string" });
        var properties = new Dictionary<string, object> { ["title"] = new { type } };
        if (explicitContractType is not null) properties["outputContract"] = new { type = explicitContractType };
        var producer = passThrough ? JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties,
            required = properties.Keys,
            additionalProperties = false
        }) : JsonSerializer.SerializeToElement(new { type });
        var tool = new ToolFlowStepDefinition
        {
            Name = "publish",
            Tool = new("publish") { InputSchema = input, OutputSchema = output },
            ArgumentsMapping = passThrough ? JsonSerializer.SerializeToElement("${transition.output}") : null
        };
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "writer", Agent = new("writer") { OutputSchema = producer } },
                tool, new OutputFlowStepDefinition { Name = "end", Schema = output }
            ],
            Transitions =
            [
                new("start", "input", "completed", "writer"), new("next", "writer", "success", "publish"),
                new("fail", "writer", "error", "end"), new("finish", "publish", "success", "end"),
                new("failed", "publish", "error", "end")
            ]
        };
        var result = await new FlowGraphValidator(new ToolResolver(input)).ValidateAsync(graph, new(true, Workspace, new FlowId("test")), default);
        Assert.AreEqual(valid, result.IsValid, string.Join(", ", result.Issues.Select(issue => issue.Code)));
        if (!valid) Assert.AreEqual("flow_agent_tool_contract_incompatible", result.Issues.Single().Code);

        var inferred = FlowDataContracts.AgentOutput(graph, "writer", "run", "agent:writer", null, null, null);
        Assert.IsNotNull(inferred?.Schema);
        if (passThrough)
            Assert.DoesNotContain("outputContract", inferred.Schema.Value.GetProperty("required").EnumerateArray().Select(field => field.GetString()));
        else
            Assert.IsTrue(JsonElement.DeepEquals(output, inferred.Schema.Value));
        var payload = DataContracts.ReadText(inferred, passThrough ? """{"title":"Test"}""" : "Test", "agent-output");
        var arguments = passThrough ? payload : JsonSerializer.SerializeToElement(new { title = payload });
        var contract = DataContracts.Declared(output, "tool-output");
        var bound = DataContracts.BindOutputParameter(arguments, input, contract, "tool-input");
        DataContracts.Validate(DataContracts.Declared(input, "tool-input"), bound, "tool-input");
        Assert.IsTrue(JsonElement.DeepEquals(output, bound.GetProperty("outputContract").GetProperty("schema")));
        var conflict = JsonSerializer.SerializeToElement(new { title = "Test", outputContract = new { } });
        Assert.AreEqual("data_contract_conflict", Assert.ThrowsExactly<DataContractException>(() =>
            DataContracts.BindOutputParameter(conflict, input, contract, "tool-input")).Code);
    }

    [TestMethod]
    [DataRow("allOf", "${transition.output}")]
    [DataRow("enum", "${steps.writer.output}")]
    public void InferredHandoffPreservesWholeObjectConstraintsOnOutputContract(string keyword, string mapping)
    {
        var output = JsonSerializer.SerializeToElement(new { type = "string" });
        var value = new { title = "Test", outputContract = new { schema = output } };
        var input = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = new { title = new { type = "string" }, outputContract = new { type = "object" } },
            ["required"] = new[] { "title" },
            ["additionalProperties"] = false,
            [keyword] = keyword == "enum" ? new[] { value } : new[] { new { required = new[] { "outputContract" } } }
        });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "writer",
            Steps =
            [
                new AgentFlowStepDefinition { Name = "writer", Agent = new("author") },
                new ToolFlowStepDefinition { Name = "send", Tool = new("send") { InputSchema = input, OutputSchema = output },
                    ArgumentsMapping = JsonSerializer.SerializeToElement(mapping) }
            ],
            Transitions = [new("handoff", "writer", "success", "send")]
        };
        var inferred = FlowDataContracts.AgentOutput(graph, "writer", "run", "agent:author", null, null, null);
        Assert.IsNotNull(inferred);
        var arguments = DataContracts.ReadText(inferred, JsonSerializer.Serialize(value), "agent-output");
        var bound = DataContracts.BindOutputParameter(arguments, input, DataContracts.Declared(output, "tool-output"), "tool-input");
        DataContracts.Validate(DataContracts.Declared(input, "tool-input"), bound, "tool-input");
        Assert.ThrowsExactly<DataContractException>(() => DataContracts.ReadText(inferred,
            JsonSerializer.Serialize(new { title = 42, value.outputContract }), "agent-output"));
    }

    [TestMethod]
    public void InferredHandoffPreservesLocalReferencesToTheOutputContractProperty()
    {
        var input = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"outputContract":{"type":"object"},"metadata":{"$ref":"#/properties/outputContract"}},
             "required":["metadata","outputContract"],"additionalProperties":false}
            """);
        var tool = new ToolFlowStepDefinition
        {
            Name = "send",
            Tool = new("send"),
            ArgumentsMapping = JsonSerializer.SerializeToElement("${transition.output}")
        };
        var inferred = DataContracts.Declared(FlowDataContracts.ToolHandoffInput(tool, "writer", input), "agent-output");
        Assert.IsNotNull(inferred);
        DataContracts.ReadText(inferred, """{"metadata":{}}""", "agent-output");
        Assert.ThrowsExactly<DataContractException>(() => DataContracts.ReadText(inferred, """{"metadata":42}""", "agent-output"));
    }

    [TestMethod]
    public async Task SingleToolParameterResolvesReferencesInTheOriginalDocument()
    {
        var input = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","$defs":{"Title":{"type":"string","minLength":1}},
             "properties":{"title":{"$ref":"#/$defs/Title"}},"required":["title"],"additionalProperties":false}
            """);
        var graph = HandoffGraph(input, null, null);
        var validation = await new FlowGraphValidator(new ToolResolver(input)).ValidateAsync(graph, new(true, Workspace, new FlowId("test")), default);
        Assert.IsTrue(validation.IsValid, string.Join(", ", validation.Issues.Select(issue => issue.Code)));
        var inferred = FlowDataContracts.AgentOutput(graph, "writer", "run", "agent:author", null, null, null);
        Assert.IsNotNull(inferred);
        var title = DataContracts.ReadText(inferred, "Test", "agent-output");
        DataContracts.Validate(DataContracts.Declared(input, "tool-input"), JsonSerializer.SerializeToElement(new { title }), "tool-input");
        Assert.ThrowsExactly<DataContractException>(() => DataContracts.ReadText(inferred, "", "agent-output"));

        var wrongType = JsonSerializer.SerializeToElement(new { type = "integer" });
        var incompatible = await new FlowGraphValidator(new ToolResolver(input)).ValidateAsync(
            HandoffGraph(input, wrongType, null), new(true, Workspace, new FlowId("test")), default);
        Assert.AreEqual("flow_agent_tool_contract_incompatible", incompatible.Issues.Single().Code);
    }

    [TestMethod]
    [DataRow("${transition.output}")]
    [DataRow("${steps.writer.output}")]
    public void InferredClosedArgumentsAcceptAnExactExplicitContractAndRejectConflicts(string mapping)
    {
        var input = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { title = new { type = "string" }, outputContract = new { type = "object" } },
            required = new[] { "title", "outputContract" },
            additionalProperties = false
        });
        var graph = HandoffGraph(input, null, JsonSerializer.SerializeToElement(mapping));
        var inferred = FlowDataContracts.AgentOutput(graph, "writer", "run", "agent:author", null, null, null);
        Assert.IsNotNull(inferred);
        var output = DataContracts.Declared(graph.Steps.OfType<ToolFlowStepDefinition>().Single().Tool.OutputSchema, "tool-output");
        var arguments = DataContracts.ReadText(inferred, """{"title":"Test","outputContract":{"schema":{"type":"string"}}}""", "agent-output");
        var bound = DataContracts.BindOutputParameter(arguments, input, output, "tool-input");
        Assert.IsTrue(JsonElement.DeepEquals(arguments, bound));
        DataContracts.Validate(DataContracts.Declared(input, "tool-input"), bound, "tool-input");
        var conflict = DataContracts.ReadText(inferred, """{"title":"Test","outputContract":{"schema":{"type":"integer"}}}""", "agent-output");
        Assert.AreEqual("data_contract_conflict", Assert.ThrowsExactly<DataContractException>(() =>
            DataContracts.BindOutputParameter(conflict, input, output, "tool-input")).Code);
        Assert.ThrowsExactly<DataContractException>(() => DataContracts.ReadText(inferred, """{"title":"Test","extra":1}""", "agent-output"));
        Assert.ThrowsExactly<DataContractException>(() => DataContracts.ReadText(inferred, """{"outputContract":{}}""", "agent-output"));
    }

    [TestMethod]
    [DataRow("no", false, true)]
    [DataRow("", false, false)]
    [DataRow("", true, true)]
    public async Task DraftChecksEveryAllowedTitleAgainstTheToolConstraint(string second, bool excludeEmpty, bool compatible)
    {
        var input = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { title = new { type = "string", minLength = 1 } },
            required = new[] { "title" },
            additionalProperties = false
        });
        var values = new[] { "yes", second };
        var title = excludeEmpty
            ? JsonSerializer.SerializeToElement(new { type = "string", @enum = values, minLength = 1 })
            : JsonSerializer.SerializeToElement(new { type = "string", @enum = values });
        var producer = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { title },
            required = new[] { "title" },
            additionalProperties = false
        });
        var graph = HandoffGraph(input, producer, JsonSerializer.SerializeToElement("${transition.output}"));
        var result = await new FlowGraphValidator(new ToolResolver(input)).ValidateAsync(graph, new(true, Workspace, new FlowId("test")), default);
        Assert.AreEqual(compatible, result.IsValid, string.Join(", ", result.Issues.Select(issue => issue.Code)));
        if (!compatible) Assert.AreEqual("flow_agent_tool_contract_incompatible", result.Issues.Single().Code);
    }

    private static FlowGraphDefinition HandoffGraph(JsonElement input, JsonElement? producer, JsonElement? mapping) => new()
    {
        EntryStep = "input",
        Steps =
        [
            new InputFlowStepDefinition { Name = "input" },
            new AgentFlowStepDefinition { Name = "writer", Agent = new("author") { OutputSchema = producer } },
            new ToolFlowStepDefinition { Name = "send", ArgumentsMapping = mapping,
                Tool = new("send") { InputSchema = input, OutputSchema = JsonSerializer.SerializeToElement(new { type = "string" }) } },
            new OutputFlowStepDefinition { Name = "done", Schema = JsonSerializer.SerializeToElement(new { type = "string" }) }
        ],
        Transitions = [new("start", "input", "completed", "writer"), new("next", "writer", "success", "send"),
            new("finish", "send", "success", "done"), new("error", "send", "error", "done"), new("failure", "writer", "error", "done")]
    };

    [TestMethod]
    [DataRow("pass-through", "integer", false)]
    [DataRow("pass-through", "string", true)]
    [DataRow("single", "integer", false)]
    [DataRow("single", "string", true)]
    [DataRow("custom", "integer", true)]
    [DataRow("conditional", "integer", true)]
    [DataRow("multiple", "integer", true)]
    public async Task DraftChecksOnlyUnambiguousAgentToolHandoffs(string route, string type, bool valid)
    {
        static JsonElement Title(string type) => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { title = new { type } },
            required = new[] { "title" }
        });
        var schema = Title("string");
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition
                {
                    Name = "agent",
                    Agent = route == "single"
                        ? new("author") { OutputContract = new() { Schema = JsonSerializer.SerializeToElement(new { type }) } }
                        : new("author") { OutputSchema = Title(type) }
                },
                new ToolFlowStepDefinition
                {
                    Name = "tool", Tool = new("publish") { InputSchema = schema },
                    ArgumentsMapping = route switch
                    {
                        "single" => null,
                        "custom" => JsonSerializer.SerializeToElement(new { title = "custom" }),
                        _ => JsonSerializer.SerializeToElement("${transition.output}")
                    }
                },
                new OutputFlowStepDefinition { Name = "output", Schema = schema },
                new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("start", "input", "completed", "agent"),
                new("handoff", "agent", "success", "tool", route == "conditional" ? "${transition.output.accepted}" : null),
                new("agent-error", "agent", "error", "failure"),
                new("finish", "tool", "success", "output"),
                new("tool-error", "tool", "error", "failure")
            ]
        };
        if (route == "multiple")
            graph = graph with { Transitions = [.. graph.Transitions, new("alternate", "agent", "success", "output")] };

        var validator = new FlowGraphValidator(new ToolResolver(schema));
        foreach (var resolve in new[] { true, false })
        {
            var result = await validator.ValidateAsync(graph, new(resolve, Workspace, new FlowId("parent")), default);
            Assert.AreEqual(valid, result.IsValid, string.Join(Environment.NewLine, result.Issues.Select(issue => issue.Message)));
            if (!valid)
            {
                var issue = result.Issues.Single(issue => issue.Code == "flow_agent_tool_contract_incompatible");
                Assert.AreEqual("agent", issue.StepId);
            }
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task DraftResolvesAgentAndToolContractsWhenTheReferencesHaveNoSchemas(bool routed, bool ambiguous)
    {
        var owner = ResourceScopeRef.Workspace(Workspace.Value);
        var flow = new FlowId("parent");
        var agents = new Mock<IFlowAgentReferenceResolver>(MockBehavior.Strict);
        var target = new FlowResourceReference("author", Version: 3);
        agents.Setup(value => value.PreviewOutputSchemaAsync(owner, flow.Namespace, target, default))
            .ReturnsAsync(JsonSerializer.SerializeToElement(new { type = "integer" }));
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { title = new { type = "string" } } });
        var router = new RouterFlowStepDefinition
        {
            Name = "router",
            Candidates = [new("author", target)],
            Fallback = target with { Version = ambiguous ? 4 : 3 }
        };
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                .. routed ? new[] { router } : [],
                new ToolFlowStepDefinition { Name = "tool", Tool = new("publish") },
                new AgentFlowStepDefinition { Name = "agent", Agent = routed ? new("${steps.router.output.selectedAgent}") : target },
                new OutputFlowStepDefinition { Name = "output" }
            ],
            Transitions =
            [
                new("start", "input", "completed", routed ? "router" : "agent"),
                .. routed ? new[] { new FlowTransitionDefinition("route", "router", "selected", "agent") } : [],
                new("handoff", "agent", "success", "tool"),
                new("agent-error", "agent", "error", "output"),
                new("finish", "tool", "success", "output"),
                new("tool-error", "tool", "error", "output")
            ]
        };
        var validator = new FlowGraphValidator(new ToolResolver(schema), constraintAgents: agents.Object);
        var result = await validator.ValidateAsync(graph, new(true, Workspace, flow) { OwnerScopeRef = owner }, default);
        if (ambiguous) Assert.IsTrue(result.IsValid, string.Join(", ", result.Issues.Select(issue => issue.Code)));
        else Assert.AreEqual("flow_agent_tool_contract_incompatible", result.Issues.Single().Code);
        agents.Verify(value => value.PreviewOutputSchemaAsync(owner, flow.Namespace, target, default),
            ambiguous ? Times.Never() : Times.Once());
    }

    [TestMethod]
    public async Task AgentAndToolTransitionsRejectLegacyOutcomeEvents()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "agent", Agent = new("assistant") },
                new ToolFlowStepDefinition { Name = "tool", Tool = new("notification.send") },
                new OutputFlowStepDefinition { Name = "output" }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-tool", "agent", "completed", "tool"),
                new("tool-output", "tool", "failed", "output")
            ]
        };

        var result = await new FlowGraphValidator(new ToolResolver(schema)).ValidateAsync(
            graph,
            new(true, Workspace, new FlowId("parent")),
            default);

        CollectionAssert.AreEquivalent(
            new[] { "agent-tool", "tool-output" },
            result.Issues.Where(issue => issue.Code == "transition_event_invalid").Select(issue => issue.TransitionId).ToArray());
    }

    private static FlowGraphDefinition Graph(JsonElement mapping) => new()
    {
        EntryStep = "input",
        Steps =
        [
            new InputFlowStepDefinition { Name = "input" },
            new ToolFlowStepDefinition { Name = "notify", Tool = new("notification.send", ScopeRef: ResourceScopeRef.Instance), ArgumentsMapping = mapping },
            new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.notify.output}") },
            new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error }
        ],
        Transitions =
        [
            new("input-notify", "input", "completed", "notify"),
            new("notify-output", "notify", "success", "output"),
            new("notify-error", "notify", "error", "failure")
        ]
    };

    private static readonly WorkspaceId Workspace = new(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));

    private sealed class ToolResolver(JsonElement schema) : IFlowResourceReferenceResolver
    {
        public Task<bool> ExistsAsync(string resourceId, ResourceNamespace? @namespace, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<ResolvedFlowTool?> ResolveToolAsync(
            WorkspaceId workspaceId,
            ResourceNamespace ownerNamespace,
            FlowToolReference reference,
            CancellationToken cancellationToken) => Task.FromResult<ResolvedFlowTool?>(new(
                reference.ResourceId,
                reference.ResolveNamespace(ownerNamespace),
                schema,
                null,
                Enabled: true,
                Available: true,
                RequiresApproval: false));

        public Task<ResolvedFlowToolRoute?> ResolveToolRouteAsync(
            WorkspaceId workspaceId,
            ResourceNamespace ownerNamespace,
            ToolRouteFlowStepDefinition step,
            CancellationToken cancellationToken) => Task.FromResult<ResolvedFlowToolRoute?>(new(
                new FlowToolReference("docs.search"),
                step.ToolSet.ResourceId,
                step.ToolSet.ResolveNamespace(ownerNamespace),
                step.ToolSet.Version,
                step.Capability,
                step.Route ?? "search",
                ResourceScopeRef.Workspace(workspaceId.Value),
                Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
                1,
                "internal",
                ResourceNamespace.Default,
                ResourceScopeRef.Workspace(workspaceId.Value),
                Guid.Parse("bbbbbbbb-cccc-dddd-eeee-ffffffffffff"),
                1,
                schema,
                null,
                false));
    }
}
