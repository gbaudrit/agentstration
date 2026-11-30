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
                    compatibility = function.Transformation is { } mapping && input is { Format: BuiltinXmlSchemaFormatHandler.Format }
                        ? input.DefinitionHash == mapping.Input.DefinitionHash ? SequenceCompatibility.Verified : SequenceCompatibility.Undetermined
                        : Compatibility(input?.Content, expected);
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
                    JsonElement? expected = schema is { } value && value.TryGetProperty("properties", out var props) && props.TryGetProperty("value", out var child) ? child : null;
                    compatibility = Compatibility(input?.Content, expected);
                    var produced = resolved.Graph?.ResolveSingleSuccessOutputSchema(out _);
                    output = produced is { } declared ? OutputContract(resolved, declared) : null;
                    diagnostic = "preview_flow_unsupported";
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

    public async Task<SourceSequencePreview> ReplayAsync(SourceSequenceRequest request, JsonElement sample, string sampleId, CancellationToken ct)
    {
        if (!await previewSlots.WaitAsync(0, ct)) return new(Fingerprint(request, sampleId), [sample.Clone()], "preview_capacity");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try { return await ReplayCoreAsync(request, sample, sampleId, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(Fingerprint(request, sampleId), [sample.Clone()], "preview_timeout"); }
        finally { previewSlots.Release(); }
    }

    private async Task<SourceSequencePreview> ReplayCoreAsync(SourceSequenceRequest request, JsonElement sample, string sampleId, CancellationToken ct)
    {
        var fingerprint = Fingerprint(request, sampleId);
        var values = new List<JsonElement> { sample.Clone() };
        var totalBytes = JsonSerializer.SerializeToUtf8Bytes(sample).Length;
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
            if (call.Function is null) return new(fingerprint, values, "preview_flow_unsupported", index + 1);
            try
            {
                var function = await functions.ResolveAsync(call.Function, request.Consumer, ct);
                // These engines return bounded values only. Artifact expansion retains its governed content reads; publication remains outside preview.
                if (function.ImplementationVersion != "1.0.0" || function.ImplementationId is not ("json.select" or "json.project" or "collection.filter" or "collection.distinct" or "json.explode" or "xml.to_json" or "artifact.explode"))
                    return new(fingerprint, values, "preview_function_unsupported", index + 1);
                var value = values[^1];
                if (call.FunctionInputSource == FlowCompositionFunctionInputSource.AcquisitionContent) value = value.GetProperty("content");
                var input = call.Parameters.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
                input.Add("value", value);
                var output = await functions.InvokeAsync(function, request.Consumer, JsonSerializer.SerializeToElement(input), ct,
                    "preview-" + sampleId + "/" + index, call.FunctionSchemaSnapshots);
                totalBytes += JsonSerializer.SerializeToUtf8Bytes(output).Length;
                if (totalBytes > MaximumPreviewBytes) return new(fingerprint, values, "preview_payload_limit", index + 1);
                values.Add(output);
            }
            catch (Agentstration.Functions.Abstractions.TransformationFunctionException error) { return new(fingerprint, values, error.Code, index + 1); }
            catch (DataContractException) { return new(fingerprint, values, "preview_contract_invalid", index + 1); }
        }
        return new(fingerprint, values);
    }

    public static SchemaBindingSnapshot? FunctionOutputContract(ResolvedTransformationFunction function, JsonElement parameters,
        IReadOnlyDictionary<string, SchemaBindingSnapshot>? snapshots, SchemaBindingSnapshot? previous, out string? diagnostic)
    {
        diagnostic = null;
        if (function.ImplementationId == "json.project")
        {
            if (previous is null) { diagnostic = "schema_projection_undetermined"; return null; }
            try { return JsonProjectionContracts.Project(JsonProjectionContracts.InputContract(previous, snapshots, parameters)!, parameters); }
            catch (SchemaSelectionException error) { diagnostic = error.Code; return null; }
            catch (TransformationFunctionException error) { diagnostic = error.Code; return null; }
            catch (DataContractException error) { diagnostic = error.Code; return null; }
        }
        if (function.ImplementationId == "artifact.explode")
        {
            var manifest = Inline(ArtifactTransformContracts.Manifest, "artifact.explode/manifest");
            if (snapshots?.TryGetValue("itemSchema", out var artifactItem) == true)
            {
                SchemaContractEvidence? sourceEvidence = artifactItem.Source is { ScopeRef: { } artifactScope, Namespace: { } artifactNamespace } artifactSource
                    && artifactItem.SchemaUid is { } artifactUid && artifactItem.SchemaGeneration is { } artifactGeneration
                    ? new(artifactSource.Name, artifactSource.Version, artifactScope, artifactNamespace, artifactUid, artifactGeneration,
                        artifactItem.ParentDefinitionHash ?? artifactItem.DefinitionHash, artifactSource.SchemaPath, artifactItem.DefinitionHash) : null;
                var evidence = new SchemaDerivationEvidence("artifact.explode", artifactItem.DefinitionHash, artifactItem.Path,
                    [parameters.GetProperty("path").GetString()!], sourceEvidence, previous?.Derivation);
                return manifest with { ArtifactContent = artifactItem with { Derivation = evidence } };
            }
            if (previous is not null && JsonProjectionContracts.IsRecords(previous.Content)
                && parameters.TryGetProperty("path", out var artifactPath) && artifactPath.GetString() == "")
            {
                var schema = previous.Content.GetProperty("properties").GetProperty("value").GetProperty("items");
                return manifest with { ArtifactContent = Inline(schema, "artifact.explode/record") with { Derivation = previous.Derivation } };
            }
            return manifest;
        }
        if (function.ImplementationId == "json.explode" && snapshots?.TryGetValue("itemSchema", out var item) == true)
        {
            SchemaContractEvidence? evidence = item.Source is { ScopeRef: { } scope, Namespace: { } ns } source && item.SchemaUid is { } uid && item.SchemaGeneration is { } generation
                ? new(source.Name, source.Version, scope, ns, uid, generation, item.ParentDefinitionHash ?? item.DefinitionHash, source.SchemaPath, item.DefinitionHash) : null;
            var derivation = new SchemaDerivationEvidence("json.explode", item.DefinitionHash, item.Path, [parameters.GetProperty("path").GetString()!], evidence, previous?.Derivation);
            if (previous is { Format: SchemaFormatIds.JsonSchema, Content.ValueKind: JsonValueKind.Object }
                && previous.Content.TryGetProperty("properties", out var properties) && properties.TryGetProperty("artifacts", out _))
            {
                var content = JsonRecordProjection.Collection(DataContracts.Declared(item.Content, "json.explode/record")!).Schema!.Value;
                return Inline(ArtifactTransformContracts.Manifest, "json.explode/manifest") with
                { ArtifactContent = Inline(content, "json.explode/artifact-contents") with { Derivation = derivation }, Derivation = derivation };
            }
            if (previous is null || previous.Content.ValueKind != JsonValueKind.Object || !previous.Content.TryGetProperty("type", out _))
            { diagnostic = "schema_projection_undetermined"; return null; }
            return Inline(JsonProjectionContracts.Records(item.Content), "json.explode/record-projection") with { Derivation = derivation };
        }
        return function.Transformation?.Output ?? Inline(function.OutputSchema, $"function:{function.Reference.Name}@{function.Reference.Version}/{function.Reference.Digest}");
    }

    private static JsonCollectionCandidates ArtifactCollections(SchemaBindingSnapshot previous)
    {
        if (previous.ArtifactContent is { } content) return JsonCollectionContracts.Discover(content);
        var candidates = JsonCollectionContracts.Discover(previous);
        var prefix = JsonProjectionContracts.IsRecords(previous.Content) ? "/value"
            : previous.Content.ValueKind == JsonValueKind.Object && previous.Content.TryGetProperty("properties", out var properties)
                && properties.TryGetProperty("content", out _) ? "/content" : null;
        if (prefix is null) return new([], "schema_projection_undetermined");
        return candidates with
        {
            Collections = candidates.Collections.Where(item => item.DataPath == prefix || item.DataPath.StartsWith(prefix + "/", StringComparison.Ordinal))
            .Select(item => item with { DataPath = item.DataPath[prefix.Length..] }).ToArray()
        };
    }

    public static SchemaBindingSnapshot OutputContract(FlowVersion version, JsonElement schema)
    {
        var output = version.Graph?.GetOutputs().SingleOrDefault(o => o.Outcome == FlowOutputOutcome.Success);
        var snapshot = output is null ? null : version.SchemaBindings?.GetValueOrDefault("$.steps[" + output.Name + "].schema");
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
