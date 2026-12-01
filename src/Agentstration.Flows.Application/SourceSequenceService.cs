using System.Text.Json;
using Agentstration.Functions;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Flows.Application;

/// <summary>Authoring uses the same exact function resolver, schema snapshots and engines as admission.</summary>
public sealed class SourceSequenceService(FlowService flows, TransformationFunctionService functions, ISchemaBindingResolver schemaBindings) : ISourceSequenceService
{
    public const int MaximumPreviewBytes = 8 * 1024 * 1024;
    private readonly SemaphoreSlim previewSlots = new(2, 2);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<FlowCallReference> ResolvePreviewBoundaryAsync(FlowCallReference root, string boundary,
        Agentstration.Resources.ResourceScopeRef consumer, Agentstration.Resources.ResourceNamespace ns, CancellationToken ct)
    {
        var resolved = await new FlowCompositionService(flows).ResolveCallAsync(root, consumer, ns, ct);
        var points = resolved.Graph?.Steps.OfType<FlowCompositionPointStepDefinition>().ToArray() ?? [];
        if (points.SingleOrDefault(p => p.Point == boundary) is not { AllowEmpty: false, InputMapping: { ValueKind: JsonValueKind.String } input } boundaryPoint
            || input.GetString() != "${input}" || !points.Any(p => p.Point != boundary && p.InputMapping is { ValueKind: JsonValueKind.String } mapping
                && mapping.GetString() == "${steps." + boundaryPoint.Name + ".output}"))
            throw new FlowValidationException("preview_composition_unsupported", "This composition point has no directly inspectable governed input boundary.");
        return root with
        {
            VersionStrategy = FlowCallVersionStrategy.Exact,
            Version = resolved.Version,
            ScopeRef = resolved.ScopeRef,
            Namespace = resolved.FlowId.Namespace,
            DefinitionHash = resolved.DefinitionHash
        };
    }
    public Task<SourceSequenceAnalysis> AnalyzeAsync(SourceSequenceRequest request, CancellationToken ct) =>
        new SourceSequenceAnalyzer(flows, schemaBindings).AnalyzeAsync(request, ct);

