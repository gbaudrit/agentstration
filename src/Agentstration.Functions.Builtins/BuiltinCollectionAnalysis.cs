using System.Text.Json;
using Agentstration.Functions.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Functions.Builtins;

internal static class BuiltinCollectionAnalysis
{
    internal delegate SchemaBindingSnapshot? Infer(JsonElement parameters, IReadOnlyDictionary<string, SchemaBindingSnapshot>? bindings,
        SchemaBindingSnapshot? input, out string? diagnostic);
    internal static NativeFunctionAnalysis Analyze(NativeFunctionAnalysisContext context, bool artifacts, Infer infer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var previous = context.Input;
        var collections = previous is null ? new JsonCollectionCandidates([]) : artifacts ? ArtifactCollections(previous) : JsonCollectionContracts.Discover(previous);
        var parameters = context.Parameters;
        var parent = context.DerivedItemSchemaParentHash;
        string? diagnostic = collections.Diagnostic;
        if (parameters.TryGetProperty("path", out var selected) && selected.ValueKind == JsonValueKind.String)
        {
            var candidate = collections.Collections.SingleOrDefault(item => item.DataPath == selected.GetString());
            if (candidate is not null && !parameters.TryGetProperty("itemSchema", out _))
            {
                var values = parameters.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
                values["itemSchema"] = JsonSerializer.SerializeToElement(candidate.Binding, JsonSerializerOptions.Web);
                parameters = JsonSerializer.SerializeToElement(values);
                parent ??= previous?.DefinitionHash;
            }
            if (candidate is null) diagnostic = "schema_projection_undetermined";
        }
        if (parent is not null && parent != previous?.DefinitionHash) diagnostic = "sequence_derived_contract_stale";
        SchemaBindingSnapshot? output = null;
        if (parameters.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String)
        {
            output = infer(parameters, context.SchemaBindings, previous, out var outputDiagnostic);
            diagnostic ??= outputDiagnostic;
        }
        return new(parameters, output)
        {
            Collections = collections.Collections,
            Diagnostic = diagnostic,
            Compatibility = diagnostic is null ? null : NativeFunctionCompatibility.Undetermined,
            DerivedItemSchemaParentHash = parent
        };
    }
    internal static JsonCollectionCandidates ArtifactCollections(SchemaBindingSnapshot previous)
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

}
