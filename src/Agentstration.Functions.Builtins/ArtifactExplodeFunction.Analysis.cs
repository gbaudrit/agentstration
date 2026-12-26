using System.Text.Json;
using Agentstration.Functions.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using static Agentstration.Functions.Contracts.FunctionContentSchemas;

namespace Agentstration.Functions.Builtins;

public sealed partial class ArtifactExplodeFunction
{
    public NativeFunctionCapabilities Capabilities => new(Preview: true);
    public NativeFunctionAnalysis Analyze(NativeFunctionAnalysisContext context, CancellationToken ct) =>
        BuiltinCollectionAnalysis.Analyze(context, true, InferOutput, ct);
    private static SchemaBindingSnapshot? InferOutput(JsonElement parameters, IReadOnlyDictionary<string, SchemaBindingSnapshot>? snapshots,
        SchemaBindingSnapshot? previous, out string? diagnostic)
    {
        diagnostic = null;

        var manifest = Inline(FunctionContentSchemas.ArtifactManifest, "artifact.explode/manifest");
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
            && parameters.TryGetProperty("path", out var artifactPath) && artifactPath.GetString() == ""
            && (!parameters.TryGetProperty("mode", out var mode) || mode.GetString() == "arrayItems"))
        {
            var schema = previous.Content.GetProperty("properties").GetProperty("value").GetProperty("items");
            return manifest with { ArtifactContent = Inline(schema, "artifact.explode/record") with { Derivation = previous.Derivation } };
        }
        return manifest;

    }
}