    public async Task<SourceSequencePreview> ReplayAsync(SourceSequenceRequest request, JsonElement sample, string sampleId, CancellationToken ct)
    {
        if (!await previewSlots.WaitAsync(0, ct)) return new(Fingerprint(request, sampleId), [sample.Clone()], "preview_capacity");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try { return await ReplayCoreAsync(request, sample, sampleId, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(Fingerprint(request, sampleId), [sample.Clone()], "preview_timeout"); }
        finally { previewSlots.Release(); }
    }

    private async Task<SourceSequencePreview> ReplayCoreAsync(SourceSequenceRequest request, JsonElement sample, string sampleId, CancellationToken ct, PreviewBudget? budget = null)
    {
        budget ??= new();
        var fingerprint = Fingerprint(request, sampleId);
        var values = new List<JsonElement> { sample.Clone() };
        budget.Bytes += JsonSerializer.SerializeToUtf8Bytes(sample).Length;
        if (budget.Bytes > MaximumPreviewBytes) return new(fingerprint, values, "preview_payload_limit", 1);
        SourceSequenceAnalysis analysis;
        try { analysis = await AnalyzeAsync(request, ct); }
        catch (FlowValidationException error) { return new(fingerprint, values, error.Code, 1); }
        for (var index = 0; index < analysis.Calls.Count; index++)
        {
            var call = analysis.Calls[index];
            if (call.Disabled) { values.Add(values[^1]); continue; }
            if (analysis.Steps[index].ConfigurationError is { } configurationError) return new(fingerprint, values, configurationError, index + 1);
            if (analysis.Steps[index].Unavailable) return new(fingerprint, values, analysis.Steps[index].Diagnostic, index + 1);
            if (analysis.Steps[index].Diagnostic == "sequence_derived_contract_stale") return new(fingerprint, values, "sequence_derived_contract_stale", index + 1);
            if (call.Flow is { } flow)
            {
                try
                {
                    var child = await new FlowCompositionService(flows).ResolveCallAsync(flow, request.Consumer, request.Namespace, ct);
                    if (child.Graph is not { } graph || FlowContentSequence.Calls(graph) is not { } contentCalls)
                        return new(fingerprint, values, "preview_flow_unsupported", index + 1);
                    var value = call.FunctionInputSource == FlowCompositionFunctionInputSource.AcquisitionContent ? values[^1].GetProperty("content") : values[^1];
                    value = FlowInputValues.AdaptChildInput(value, graph.ResolveInputSchema());
                    if (graph.ResolveInputSchema() is { } inputSchema) FlowCompositionSchema.ValidateValue(inputSchema, value);
                    var replay = await ReplayCoreAsync(new(request.Consumer, request.Namespace, contentCalls,
                        graph.ResolveInputSchema() is { } declaredInput ? Inline(declaredInput, "flow.input") : null), value, sampleId, ct, budget);
                    if (replay.ErrorCode is not null) return new(fingerprint, values, replay.ErrorCode, index + 1);
                    values.Add(replay.Values[^1]);
                    continue;
                }
                catch (FlowValidationException error) { return new(fingerprint, values, error.Code, index + 1); }
                catch (DataContractException) { return new(fingerprint, values, "preview_contract_invalid", index + 1); }
            }
            if (call.Function is null) return new(fingerprint, values, "preview_flow_unsupported", index + 1);
            try
            {
                var function = await functions.ResolveAsync(call.Function, request.Consumer, ct);
                // These engines return bounded values only. Artifact expansion retains its governed content reads; publication remains outside preview.
                if (!functions.Capabilities(function).Preview)
                    return new(fingerprint, values, "preview_function_unsupported", index + 1);
                var value = values[^1];
                if (call.FunctionInputSource == FlowCompositionFunctionInputSource.AcquisitionContent) value = value.GetProperty("content");
                var input = call.Parameters.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
                input.Add("value", value);
                var output = await functions.InvokeAsync(function, request.Consumer, JsonSerializer.SerializeToElement(input), ct,
                    "preview-" + sampleId + "/" + index, call.FunctionSchemaSnapshots);
                budget.Bytes += JsonSerializer.SerializeToUtf8Bytes(output).Length;
                if (budget.Bytes > MaximumPreviewBytes) return new(fingerprint, values, "preview_payload_limit", index + 1);
                values.Add(output);
            }
            catch (Agentstration.Functions.Abstractions.TransformationFunctionException error) { return new(fingerprint, values, error.Code, index + 1); }
            catch (DataContractException) { return new(fingerprint, values, "preview_contract_invalid", index + 1); }
        }
        return new(fingerprint, values);
    }

    private sealed class PreviewBudget { public long Bytes { get; set; } }

    public static SchemaBindingSnapshot OutputContract(FlowVersion version, JsonElement schema)
    {
        var output = version.Graph?.GetOutputs().SingleOrDefault(o => o.Outcome == FlowOutputOutcome.Success);
        var snapshot = output is null ? null : version.SchemaBindings?.GetValueOrDefault("$.content.outputs[" + output.Name + "]")
            ?? version.SchemaBindings?.GetValueOrDefault("$.steps[" + output.Name + "].schema");
        snapshot ??= version.SchemaBindings?.GetValueOrDefault("$.outputSchema");
        return snapshot is not null && JsonElement.DeepEquals(JsonSchemaSelection.Select(snapshot.Content), schema) ? snapshot
            : Inline(schema, $"flow:{version.FlowId}@{version.Version}/{version.DefinitionHash}");
    }
    public static string Fingerprint(SourceSequenceRequest request, string sampleId) => FunctionDigests.Compute(new { sampleId, request });
    public static SchemaBindingSnapshot Inline(JsonElement schema, string origin) => new(origin, SchemaFormatIds.JsonSchema,
        BuiltinJsonSchemaFormatHandler.Draft202012, schema.Clone(), JsonSchemaSelection.DefinitionHash(SchemaFormatIds.JsonSchema, BuiltinJsonSchemaFormatHandler.Draft202012, schema));
    public static SequenceCompatibility Compatibility(JsonElement? producer, JsonElement? consumer)
    {
        if (producer is not { ValueKind: JsonValueKind.Object } actual || consumer is not { ValueKind: JsonValueKind.Object } expected)
            return SequenceCompatibility.Undetermined;
        if (FlowCompositionSchema.IsAssignable(actual, expected)) return SequenceCompatibility.Verified;
        if (FlowCompositionSchema.IsSupported(actual) && FlowCompositionSchema.IsSupported(expected)) return SequenceCompatibility.Incompatible;
        if (!actual.TryGetProperty("type", out var sourceType) || !expected.TryGetProperty("type", out var targetType)) return SequenceCompatibility.Undetermined;
        if (sourceType.ValueKind == JsonValueKind.String && targetType.ValueKind == JsonValueKind.String
            && sourceType.GetString() != targetType.GetString() && !(sourceType.GetString() == "integer" && targetType.GetString() == "number")) return SequenceCompatibility.Incompatible;
        return SequenceCompatibility.Undetermined;
    }
}
