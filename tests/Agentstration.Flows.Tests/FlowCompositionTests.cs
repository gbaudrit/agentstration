using System.Text.Json;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Flows.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class FlowCompositionTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Workspace(Guid.Parse("743ec289-7a69-4fb5-9819-d7f4e65ffeca"));
    private static readonly ResourceNamespace Namespace = new("ingestion");
    private static readonly FlowId ParentId = new("boundary", Namespace);
    private static readonly FlowId ChildId = new("operation", Namespace);
    private static readonly JsonElement ObjectSchema = JsonSerializer.SerializeToElement(new { type = "object" });
    private const string Version = "1.0.0";

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task UndeclaredOperationOutputRequiresDirectInputAndAnExplicitContract(bool direct, bool supplyContract)
    {
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        SupplyPublished(repository, Published(Owner, ChildId, OperationGraph(outputSchema: null)));
        var compiler = CreateCompiler(repository.Object);
        var template = Published(Owner, ParentId, TemplateGraph());
        var bindings = OperationBindings(direct, supplyContract ? ObjectSchema : null);

        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(
            () => compiler.ResolveAsync(template, bindings, Owner, default));

        Assert.AreEqual("flow_composition_contract_incompatible", error.Code);
    }

    [TestMethod]
    public async Task DirectOperationKeepsTheSuppliedContractInItsReceiptAndCompiledGraph()
    {
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        SupplyPublished(repository, Published(Owner, ChildId, OperationGraph(outputSchema: null)));
        var compiler = CreateCompiler(repository.Object);
        var template = Published(Owner, ParentId, TemplateGraph());
        var bindings = OperationBindings(direct: true, outputSchema: ObjectSchema);

        var compiled = await compiler.ResolveAsync(template, bindings, Owner, default);

        Assert.IsNotNull(compiled.Receipt);
        var child = compiled.Receipt.Bindings["prepare"].Single().Flow;
        Assert.IsNotNull(child?.OutputSchema);
        Assert.IsTrue(JsonElement.DeepEquals(ObjectSchema, child.OutputSchema.Value));
        var extension = compiled.Definition.Graph!.Steps.OfType<TransformFlowStepDefinition>().Single(step => step.Name == "extensions");
        Assert.IsNotNull(extension.Schema);
        Assert.IsTrue(JsonElement.DeepEquals(ObjectSchema, extension.Schema.Value));
    }

    [TestMethod]
    public async Task CompositionPreservesExplicitProcessReturnPorts()
    {
        var compiler = CreateCompiler(Mock.Of<IFlowRepository>());
        var graph = TemplateGraph();
        var point = graph.Steps.OfType<FlowCompositionPointStepDefinition>().Single();
        graph = graph with
        {
            Steps = [graph.Steps[0], new ForeachFlowStepDefinition { Name = "loop" }, point with { AllowEmpty = true }, graph.Steps[^1]],
            Transitions =
            [
                new("start", "input", "completed", "loop") { TargetInput = "input" },
                new("process", "loop", "process", "extensions") { TargetInput = "input" },
                new("return", "extensions", "completed", "loop") { TargetInput = "result" },
                new("done", "loop", "completed", "output")
            ]
        };
        var template = Published(Owner, ParentId, graph);

        var compiled = await compiler.ResolveAsync(template, new Dictionary<string, IReadOnlyList<FlowCompositionCall>>(), Owner, default);

        var compiledGraph = compiled.Definition.Graph!;
        var start = compiledGraph.Transitions.Single(edge => edge.Id == "process");
        Assert.AreEqual("input", start.TargetInput);
        Assert.AreEqual("result", compiledGraph.Transitions.Single(edge => edge.Id == "return").TargetInput);
        var loop = compiledGraph.Steps.Single(step => step.Name == "loop");
        var child = FlowProcessGraph.Extract(compiledGraph, loop);
        Assert.AreEqual("process_result", child.Transitions.Single(edge => edge.Id == "return").ToStep);
        Assert.AreEqual(FlowDefinitionHash.Compute(graph), template.DefinitionHash);
    }

    [TestMethod]
    public async Task SuppliedContractCannotOverrideAnIncompatibleDeclaredOperationOutput()
    {
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        var array = JsonSerializer.SerializeToElement(new { type = "array" });
        SupplyPublished(repository, Published(Owner, ChildId, OperationGraph(array)));
        var compiler = CreateCompiler(repository.Object);
        var template = Published(Owner, ParentId, TemplateGraph());
        var bindings = OperationBindings(direct: true, outputSchema: ObjectSchema);

        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(
            () => compiler.ResolveAsync(template, bindings, Owner, default));

        Assert.AreEqual("flow_composition_contract_incompatible", error.Code);
    }

    [TestMethod]
    public async Task CompositionParametersKeepTheirSmallerLiteralBudget()
    {
        // An oversized literal must be rejected before attempting to resolve its child.
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        var compiler = CreateCompiler(repository.Object);
        var template = Published(Owner, ParentId, TemplateGraph());
        var bindings = Bindings(new FlowCompositionCall
        {
            Flow = new(ChildId.Value, FlowCallVersionStrategy.Exact, Version, ChildId.Namespace, Owner),
            Parameters = JsonSerializer.SerializeToElement(new { label = new string('x', 65_536) })
        });

        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(
            () => compiler.ResolveAsync(template, bindings, Owner, default));

        Assert.AreEqual("flow_composition_parameters_invalid", error.Code);
    }

    [TestMethod]
    public async Task CompositionTranslatesOutsideScopeReferencesIntoValidationFailures()
    {
        var otherWorkspace = ResourceScopeRef.Workspace(Guid.Parse("74a5a9ef-c51a-47ef-a14e-96dbc0675902"));
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        var visible = Published(Owner, ChildId, EnvelopeGraph(ObjectSchema));
        SupplyPublished(repository, visible);
        SupplyPublished(repository, Published(otherWorkspace, ChildId, EnvelopeGraph(ObjectSchema)));
        var compiler = CreateCompiler(repository.Object);
        var reference = new FlowCallReference(ChildId.Value, FlowCallVersionStrategy.Exact, Version, ChildId.Namespace, Owner);

        var resolved = await compiler.ResolveCallAsync(reference, Owner, Namespace, default);
        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(
            () => compiler.ResolveCallAsync(reference with { ScopeRef = otherWorkspace }, Owner, Namespace, default));

        Assert.AreEqual(visible, resolved);
        Assert.AreEqual("flow_composition_child_unavailable", error.Code);
        repository.Verify(r => r.GetExactAsync(otherWorkspace, ChildId, It.IsAny<CancellationToken>()), Times.Never());
    }

    [TestMethod]
    [DataRow("object", """{"label":42}""", "flow_composition_value_invalid")]
    [DataRow("string", """{"label":"valid"}""", "flow_composition_contract_incompatible")]
    public async Task CompositionRejectsInvalidParametersOrAnIncompatibleChildInput(string childValueType, string parameters, string expectedCode)
    {
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        var valueSchema = JsonSerializer.SerializeToElement(new { type = childValueType });
        SupplyPublished(repository, Published(Owner, ChildId, EnvelopeGraph(valueSchema)));
        var compiler = CreateCompiler(repository.Object);
        var template = Published(Owner, ParentId, TemplateGraph());
        var bindings = Bindings(new FlowCompositionCall
        {
            Flow = new(ChildId.Value, FlowCallVersionStrategy.Exact, Version, ChildId.Namespace, Owner),
            Parameters = JsonSerializer.Deserialize<JsonElement>(parameters)
        });

        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(
            () => compiler.ResolveAsync(template, bindings, Owner, default));

        Assert.AreEqual(expectedCode, error.Code);
    }

    [TestMethod]
    public async Task CompositionRejectsAChildCallBackToThePublishedTemplate()
    {
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        var template = Published(Owner, ParentId, TemplateGraph());
        SupplyPublished(repository, template);
        var compiler = CreateCompiler(repository.Object);
        var bindings = Bindings(new FlowCompositionCall
        {
            Flow = new(ParentId.Value, FlowCallVersionStrategy.Exact, Version, ParentId.Namespace, Owner)
        });

        var error = await Assert.ThrowsExactlyAsync<FlowValidationException>(
            () => compiler.ResolveAsync(template, bindings, Owner, default));

        Assert.AreEqual("flow_composition_cycle", error.Code);
    }

    private static FlowCompositionService CreateCompiler(IFlowRepository repository) =>
        new(new FlowService(repository, TimeProvider.System, [], schemaBindingResolver: null!));

    private static FlowVersion Published(ResourceScopeRef owner, FlowId id, FlowGraphDefinition graph) =>
        new(owner, id, Version, null, new DirectFlowDefinition(new(FlowTargetKind.Agent, "unused")),
            new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, graph, FlowDefinitionHash.Compute(graph));

    private static void SupplyPublished(Mock<IFlowRepository> repository, FlowVersion published)
    {
        var flow = new FlowResource(published.ScopeRef, published.FlowId, published.FlowId.Value, null, published.Version,
            true, published.Version, published.Definition, published.Metadata, published.PublishedAt, published.PublishedAt, Graph: published.Graph);
        repository.Setup(r => r.GetExactAsync(published.ScopeRef, published.FlowId, default))
            .ReturnsAsync(new StoredFlow(flow, "flow-etag", flow.UpdatedAt));
        repository.Setup(r => r.GetVersionExactAsync(published.ScopeRef, published.FlowId, published.Version, default))
            .ReturnsAsync(new StoredFlowVersion(published, "version-etag", published.PublishedAt));
    }

    private static Dictionary<string, IReadOnlyList<FlowCompositionCall>> Bindings(FlowCompositionCall call) =>
        new() { ["prepare"] = [call] };

    private static Dictionary<string, IReadOnlyList<FlowCompositionCall>> OperationBindings(bool direct, JsonElement? outputSchema) =>
        Bindings(new FlowCompositionCall
        {
            Flow = new(ChildId.Value, FlowCallVersionStrategy.Exact, Version, ChildId.Namespace, Owner) { OutputSchema = outputSchema },
            PassInputDirectly = direct,
            Parameters = direct ? JsonSerializer.SerializeToElement(new { }) : JsonSerializer.SerializeToElement(new { label = "literal" })
        });

    private static FlowGraphDefinition TemplateGraph() => new()
    {
        EntryStep = "input",
        InputSchema = ObjectSchema,
        OutputSchema = ObjectSchema,
        Steps =
        [
            new InputFlowStepDefinition { Name = "input", Schema = ObjectSchema },
            new FlowCompositionPointStepDefinition { Name = "extensions", Point = "prepare", InputSchema = ObjectSchema, OutputSchema = ObjectSchema },
            new OutputFlowStepDefinition { Name = "output", Outcome = FlowOutputOutcome.Success, Schema = ObjectSchema }
        ],
        Transitions = [new("input-extensions", "input", "completed", "extensions"), new("extensions-output", "extensions", "completed", "output")]
    };

    private static FlowGraphDefinition OperationGraph(JsonElement? outputSchema)
    {
        var input = ParameterEnvelope(ObjectSchema);
        return new()
        {
            EntryStep = "input",
            InputSchema = input,
            OutputSchema = outputSchema,
            Steps =
            [
                new InputFlowStepDefinition { Name = "input", Schema = input },
                new TransformFlowStepDefinition { Name = "read", Schema = JsonSerializer.SerializeToElement(new { }), Mapping = JsonSerializer.SerializeToElement(new { acquired = true }) },
                new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.read.output}") }
            ],
            Transitions = [new("input-read", "input", "completed", "read"), new("read-output", "read", "completed", "output")]
        };
    }

    private static FlowGraphDefinition EnvelopeGraph(JsonElement valueSchema)
    {
        var input = ParameterEnvelope(valueSchema);
        return new()
        {
            EntryStep = "input",
            InputSchema = input,
            OutputSchema = ObjectSchema,
            Steps =
            [
                new InputFlowStepDefinition { Name = "input", Schema = input },
                new OutputFlowStepDefinition { Name = "output", Schema = ObjectSchema, OutputMapping = JsonSerializer.SerializeToElement("${input.value}") }
            ],
            Transitions = [new("input-output", "input", "completed", "output")]
        };
    }

    private static JsonElement ParameterEnvelope(JsonElement value) => JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            value,
            parameters = new { type = "object", properties = new { label = new { type = "string" } }, required = new[] { "label" }, additionalProperties = false }
        },
        required = new[] { "value", "parameters" },
        additionalProperties = false
    });
}
