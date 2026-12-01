using System.Text.Json;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using static Agentstration.Flows.Application.SourceSequenceService;

namespace Agentstration.Flows.Application;

/// <summary>One declared-contract analysis for source shortcuts and authored Flow functions.</summary>
public sealed class SourceSequenceAnalyzer(FlowService flows, ISchemaBindingResolver schemaBindings)
{
    public async Task<SourceSequenceAnalysis> AnalyzeAsync(SourceSequenceRequest request, CancellationToken ct)
    {
        if (request.Calls.Count > FlowCompositionService.MaximumCallsPerPoint) throw new FlowValidationException("flow_composition_limit", "The sequence exceeds its bounded limit.");
        if (request.Calls.Any(call => call.Parameters.ValueKind != JsonValueKind.Object || call.Parameters.GetRawText().Length > FlowCompositionSchema.MaximumParametersLength)
            || request.Input?.Content.GetRawText().Length > DataContracts.MaximumSchemaCharacters
            || request.ContentInput?.Content.GetRawText().Length > DataContracts.MaximumSchemaCharacters)
            throw new FlowValidationException("sequence_authoring_limit", "The sequence contracts or parameters exceed the bounded authoring profile.");
        var calls = new List<FlowCompositionCall>();
        var steps = new List<SequenceStepContract>();
        var previous = request.InputBinding is { } binding ? await schemaBindings.ResolveAsync("$.sequence.input", binding,
            new(request.Consumer, request.Namespace, SchemaFormatIds.JsonSchema), ct) : request.Input;
        var initialContract = previous;
        foreach (var authored in request.Calls)
        {
            ct.ThrowIfCancellationRequested();
            var call = authored;
            if (call.Disabled)
            {
                var properties = previous is null ? new JsonProjectionCandidates([]) : FunctionContentSchemas.DiscoverProperties(previous);
                var options = previous is null ? new JsonCollectionCandidates([]) : JsonCollectionContracts.Discover(previous);
                steps.Add(new(calls.Count + 1, previous, previous, SequenceCompatibility.Undetermined, options.Collections, "sequence_step_disabled")
                { Disabled = true, ProjectionProperties = properties.Properties, ProjectionCollection = previous is not null && FunctionContentSchemas.IsCollection(previous), ProjectionDiagnostic = properties.Diagnostic });
                calls.Add(call with { FunctionSchemaSnapshots = null });
                continue;
            }
            var input = previous;
            SchemaBindingSnapshot? output = null;
            var compatibility = SequenceCompatibility.Undetermined;
            var collections = previous is null ? new JsonCollectionCandidates([]) : JsonCollectionContracts.Discover(previous);
            string? diagnostic = collections.Diagnostic;
            var unavailable = false;
            string? configurationError = null;
            var projection = new JsonProjectionCandidates([]);
            var projectionCollection = false;
            try
            {
                if (call.Function is { } reference)
                {
                    var function = await flows.ResolveFunctionAsync(reference, request.Consumer, ct);
                    var expected = function.InputSchema.TryGetProperty("properties", out var functionProperties) && functionProperties.TryGetProperty("value", out var valueContract) ? valueContract : function.InputSchema;
                    if (calls.All(c => c.Disabled) && call.FunctionInputSource != FlowCompositionFunctionInputSource.PreviousResult && request.AcquisitionContent && FlowCompositionInputs.ExpectsText(function.InputSchema)
                        && previous is { Format: SchemaFormatIds.JsonSchema } && FlowCompositionInputs.IsTextResponse(previous.Content))
                    {
                        call = call with { FunctionInputSource = FlowCompositionFunctionInputSource.AcquisitionContent };
                        input = request.ContentInput ?? Inline(previous.Content.GetProperty("properties").GetProperty("content"), "operation.content");
                    }
                    compatibility = Compatibility(input?.Content, expected);
                    var prepared = flows.AnalyzeFunction(new(function, input, call.Parameters, null,
                        call.DerivedItemSchemaParentHash, call.DerivedProjectionInputHash), ct);
                    try { FlowCompositionSchema.ValidateValue(FunctionInvocationSchemas.Parameters(function.InputSchema), prepared.Parameters, allowDynamicSchema: true); }
                    catch (FlowValidationException error) { configurationError = error.Code; }
                    var snapshots = await flows.ResolveFunctionSchemasAsync(function.InputSchema, prepared.Parameters, request.Consumer,
                        request.Namespace, $"$.sequence[{calls.Count}]", ct);
                    var analyzed = flows.AnalyzeFunction(new(function, input, prepared.Parameters, snapshots,
                        prepared.DerivedItemSchemaParentHash, prepared.DerivedProjectionInputHash), ct);
                    if (!JsonElement.DeepEquals(analyzed.Parameters, prepared.Parameters))
                        throw new FlowValidationException("function_schema_configuration_invalid", "Function analysis changed configuration after binding acceptance.");
                    call = call with
                    {
                        Function = function.Reference,
                        Parameters = analyzed.Parameters,
                        FunctionSchemaSnapshots = snapshots,
                        DerivedItemSchemaParentHash = analyzed.DerivedItemSchemaParentHash,
                        DerivedProjectionInputHash = analyzed.DerivedProjectionInputHash
                    };
                    output = analyzed.Output;
                    collections = new(analyzed.Collections);
                    diagnostic = analyzed.Diagnostic;
                    configurationError ??= analyzed.ConfigurationError;
                    projection = new(analyzed.Properties, analyzed.PropertyDiagnostic);
                    projectionCollection = analyzed.PropertyCollection;
                    if (analyzed.Compatibility is { } declared && (declared != NativeFunctionCompatibility.Undetermined || compatibility != SequenceCompatibility.Incompatible))
                        compatibility = declared switch
                        {
                            NativeFunctionCompatibility.Verified => SequenceCompatibility.Verified,
                            NativeFunctionCompatibility.Incompatible => SequenceCompatibility.Incompatible,
                            _ => SequenceCompatibility.Undetermined
                        };

                }
                else if (call.Flow is { } flow)
                {
                    var resolved = await new FlowCompositionService(flows).ResolveCallAsync(flow, request.Consumer, request.Namespace, ct);
                    var schema = resolved.Graph?.ResolveInputSchema();
                    var directContent = schema is { } contentSchema && (resolved.Graph?.ContentTransformation == true || !FlowCompositionService.IsInvocationEnvelope(contentSchema));
                    if (directContent && call.Parameters.EnumerateObject().Any())
                        throw new FlowValidationException("flow_composition_parameters_invalid", "Content Flow configuration belongs to its authored functions.");
                    JsonElement? expected = schema is { } value && resolved.Graph?.ContentTransformation != true && FlowCompositionService.IsInvocationEnvelope(value)
                        ? value.GetProperty("properties").GetProperty("value") : schema;
                    if (calls.All(c => c.Disabled) && schema is { } direct && (resolved.Graph?.ContentTransformation == true || !FlowCompositionService.IsInvocationEnvelope(direct))
                        && call.FunctionInputSource != FlowCompositionFunctionInputSource.PreviousResult && request.AcquisitionContent
                        && FlowCompositionInputs.ExpectsText(direct) && input is { Format: SchemaFormatIds.JsonSchema }
                        && FlowCompositionInputs.IsTextResponse(input.Content))
                    {
                        call = call with { FunctionInputSource = FlowCompositionFunctionInputSource.AcquisitionContent };
                        input = Inline(input.Content.GetProperty("properties").GetProperty("content"), "operation.content");
                    }
                    compatibility = FlowInputValues.SerializesObject(input?.Content, expected)
                        ? FlowInputValues.IsTypeOnly(expected) ? SequenceCompatibility.Verified : SequenceCompatibility.Undetermined : Compatibility(input?.Content, expected);
                    var produced = resolved.Graph?.ResolveSingleSuccessOutputSchema(out _);
                    output = produced is { } declared ? OutputContract(resolved, declared) : null;
                    diagnostic = resolved.Graph is { } contentGraph && FlowContentSequence.Calls(contentGraph) is not null ? null : "preview_flow_unsupported";
                }
                else diagnostic = "flow_composition_target_required";
            }
            catch (FlowValidationException error) { diagnostic = error.Code; output = null; unavailable = true; }
            catch (Agentstration.Schemas.Contracts.SchemaBindingResolutionException error) { diagnostic = error.Code; output = null; unavailable = true; }
            catch (DataContractException error) { diagnostic = error.Code; output = null; unavailable = true; }
            steps.Add(new(calls.Count + 1, input, output, compatibility, collections.Collections, diagnostic) { Unavailable = unavailable, ConfigurationError = configurationError, ProjectionProperties = projection.Properties, ProjectionCollection = projectionCollection, ProjectionDiagnostic = projection.Diagnostic });
            calls.Add(call);
            previous = output;
        }
        return new(calls, steps) { Input = initialContract };
    }

}
