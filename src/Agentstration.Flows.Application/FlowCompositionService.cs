using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public sealed record CompiledFlowComposition(FlowVersion Definition, FlowCompositionReceipt? Receipt);

/// <summary>Expands declared points into ordinary, exact-version governed child calls at admission.</summary>
public sealed class FlowCompositionService(FlowService flows, FlowContentOptions? contentOptions = null)
{
    internal static bool IsInvocationEnvelope(JsonElement schema) => schema.ValueKind == JsonValueKind.Object
        && schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
        && properties.TryGetProperty("value", out _) && properties.TryGetProperty("parameters", out _);
    public const int MaximumCallsPerPoint = 32;
    public const int MaximumCalls = 128;
    public async Task<CompiledFlowComposition> ResolveAsync(FlowVersion template,
        IReadOnlyDictionary<string, IReadOnlyList<FlowCompositionCall>> bindings, ResourceScopeRef consumer, CancellationToken ct,
        bool acceptedSchemaBindings = false, ResourceNamespace? ownerNamespace = null,
        IReadOnlyDictionary<string, ResourceScopeRef>? ownedPointUseScopes = null)
    {
        var templateHash = template.DefinitionHash ?? (template.Graph is { } templateGraph ? FlowDefinitionHash.Compute(templateGraph) : FlowDefinitionHash.Compute(template.Definition));
        template = await flows.CompileFunctionsAsync(template, consumer, ct);
        var points = template.Graph?.Steps.OfType<FlowCompositionPointStepDefinition>().ToArray() ?? [];
        foreach (var owned in ownedPointUseScopes ?? new Dictionary<string, ResourceScopeRef>())
        {
            var boundary = points.SingleOrDefault(point => point.Point == owned.Key);
            if (boundary is null || boundary.AllowEmpty || bindings.GetValueOrDefault(owned.Key) is not { Count: 1 } calls
                || !calls[0].PassInputDirectly)
                throw Error("flow_definition_authorization_invalid");
        }
        if (points.Length == 0)
        {
            if (bindings.Count != 0) throw Error("flow_composition_point_unknown");
            return new(template, (template.DefinitionHash ?? templateHash) == templateHash ? null : new(templateHash, template.DefinitionHash!, new Dictionary<string, IReadOnlyList<FlowCompositionCall>>()));
        }
        if (points.Select(p => p.Point).Distinct(StringComparer.Ordinal).Count() != points.Length
            || bindings.Keys.Any(name => !points.Any(point => point.Point == name))) throw Error("flow_composition_point_unknown");
        var selected = new Dictionary<string, IReadOnlyList<FlowCompositionCall>>(StringComparer.Ordinal);
        var replacements = new Dictionary<string, IReadOnlyList<FlowStepDefinition>>(StringComparer.Ordinal);
        var producedSchemas = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var producedContracts = new Dictionary<string, Agentstration.Schemas.Contracts.SchemaBindingSnapshot>(StringComparer.Ordinal);
        var textAcquisitions = new HashSet<string>(StringComparer.Ordinal);
        var addedTransitions = new List<FlowTransitionDefinition>();
        var total = 0;
        foreach (var point in points)
        {
            var configured = bindings.GetValueOrDefault(point.Point) ?? [];
            if (configured.Count > MaximumCallsPerPoint || (total += configured.Count) > MaximumCalls) throw Error("flow_composition_limit");
            if (!configured.Any(call => !call.Disabled) && (!point.AllowEmpty || !FlowCompositionSchema.IsAssignable(point.InputSchema, point.OutputSchema)))
                throw Error("flow_composition_binding_required");
            var calls = new List<FlowCompositionCall>();
            var nodes = new List<FlowStepDefinition>();
            var previousSchema = point.InputSchema;
            Agentstration.Schemas.Contracts.SchemaBindingSnapshot? previousContract = null;
            var mapping = point.InputMapping ?? JsonSerializer.SerializeToElement("${transition.output}");
            // Keep guarantees already established by an earlier governed point. A generic JSON
            // boundary must not erase the Operation contract before a typed transformation Flow.
            if (IsUnconstrained(previousSchema) && mapping.ValueKind == JsonValueKind.String
                && mapping.GetString() is { } referenceMapping && referenceMapping.StartsWith("${steps.", StringComparison.Ordinal)
                && referenceMapping.EndsWith(".output}", StringComparison.Ordinal)
                && producedSchemas.TryGetValue(referenceMapping[8..^8], out var produced)) previousSchema = produced;
            var acquisitionStep = mapping.ValueKind == JsonValueKind.String
                && mapping.GetString() is { } sourceMapping && sourceMapping.StartsWith("${steps.", StringComparison.Ordinal)
                && sourceMapping.EndsWith(".output}", StringComparison.Ordinal) ? sourceMapping[8..^8] : null;
            previousContract = acquisitionStep is not null && producedContracts.TryGetValue(acquisitionStep, out var producerContract) ? producerContract : SourceSequenceService.Inline(previousSchema, "composition:" + point.Point);
            var hasAcquisitionContent = acquisitionStep is not null && textAcquisitions.Contains(acquisitionStep);
            foreach (var authoredCall in configured)
            {
                var call = authoredCall;
                if (call.Parameters.ValueKind != JsonValueKind.Object || call.Parameters.GetRawText().Length > FlowCompositionSchema.MaximumParametersLength) throw Error("flow_composition_parameters_invalid");
                if (call.Disabled)
                {
                    if (call.PassInputDirectly) throw Error("flow_composition_boundary_invalid");
                    calls.Add(call with { Parameters = call.Parameters.Clone(), FunctionSchemaSnapshots = null });
                    continue;
                }
                if (call.Function is { } functionReference)
                {
                    if (call.Flow is not null || call.PassInputDirectly || call.Parameters.TryGetProperty("value", out _)) throw Error("flow_composition_function_ambiguous");
                    var function = await flows.ResolveFunctionAsync(functionReference with { Namespace = functionReference.Namespace ?? template.FlowId.Namespace }, consumer, ct);
                    var inputSource = call.FunctionInputSource ?? (!acceptedSchemaBindings && nodes.Count == 0
                        && hasAcquisitionContent && FlowCompositionInputs.ExpectsText(function.InputSchema)
                            ? FlowCompositionFunctionInputSource.AcquisitionContent : FlowCompositionFunctionInputSource.PreviousResult);
                    var functionMapping = mapping;
                    var valueSchema = previousSchema;
                    if (inputSource == FlowCompositionFunctionInputSource.AcquisitionContent)
                    {
                        if (nodes.Count != 0 || !hasAcquisitionContent || !FlowCompositionInputs.ExpectsText(function.InputSchema))
                            throw Error("flow_composition_function_input_incompatible");
                        valueSchema = producedSchemas[acquisitionStep!].GetProperty("properties").GetProperty("content");
                        functionMapping = JsonSerializer.SerializeToElement(mapping.GetString()![..^1] + ".content}");
                    }
                    else if (inputSource != FlowCompositionFunctionInputSource.PreviousResult)
                        throw Error("flow_composition_function_input_incompatible");
                    if (!acceptedSchemaBindings && call.DerivedItemSchemaParentHash is { } derived
                        && previousContract?.DefinitionHash != derived) throw Error("sequence_derived_contract_stale");
                    if (!acceptedSchemaBindings && function.ImplementationId == "json.explode"
                        && !call.Parameters.TryGetProperty("itemSchema", out _) && previousContract is not null
                        && call.Parameters.TryGetProperty("path", out var dataPath) && dataPath.ValueKind == JsonValueKind.String)
                    {
                        var candidate = Agentstration.Schemas.Contracts.JsonCollectionContracts.Discover(previousContract)
                            .Collections.SingleOrDefault(item => item.DataPath == dataPath.GetString());
                        if (candidate is not null)
                        {
                            var parameters = call.Parameters.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
                            parameters["itemSchema"] = JsonSerializer.SerializeToElement(candidate.Binding, JsonSerializerOptions.Web);
                            call = call with { Parameters = JsonSerializer.SerializeToElement(parameters), DerivedItemSchemaParentHash = previousContract.DefinitionHash };
                        }
                    }
                    JsonElement arguments;
                    JsonElement? functionParameters = null;
                    if (function.InputSchema.TryGetProperty("properties", out var functionProperties) && functionProperties.TryGetProperty("value", out var functionValue))
                    {
                        if (!FunctionValueCompatible(valueSchema, functionValue)) throw Error("flow_composition_function_input_incompatible");
                        FlowCompositionSchema.ValidateValue(Agentstration.Functions.Contracts.FunctionInvocationSchemas.Parameters(function.InputSchema), call.Parameters,
                            allowDynamicSchema: true, maximumValueBytes: (contentOptions ?? new()).MaximumValueBytes);
                        if (function.ImplementationId == "json.project" && call.Parameters.TryGetProperty("paths", out var propertyPaths))
                        {
                            try { _ = Agentstration.Functions.Abstractions.JsonPropertyProjection.Normalize(propertyPaths.EnumerateArray().Select(path => path.GetString()!)); }
                            catch (Agentstration.Functions.Abstractions.TransformationFunctionException error) { throw new FlowValidationException(error.Code, error.Message); }
                        }
                        arguments = JsonSerializer.SerializeToElement(new { value = functionMapping.Clone() });
                        functionParameters = call.Parameters.Clone();
                    }
                    else
                    {
                        if (call.Parameters.EnumerateObject().Any() || !FunctionValueCompatible(valueSchema, function.InputSchema)) throw Error("flow_composition_contract_incompatible");
                        arguments = functionMapping.Clone();
                    }
                    var functionName = $"cp-{Hash(point.Name)[..12]}-{calls.Count + 1:D2}";
                    var schemaSnapshots = await flows.ResolveFunctionSchemasAsync(function.InputSchema, call.Parameters, consumer,
                        ownerNamespace ?? template.FlowId.Namespace, $"$.compositions[{point.Point}][{calls.Count}].parameters", ct,
                        call.FunctionSchemaSnapshots, acceptedSchemaBindings);
                    if (template.Graph!.Steps.Any(step => step.Name == functionName)) throw Error("flow_composition_step_conflict");
                    calls.Add(call with { Function = function.Reference, Parameters = call.Parameters.Clone(), FunctionSchemaSnapshots = schemaSnapshots, FunctionInputSource = inputSource });
                    var projectedInput = Agentstration.Functions.Contracts.JsonProjectionContracts.InputContract(previousContract, schemaSnapshots, call.Parameters);
                    if (!acceptedSchemaBindings && call.DerivedProjectionInputHash is { } projectedParent
                        && (projectedInput is null || Agentstration.Functions.Contracts.JsonProjectionContracts.InputIdentityHash(projectedInput) != projectedParent)) throw Error("sequence_derived_contract_stale");
                    var producedContract = SourceSequenceService.FunctionOutputContract(function, call.Parameters, schemaSnapshots, previousContract, out _);
                    nodes.Add(FlowService.FunctionStep(functionName, function, arguments, point.DisplayName, parameters: functionParameters, outputSchema: producedContract?.Content, schemaSnapshots: schemaSnapshots));
                    addedTransitions.Add(new($"{functionName}-next", functionName, "success", point.Name));
                    if (nodes.Count > 1)
                    {
                        var priorName = nodes[^2].Name;
                        var priorIndex = addedTransitions.FindIndex(t => t.FromStep == priorName);
                        addedTransitions[priorIndex] = addedTransitions[priorIndex] with { ToStep = functionName };
                    }
                    mapping = JsonSerializer.SerializeToElement("${steps." + functionName + ".output}");
                    previousSchema = producedContract?.Content ?? function.OutputSchema;
                    previousContract = producedContract;
                    continue;
                }
                var reference = call.Flow ?? throw Error("flow_composition_target_required");
                var definitionConsumer = ownedPointUseScopes?.GetValueOrDefault(point.Point, consumer) ?? consumer;
                var child = await ResolveCallAsync(reference, definitionConsumer, template.FlowId.Namespace, ct);
                await RejectCyclesAsync(child, definitionConsumer, [Key(template)], 0, ct);
                if (child.Graph?.Steps.OfType<FlowCompositionPointStepDefinition>().Any(p => !p.AllowEmpty) == true)
                    throw Error("flow_composition_child_binding_required");
                var inputSchema = child.Graph?.ResolveInputSchema() ?? throw Error("flow_composition_contract_required");
                JsonElement input;
                var contentCall = !call.PassInputDirectly && (child.Graph.ContentTransformation || !IsInvocationEnvelope(inputSchema));
                if (!contentCall && call.FunctionInputSource is not null) throw Error("flow_composition_function_ambiguous");
                if (contentCall)
                {
                    if (call.Parameters.EnumerateObject().Any()) throw Error("flow_composition_parameters_invalid");
                    var source = call.FunctionInputSource ?? (!acceptedSchemaBindings && nodes.Count == 0
                        && hasAcquisitionContent && FlowCompositionInputs.ExpectsText(inputSchema)
                            ? FlowCompositionFunctionInputSource.AcquisitionContent : FlowCompositionFunctionInputSource.PreviousResult);
                    var contentSchema = previousSchema;
                    input = mapping.Clone();
                    if (source == FlowCompositionFunctionInputSource.AcquisitionContent)
                    {
                        if (nodes.Count != 0 || !hasAcquisitionContent || !FlowCompositionInputs.ExpectsText(inputSchema))
                            throw Error("flow_composition_function_input_incompatible");
                        contentSchema = producedSchemas[acquisitionStep!].GetProperty("properties").GetProperty("content");
                        input = JsonSerializer.SerializeToElement(mapping.GetString()![..^1] + ".content}");
                    }
                    else if (source != FlowCompositionFunctionInputSource.PreviousResult) throw Error("flow_composition_function_input_incompatible");
                    if (!FlowCompositionSchema.IsAssignable(contentSchema, inputSchema)) throw Incompatible(template, point, "flowInput", contentSchema, inputSchema);
                    call = call with { FunctionInputSource = source };
                }
                else if (call.PassInputDirectly)
                {
                    if (call.Parameters.EnumerateObject().Any()) throw Error("flow_composition_parameters_invalid");
                    if (!previousSchema.TryGetProperty("type", out var sourceType) || !inputSchema.TryGetProperty("type", out var targetType)
                        || !JsonElement.DeepEquals(sourceType, targetType)) throw Incompatible(template, point, "flowInput", previousSchema, inputSchema);
                    input = mapping.Clone();
                }
                else
                {
                    if (!inputSchema.TryGetProperty("properties", out var properties) || !properties.TryGetProperty("value", out var value)
                        || !properties.TryGetProperty("parameters", out var parameters)) throw Incompatible(template, point, "flowInputEnvelope", previousSchema, inputSchema);
                    if (!FlowCompositionSchema.IsAssignable(previousSchema, value)) throw Incompatible(template, point, "flowInput", previousSchema, value);
                    FlowCompositionSchema.ValidateValue(parameters, call.Parameters, maximumValueBytes: (contentOptions ?? new()).MaximumValueBytes);
                    input = mapping.Clone();
                }
                var outputs = child.Graph!.GetOutputs().Where(output => output.Outcome == FlowOutputOutcome.Success).ToArray();
                if (outputs.Length != 1) throw Error("flow_composition_output_ambiguous");
                // Dynamic acquisition adapters infer only the generic acquisition Tool contract.
                // Use the governed Operation contract unless the adapter explicitly declares one.
                // Ordinary transformation Flows still use their own resolved output schema.
                var declaredOutput = child.Graph.Steps.OfType<OutputFlowStepDefinition>()
                    .Single(output => output.Name == outputs[0].Name).Schema ?? child.Graph.OutputSchema;
                var outputSchema = call.PassInputDirectly && reference.OutputSchema is { } operationSchema
                    && (declaredOutput is null || IsUnconstrained(declaredOutput.Value)
                        || FlowCompositionSchema.IsAssignable(operationSchema, declaredOutput.Value))
                    ? operationSchema : outputs[0].Schema ?? throw Error("flow_composition_output_ambiguous");
                var resource = await flows.GetExactAsync(child.ScopeRef, child.FlowId, ct) ?? throw Error("flow_composition_child_unavailable");
                var exact = call with
                {
                    Flow = reference with
                    {
                        VersionStrategy = FlowCallVersionStrategy.Exact,
                        Version = child.Version,
                        Namespace = child.FlowId.Namespace,
                        ScopeRef = child.ScopeRef,
                        ResourceUid = resource.Value.Uid,
                        DefinitionHash = child.DefinitionHash ?? FlowDefinitionHash.Compute(child.Graph)
                    },
                    Parameters = call.Parameters.Clone()
                };
                calls.Add(exact);
                var name = $"cp-{Hash(point.Name)[..12]}-{calls.Count:D2}";
                if (template.Graph!.Steps.Any(step => step.Name == name)) throw Error("flow_composition_step_conflict");
                nodes.Add(new FlowCallStepDefinition
                {
                    Name = name,
                    DisplayName = $"{point.DisplayName ?? point.Point} {calls.Count}",
                    Flow = exact.Flow,
                    InputMapping = input,
                    CompositionPoint = point.Point,
                    CompositionParameters = call.PassInputDirectly || contentCall ? null : call.Parameters.Clone()
                });
                var eventName = child.Graph.Steps.OfType<OutputFlowStepDefinition>().Single(output => output.Name == outputs[0].Name).Outcome.HasValue
                    ? outputs[0].Name : "completed";
                addedTransitions.Add(new($"{name}-next", name, eventName, point.Name));
                if (nodes.Count > 1)
                {
                    var prior = nodes[^2].Name;
                    var index = addedTransitions.FindIndex(transition => transition.FromStep == prior);
                    addedTransitions[index] = addedTransitions[index] with { ToStep = name };
                }
                mapping = JsonSerializer.SerializeToElement("${steps." + name + ".output}");
                previousSchema = outputSchema;
                previousContract = call.PassInputDirectly && reference.OutputSchemaSnapshot is { } rawSnapshot && JsonElement.DeepEquals(Agentstration.Schemas.JsonSchemaSelection.Select(rawSnapshot.Content), outputSchema) ? rawSnapshot : SourceSequenceService.OutputContract(child, outputSchema);
            }
            // Dynamic native results are checked by the existing typed boundary Transform below.
            // A function such as json.explode returns acquisition records or an Artifact manifest
            // according to its actual input; an unconstrained descriptor cannot prove that shape statically.
            var dynamicFunctionOutput = calls.LastOrDefault(call => !call.Disabled)?.Function is not null && IsUnconstrained(previousSchema);
            if (!dynamicFunctionOutput && !FlowCompositionSchema.IsAssignable(previousSchema, point.OutputSchema))
                throw Incompatible(template, point, "output", previousSchema, point.OutputSchema);
            if (previousContract is not null) producedContracts[point.Name] = previousContract;
            producedSchemas[point.Name] = IsUnconstrained(point.OutputSchema) ? previousSchema.Clone() : point.OutputSchema.Clone();
            if (point.Point == "acquisition" && configured.Count == 1 && configured[0].PassInputDirectly
                && FlowCompositionInputs.IsTextResponse(producedSchemas[point.Name])) textAcquisitions.Add(point.Name);
            nodes.Add(new TransformFlowStepDefinition
            {
                Name = point.Name,
                DisplayName = point.DisplayName,
                Description = point.Description,
                ArtifactOutput = point.ArtifactOutput,
                Mapping = mapping.Clone(),
                Schema = point.OutputSchema.Clone()
            });
            replacements.Add(point.Name, nodes);
            selected.Add(point.Point, calls);
        }
        var graph = template.Graph! with
        {
            Steps = template.Graph!.Steps.SelectMany(step => replacements.TryGetValue(step.Name, out var nodes) ? nodes : [step]).ToArray(),
            EntryStep = replacements.TryGetValue(template.Graph.EntryStep, out var entry) ? entry[0].Name : template.Graph.EntryStep,
            Transitions = template.Graph.Transitions.Select(transition => replacements.TryGetValue(transition.ToStep, out var nodes)
                ? transition with { ToStep = nodes[0].Name } : transition).Concat(addedTransitions).ToArray()
        };
        var hash = FlowDefinitionHash.Compute(graph);
        return new(template with { Graph = graph, DefinitionHash = hash },
            new(templateHash, hash, selected));
    }
    // Function value constraints are checked on the actual value by the authority. Check known structure here.
    private static bool FunctionValueCompatible(JsonElement output, JsonElement input)
    {
        if (IsUnconstrained(output) || IsUnconstrained(input)) return true;
        if (input.TryGetProperty("anyOf", out var alternatives)) return alternatives.EnumerateArray().Any(candidate => FunctionValueCompatible(output, candidate));
        if (!output.TryGetProperty("type", out var actual) || !input.TryGetProperty("type", out var expected)) return false;
        if (actual.ValueKind != JsonValueKind.String || expected.ValueKind != JsonValueKind.String) return false;
        if (!JsonElement.DeepEquals(actual, expected)) return actual.GetString() == "integer" && expected.GetString() == "number";
        if (expected.GetString() == "array" && input.TryGetProperty("items", out var items))
            return output.TryGetProperty("items", out var produced) && FunctionValueCompatible(produced, items);
        if (expected.GetString() != "object") return true;
        var guaranteed = output.TryGetProperty("required", out var requiredOutput) ? requiredOutput.EnumerateArray().Select(value => value.GetString()).ToHashSet(StringComparer.Ordinal) : [];
        if (input.TryGetProperty("required", out var requiredInput) && requiredInput.EnumerateArray().Any(value => !guaranteed.Contains(value.GetString()))) return false;
        if (input.TryGetProperty("properties", out var properties) && output.TryGetProperty("properties", out var available))
            foreach (var property in properties.EnumerateObject())
                if (available.TryGetProperty(property.Name, out var source) && !FunctionValueCompatible(source, property.Value)) return false;
        return true;
    }

