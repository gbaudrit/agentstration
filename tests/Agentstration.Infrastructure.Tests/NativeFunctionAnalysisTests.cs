using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Functions;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Builtins;
using Agentstration.Functions.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class NativeFunctionAnalysisTests
{
    private static JsonElement Json(string source) => JsonSerializer.Deserialize<JsonElement>(source);
    [TestMethod]
    public void BuiltinRegistrationIsIdempotentAndDoesNotRegisterTheCoreRegistry()
    {
        var services = new ServiceCollection();
        services.AddBuiltinTransformationFunctions();
        var first = services.Count;
        services.AddBuiltinTransformationFunctions();
        Assert.AreEqual(first, services.Count);
        var handlers = services.Where(value => value.ServiceType == typeof(INativeTransformationFunction)).ToArray();
        Assert.IsNotEmpty(handlers);
        Assert.AreEqual(handlers.Length, handlers.Select(value => value.ImplementationType).Distinct().Count());
        Assert.IsFalse(services.Any(value => value.ServiceType == typeof(NativeFunctionRegistry)));
        Assert.IsTrue(handlers.All(value => value.ImplementationType!.Assembly == typeof(XmlToJsonFunction).Assembly));
    }

    [TestMethod]
    public async Task UnknownNativeIdentityProvidesContractsToBothSourceAndGraphWithoutExecuting()
    {
        var engine = new ProbeFunction();
        var registry = new NativeFunctionRegistry([engine]);
        var resolver = new ProbeResolver(registry);
        var bindings = new NoBindings();
        var flows = new FlowService(null!, TimeProvider.System, [], bindings, functions: resolver);
        var input = FunctionContentSchemas.Inline(Json("""{"type":"string"}"""), "declared-input");
        var reference = new FunctionReference("custom", "1.0.0", ResourceScopeRef.Instance);
        var analysis = await new SourceSequenceAnalyzer(flows, bindings).AnalyzeAsync(new(ResourceScopeRef.Instance,
            ResourceNamespace.Default, [new() { Function = reference }], input), default);
        Assert.AreEqual("object", analysis.Steps[0].Output!.Content.GetProperty("type").GetString());
        Assert.AreEqual(SequenceCompatibility.Verified, analysis.Steps[0].Compatibility);
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            ContentTransformation = true,
            InputSchema = input.Content,
            Steps = [new InputFlowStepDefinition { Name = "input", Schema = input.Content },
                new TransformFlowStepDefinition { Name = "convert", Mode = "Content", Function = reference },
                new OutputFlowStepDefinition { Name = "output", Outcome = FlowOutputOutcome.Success }],
            Transitions = [new("a", "input", "completed", "convert"), new("b", "convert", "completed", "output")]
        };
        var graphAnalysis = await new FlowContentContractService(flows, bindings).AnalyzeAsync(new(ResourceScopeRef.Instance, ResourceNamespace.Default, graph), default);
        Assert.AreEqual("object", graphAnalysis.Graph.OutputSchema!.Value.GetProperty("type").GetString());
        Assert.AreEqual(0, engine.Executions);
        Assert.IsTrue(engine.Analyses > 0);
        Assert.IsFalse(registry.Capabilities(engine.Descriptor.Id, engine.Descriptor.Version).Preview);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await new SourceSequenceAnalyzer(flows, bindings).AnalyzeAsync(
            new(ResourceScopeRef.Instance, ResourceNamespace.Default, [new() { Function = reference }], input), canceled.Token));
    }
    [TestMethod]
    public async Task ConfigurationCannotChangeAfterHostBindingAcceptance()
    {
        var engine = new ProbeFunction { Unstable = true };
        var bindings = new NoBindings();
        var flows = new FlowService(null!, TimeProvider.System, [], bindings, functions: new ProbeResolver(new([engine])));
        var result = await new SourceSequenceAnalyzer(flows, bindings).AnalyzeAsync(new(ResourceScopeRef.Instance,
            ResourceNamespace.Default, [new() { Function = new("custom", "1.0.0", ResourceScopeRef.Instance) }],
            FunctionContentSchemas.Inline(Json("""{"type":"string"}"""), "input")), default);
        Assert.AreEqual("function_schema_configuration_invalid", result.Steps[0].Diagnostic);
        Assert.IsTrue(result.Steps[0].Unavailable);
        Assert.AreEqual(0, engine.Executions);
    }

    private sealed class ProbeFunction : INativeTransformationFunction
    {
        public NativeFunctionDescriptor Descriptor { get; } = new("test.unregistered-in-core", "1.0.0",
            Json("""{"type":"object","properties":{"value":{"type":"string"}},"required":["value"]}"""), Json("{}"));
        public bool Unstable { get; init; }
        public int Analyses { get; private set; }
        public int Executions { get; private set; }
        public NativeFunctionAnalysis Analyze(NativeFunctionAnalysisContext context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested(); Analyses++;
            return new(Unstable && Analyses % 2 == 0 ? Json("""{"changed":true}""") : context.Parameters, FunctionContentSchemas.Inline(Json("""{"type":"object","properties":{"processed":{"type":"boolean"}},"required":["processed"]}"""), "probe-output"));
        }
        public ValueTask<JsonElement> ExecuteAsync(JsonElement input, CancellationToken cancellationToken)
        { Executions++; return ValueTask.FromResult(Json("""{"processed":true}""")); }
    }
    private sealed class ProbeResolver(NativeFunctionRegistry registry) : ITransformationFunctionResolver
    {
        public Task<ResolvedTransformationFunction> ResolveAsync(FunctionReference reference, ResourceScopeRef consumer, CancellationToken ct)
        {
            Assert.AreEqual(ResourceScopeRef.Instance, consumer);
            var descriptor = registry.List().Single();
            return Task.FromResult(new ResolvedTransformationFunction(reference, new("native", "1.0.0", consumer), descriptor.Id, descriptor.Version, descriptor.InputSchema, descriptor.OutputSchema));
        }
        public NativeFunctionAnalysis Analyze(NativeFunctionAnalysisContext context, CancellationToken ct) => registry.Resolve(context.Function.ImplementationId, context.Function.ImplementationVersion).Analyze(context, ct);
    }
    private sealed class NoBindings : ISchemaBindingResolver
    {
        public ValueTask<SchemaBindingSnapshot> ResolveAsync(string path, SchemaBinding binding, SchemaBindingResolutionContext context, CancellationToken cancellationToken) =>
            throw new AssertFailedException("Analysis requested an unexpected external schema binding.");
    }
}
