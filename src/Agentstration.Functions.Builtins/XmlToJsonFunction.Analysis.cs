using System.Text.Json;
using Agentstration.Functions.Contracts;
using Agentstration.Schemas;
namespace Agentstration.Functions.Builtins;

public sealed partial class XmlToJsonFunction
{
    public NativeFunctionCapabilities Capabilities => new(Preview: true, Declaration: new(TransformationSchemaFormatHandler.Format,
        BuiltinXmlSchemaFormatHandler.Format, "json-schema", FunctionInvocationSchemas.TextContent, new("builtin/xml-xsd", "1.0")));
    public JsonElement PrepareDeclarationInput(JsonElement input, TransformationSchemaSnapshot declaration) =>
        JsonSerializer.SerializeToElement(new { value = input.GetProperty("value"), rules = TransformationSchemaFormatHandler.Parse(declaration.Declaration.Content).Rules });
    public Exception DeclarationFailure(TransformationSchemaSnapshot declaration, SchemaFormatValidationResult validation)
    {

        if (validation.Issues.FirstOrDefault(issue => issue.Limit is not null) is { Limit: { } limit } exceeded)
            return DataContracts.Failure("transformation_input_invalid", "function-input", declaration.Input.Path, "$.value",
                exceeded.Code, "bounded XML content", "processing limit exceeded", limit: limit);
        var issue = validation.Issues[0];
        var xml = issue.Xml ?? new XmlContractDiagnostic("contract");
        if (declaration.Input.Source is { ScopeRef: { } schemaScope, Namespace: { } schemaNamespace } source
            && declaration.Input.SchemaUid is { } schemaUid && declaration.Input.SchemaGeneration is { } generation)
            xml = xml with
            {
                Schema = new(source.Name, source.Version, schemaScope, schemaNamespace, schemaUid, generation,
                declaration.Input.ParentDefinitionHash ?? declaration.Input.DefinitionHash, source.SchemaPath, declaration.Input.DefinitionHash)
            };
        return DataContracts.Failure("transformation_input_invalid", "function-input", declaration.Input.Path, "$.value",
            issue.Code, "XML matching the accepted XSD", "invalid XML content", xml: xml);

    }
    public NativeFunctionAnalysis Analyze(NativeFunctionAnalysisContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var mapping = context.Function.Transformation;
        return new(context.Parameters, mapping?.Output ?? FunctionContentSchemas.Inline(context.Function.OutputSchema, $"function:{context.Function.Reference.Name}@{context.Function.Reference.Version}/{context.Function.Reference.Digest}"))
        {
            Compatibility = mapping is null ? null : context.Input is { Format: BuiltinXmlSchemaFormatHandler.Format } input
                && input.DefinitionHash == mapping.Input.DefinitionHash ? NativeFunctionCompatibility.Verified : NativeFunctionCompatibility.Undetermined
        };
    }
}
