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
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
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
            var selectionInput = previous is not null && call.Parameters.TryGetProperty("target", out var explicitTarget)
                && explicitTarget.ValueKind == JsonValueKind.String && explicitTarget.GetString() == "value" ? previous with { ArtifactContent = null } : previous;
            if (call.Disabled)
            {
                // Describe the retained editor from the already-declared input without resolving or executing the disabled target.
                var disabledCollections = previous is null ? new JsonCollectionCandidates([]) : JsonCollectionContracts.Discover(previous);
                var disabledProjection = selectionInput is null ? new JsonProjectionCandidates([]) : JsonProjectionContracts.Discover(selectionInput);
                steps.Add(new(calls.Count + 1, previous, previous, SequenceCompatibility.Undetermined, disabledCollections.Collections, "sequence_step_disabled")
                {
                    Disabled = true,
                    ProjectionProperties = disabledProjection.Properties,
                    ProjectionCollection = selectionInput is not null && JsonProjectionContracts.IsCollection(selectionInput),
                    ProjectionDiagnostic = disabledProjection.Diagnostic
                });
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
                    if (function.ImplementationId == "artifact.explode" && previous is not null) collections = ArtifactCollections(previous);
                    var expected = function.InputSchema.TryGetProperty("properties", out var functionProperties) && functionProperties.TryGetProperty("value", out var valueContract) ? valueContract : function.InputSchema;
                    if (calls.All(c => c.Disabled) && call.FunctionInputSource != FlowCompositionFunctionInputSource.PreviousResult && request.AcquisitionContent && FlowCompositionInputs.ExpectsText(function.InputSchema)
                        && previous is { Format: SchemaFormatIds.JsonSchema } && FlowCompositionInputs.IsTextResponse(previous.Content))
                    {
                        call = call with { FunctionInputSource = FlowCompositionFunctionInputSource.AcquisitionContent };
                        input = request.ContentInput ?? Inline(previous.Content.GetProperty("properties").GetProperty("content"), "operation.content");
                    }
                    compatibility = Compatibility(input?.Content, expected);
                    if (function.Transformation is { } mapping)
                        compatibility = input is { Format: BuiltinXmlSchemaFormatHandler.Format }
                            ? input.DefinitionHash == mapping.Input.DefinitionHash ? SequenceCompatibility.Verified : SequenceCompatibility.Undetermined
                            : compatibility == SequenceCompatibility.Incompatible ? SequenceCompatibility.Incompatible : SequenceCompatibility.Undetermined;
                    if (function.ImplementationId is ("json.explode" or "artifact.explode") && call.Parameters.TryGetProperty("path", out var selected)
                        && selected.ValueKind == JsonValueKind.String && collections.Collections.SingleOrDefault(item => item.DataPath == selected.GetString()) is { } collection)
                    {
                        var parameters = call.Parameters.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
                        // An authored manual binding remains deliberate. Only fill an absent item binding.
                        if (!parameters.ContainsKey("itemSchema")) parameters["itemSchema"] = JsonSerializer.SerializeToElement(collection.Binding, Json);
                        call = call with
                        {
                            Parameters = JsonSerializer.SerializeToElement(parameters),
                            DerivedItemSchemaParentHash = authored.DerivedItemSchemaParentHash ?? (!authored.Parameters.TryGetProperty("itemSchema", out _) ? previous?.DefinitionHash : null)
                        };
                    }
                    if (function.ImplementationId is ("json.explode" or "artifact.explode")
                        && call.Parameters.TryGetProperty("path", out var authoredPath) && authoredPath.ValueKind == JsonValueKind.String
                        && collections.Collections.All(collection => collection.DataPath != authoredPath.GetString()))
                    {
                        compatibility = SequenceCompatibility.Undetermined;
                        diagnostic = "schema_projection_undetermined";
                    }
                    if (call.DerivedItemSchemaParentHash is { } derived && previous?.DefinitionHash != derived)
                    {
                        compatibility = SequenceCompatibility.Undetermined;
                        diagnostic = "sequence_derived_contract_stale";
                    }
                    if (function.ImplementationId == "json.project" && previous is not null)
                    {
                        projection = JsonProjectionContracts.Discover(selectionInput!);
                        projectionCollection = JsonProjectionContracts.IsCollection(selectionInput!);
                    }
                    try { FlowCompositionSchema.ValidateValue(FunctionInvocationSchemas.Parameters(function.InputSchema), call.Parameters, allowDynamicSchema: true); }
                    catch (FlowValidationException error) { configurationError = error.Code; }
                    if (function.ImplementationId == "json.project" && call.Parameters.TryGetProperty("paths", out var propertyPaths) && configurationError is null)
                    {
                        try { _ = JsonPropertyProjection.Normalize(propertyPaths.EnumerateArray().Select(path => path.GetString()!)); }
                        catch (TransformationFunctionException error) { configurationError = error.Code; }
                    }
                    var snapshots = await flows.ResolveFunctionSchemasAsync(function.InputSchema, call.Parameters, request.Consumer,
                        request.Namespace, $"$.sequence[{calls.Count}]", ct);
                    call = call with { Function = function.Reference, FunctionSchemaSnapshots = snapshots };
                    var projectionInput = JsonProjectionContracts.InputContract(previous, snapshots, call.Parameters);
                    if (call.DerivedProjectionInputHash is { } projectionHash && (projectionInput is null || JsonProjectionContracts.InputIdentityHash(projectionInput) != projectionHash))
                    { diagnostic = "sequence_derived_contract_stale"; compatibility = SequenceCompatibility.Undetermined; }
                    string? projectionError = null;
                    if (configurationError is null) output = FunctionOutputContract(function, call.Parameters, snapshots, previous, out projectionError);
                    if (projectionError is not null) { diagnostic ??= projectionError; compatibility = SequenceCompatibility.Undetermined; }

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
                    compatibility = Compatibility(input?.Content, expected);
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
