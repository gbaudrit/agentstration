using System.Text.Json;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Functions.Builtins;

internal static class JsonProjectContractAnalysis
{
    internal static NativeFunctionAnalysis Analyze(NativeFunctionAnalysisContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var input = JsonProjectionContracts.InputContract(context.Input, context.SchemaBindings, context.Parameters);
        var choices = input is null ? new JsonProjectionCandidates([]) : JsonProjectionContracts.Discover(input);
        string? diagnostic = null, configuration = null;
        SchemaBindingSnapshot? output = null;
        if (context.DerivedProjectionInputHash is { } parent && (input is null || JsonProjectionContracts.InputIdentityHash(input) != parent))
            diagnostic = "sequence_derived_contract_stale";
        try
        {
            if (context.Parameters.TryGetProperty("paths", out var paths)) _ = JsonPropertyProjection.Normalize(paths.EnumerateArray().Select(p => p.GetString()!));
            output = input is null ? null : JsonProjectionContracts.Project(input, context.Parameters);
            if (input is null) diagnostic ??= "schema_projection_undetermined";
        }
        catch (TransformationFunctionException error) { configuration = error.Code; }
        catch (SchemaSelectionException error) { diagnostic ??= error.Code; }
        catch (DataContractException error) { diagnostic ??= error.Code; }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException) { configuration = "function_projection_mode_required"; }
        return new(context.Parameters, output)
        {
            Properties = choices.Properties,
            PropertyCollection = input is not null && JsonProjectionContracts.IsCollection(input),
            PropertyDiagnostic = choices.Diagnostic,
            Diagnostic = diagnostic,
            ConfigurationError = configuration,
            Compatibility = diagnostic is null ? null : NativeFunctionCompatibility.Undetermined,
            DerivedProjectionInputHash = context.DerivedProjectionInputHash
        };
    }
}
