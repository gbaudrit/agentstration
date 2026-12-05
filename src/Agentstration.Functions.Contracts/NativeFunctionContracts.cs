using System.Text.Json;
using Agentstration.Functions.Abstractions;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Functions.Contracts;

/// <summary>One compiled implementation; the host retains authorization, binding acceptance and execution lifetime.</summary>
public interface INativeTransformationFunction
{
    NativeFunctionDescriptor Descriptor { get; }
    NativeFunctionCapabilities Capabilities => new();
    NativeFunctionAnalysis Analyze(NativeFunctionAnalysisContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new(context.Parameters, context.Function.Transformation?.Output
            ?? FunctionContentSchemas.Inline(context.Function.OutputSchema, $"function:{context.Function.Reference.Name}@{context.Function.Reference.Version}/{context.Function.Reference.Digest}"));
    }
    JsonElement PrepareDeclarationInput(JsonElement input, TransformationSchemaSnapshot declaration) =>
        throw new TransformationFunctionException("transformation_engine_invalid", "This engine does not accept a transformation declaration.");
    Exception DeclarationFailure(TransformationSchemaSnapshot declaration, SchemaFormatValidationResult validation) =>
        new TransformationFunctionException("transformation_input_invalid", "The content does not match the accepted input contract.");
    ValueTask<JsonElement> ExecuteAsync(JsonElement input, CancellationToken cancellationToken);
}

public sealed record NativeFunctionDescriptor(string Id, string Version, JsonElement InputSchema, JsonElement OutputSchema);
public sealed record NativeFunctionCapabilities(bool Preview = false, NativeFunctionDeclarationContract? Declaration = null);
public sealed record NativeFunctionDeclarationContract(string Format, string InputFormat, string OutputFormat,
    JsonElement InvocationSchema, SchemaFormatProviderIdentity? InputValidator = null);
public sealed record NativeFunctionCatalogEntry(string ImplementationId, string Description);
public enum NativeFunctionCompatibility { Undetermined, Verified, Incompatible }

/// <summary>Only declared, resolved contracts and authored configuration. No sample values or external resource access.</summary>
public sealed record NativeFunctionAnalysisContext(ResolvedTransformationFunction Function, SchemaBindingSnapshot? Input,
    JsonElement Parameters, IReadOnlyDictionary<string, SchemaBindingSnapshot>? SchemaBindings = null,
    string? DerivedItemSchemaParentHash = null, string? DerivedProjectionInputHash = null);
public sealed record NativeFunctionAnalysis(JsonElement Parameters, SchemaBindingSnapshot? Output)
{
    public NativeFunctionCompatibility? Compatibility { get; init; }
    public IReadOnlyList<JsonCollectionContract> Collections { get; init; } = [];
    public IReadOnlyList<JsonProjectionProperty> Properties { get; init; } = [];
    public bool PropertyCollection { get; init; }
    public string? PropertyDiagnostic { get; init; }
    public string? Diagnostic { get; init; }
    public string? ConfigurationError { get; init; }
    public string? DerivedItemSchemaParentHash { get; init; }
    public string? DerivedProjectionInputHash { get; init; }
}

/// <summary>Host-owned invocation metadata; never caller-authored business input.</summary>
public interface INativeFunctionExecutionContext
{
    string? InvocationId { get; }
    IReadOnlyDictionary<string, SchemaBindingSnapshot>? SchemaBindings { get; }
}

public sealed record JsonProjectionProperty(string Path, string Name, string Type, int Depth, bool Required, bool Container);
public sealed record JsonProjectionCandidates(IReadOnlyList<JsonProjectionProperty> Properties, string? Diagnostic = null);
