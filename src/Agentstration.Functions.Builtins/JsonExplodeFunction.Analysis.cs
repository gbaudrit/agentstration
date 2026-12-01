using System.Text.Json;
using Agentstration.Functions.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using static Agentstration.Functions.Contracts.FunctionContentSchemas;

namespace Agentstration.Functions.Builtins;

public sealed partial class JsonExplodeFunction
{
    public NativeFunctionCapabilities Capabilities => new(Preview: true);
    public NativeFunctionAnalysis Analyze(NativeFunctionAnalysisContext context, CancellationToken ct) =>
        BuiltinCollectionAnalysis.Analyze(context, false, InferOutput, ct);
    private static SchemaBindingSnapshot? InferOutput(JsonElement parameters, IReadOnlyDictionary<string, SchemaBindingSnapshot>? snapshots,
        SchemaBindingSnapshot? previous, out string? diagnostic)
    {
        diagnostic = null;

        if (snapshots is null || !snapshots.TryGetValue("itemSchema", out var item)) return null;

        SchemaContractEvidence? evidence = item.Source is { ScopeRef: { } scope, Namespace: { } ns } source && item.SchemaUid is { } uid && item.SchemaGeneration is { } generation
            ? new(source.Name, source.Version, scope, ns, uid, generation, item.ParentDefinitionHash ?? item.DefinitionHash, source.SchemaPath, item.DefinitionHash) : null;
        var derivation = new SchemaDerivationEvidence("json.explode", item.DefinitionHash, item.Path, [parameters.GetProperty("path").GetString()!], evidence, previous?.Derivation);
        if (previous is { Format: SchemaFormatIds.JsonSchema, Content.ValueKind: JsonValueKind.Object }
            && previous.Content.TryGetProperty("properties", out var properties) && properties.TryGetProperty("artifacts", out _))
        {
            var content = JsonRecordProjection.Collection(DataContracts.Declared(item.Content, "json.explode/record")!).Schema!.Value;
            return Inline(FunctionContentSchemas.ArtifactManifest, "json.explode/manifest") with
            { ArtifactContent = Inline(content, "json.explode/artifact-contents") with { Derivation = derivation }, Derivation = derivation };
        }
        if (previous is null || previous.Content.ValueKind != JsonValueKind.Object || !previous.Content.TryGetProperty("type", out _))
        { diagnostic = "schema_projection_undetermined"; return null; }
        return Inline(JsonProjectionContracts.Records(item.Content), "json.explode/record-projection") with { Derivation = derivation };

    }
}