    private static bool IsUnconstrained(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) return false;
        if (!schema.EnumerateObject().Any()) return true;
        if (schema.EnumerateObject().Any(property => property.Name is not ("type" or "title" or "description" or "$schema" or "default" or "examples"))
            || !schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.Array) return false;
        var types = type.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()).ToHashSet(StringComparer.Ordinal);
        return new[] { "object", "array", "string", "number", "boolean", "null" }.All(types.Contains);
    }

    public async Task<FlowVersion> ResolveCallAsync(FlowCallReference reference, ResourceScopeRef consumer,
        ResourceNamespace ownerNamespace, CancellationToken ct)
    {
        if (reference.VersionStrategy == FlowCallVersionStrategy.Active && !string.IsNullOrWhiteSpace(reference.Version)
            || reference.VersionStrategy == FlowCallVersionStrategy.Exact && string.IsNullOrWhiteSpace(reference.Version))
            throw Error("flow_composition_reference_invalid");
        var id = reference.Resolve(ownerNamespace);
        FlowVersion resolved;
        try
        {
            resolved = await flows.ResolveAsync(consumer, new(id, reference.VersionStrategy == FlowCallVersionStrategy.Exact ? reference.Version : null,
                reference.VersionStrategy == FlowCallVersionStrategy.Active, id.Namespace, reference.ScopeRef), ownerNamespace, ct);
        }
        catch (Exception exception) when (exception is FlowReferenceOutsideScopeException or FlowReferenceAmbiguousException or FlowNotFoundException)
        { throw Error("flow_composition_child_unavailable"); }
        var resource = await flows.GetExactAsync(resolved.ScopeRef, id, ct);
        if (resource?.Value.Enabled != true) throw Error("flow_composition_child_unavailable");
        await flows.ValidateUseAsync(resolved.ScopeRef, id, resolved.Version, consumer, reference.ResourceUid, ct);
        if (reference.DefinitionHash is { } expected && expected != resolved.DefinitionHash) throw Error("flow_composition_child_changed");
        return resolved;
    }
    private async Task RejectCyclesAsync(FlowVersion version, ResourceScopeRef consumer, HashSet<string> path, int depth, CancellationToken ct)
    {
        if (depth > 8 || !path.Add(Key(version))) throw Error("flow_composition_cycle");
        try
        {
            foreach (var reference in version.Graph?.Steps.Select(step => step switch
            { FlowCallStepDefinition call => call.Flow, RepeatFlowStepDefinition repeat => repeat.Flow, _ => null }).Where(value => value is not null) ?? [])
                await RejectCyclesAsync(await ResolveCallAsync(reference!, consumer, version.FlowId.Namespace, ct), consumer, path, depth + 1, ct);
        }
        finally { path.Remove(Key(version)); }
    }
    private static string Key(FlowVersion flow) => $"{flow.ScopeRef.Value}/{flow.FlowId}/{flow.Version}";
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static FlowValidationException Incompatible(FlowVersion template, FlowCompositionPointStepDefinition point,
        string boundary, JsonElement actual, JsonElement expected) => new("flow_composition_contract_incompatible", "The configured Flow composition contracts are incompatible.")
        { CompositionDiagnostic = new(point.Point, boundary, template.FlowId.ToString(), template.Version, TypeName(actual), TypeName(expected)) };
    private static string TypeName(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) return "unknown";
        if (!schema.EnumerateObject().Any()) return "any";
        if (!schema.TryGetProperty("type", out var type)) return "unspecified";
        var names = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().ToArray() : [type];
        var safe = names.Where(value => value.ValueKind == JsonValueKind.String
            && value.GetString() is "object" or "array" or "string" or "number" or "integer" or "boolean" or "null").Select(value => value.GetString()).Take(7).ToArray();
        return safe.Length == 0 ? "unknown" : string.Join('|', safe);
    }
    private static FlowValidationException Error(string code) => new(code, "The configured Flow composition is unavailable, incompatible or exceeds its limits.");
}
