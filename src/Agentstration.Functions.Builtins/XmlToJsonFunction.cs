using System.Text.Json;
using System.Xml;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Contracts;
using Agentstration.Schemas;
using Agentstration.Asc.Xml;

namespace Agentstration.Functions.Builtins;

/// <summary>A deliberately small child/attribute XPath subset; no expression evaluator or external I/O.</summary>
public sealed partial class XmlToJsonFunction(XmlContentOptions? xmlOptions = null, FunctionContentOptions? functionOptions = null) : INativeTransformationFunction
{
    public NativeFunctionDescriptor Descriptor { get; } = new("xml.to_json", "1.0.0",
        JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"value":{"type":"string"},"rules":{"type":"object"}},"required":["value","rules"],"additionalProperties":false}"""),
        JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}"""));

    public ValueTask<JsonElement> ExecuteAsync(JsonElement input, CancellationToken cancellationToken)
    {
        try
        {
            var rules = input.GetProperty("rules");
            ValidateRules(rules);
            var document = BoundedXml.Parse(input.GetProperty("value").GetString()!, cancellationToken, xmlOptions);
            var xml = xmlOptions ?? new();
            var functions = functionOptions ?? new();
            functions.Validate();
            return ValueTask.FromResult(XmlProjection.Project(document, rules, xml.MaximumSelectedNodes, xml.MaximumArrayItems,
                xml.MaximumMappingOperations, functions.MaximumValueBytes, Check, cancellationToken));
        }
        catch (XmlProjectionException error) { throw Error(error.Code); }
        catch (XmlContentLimitException error)
        {
            throw DataContracts.Failure("xml_input_limit", "function-input", "xml.to_json", "$.value", error.Rule,
                "bounded XML content", "processing limit exceeded", limit: error.Limit);
        }
        catch (Exception error) when (error is XmlException or FormatException or OverflowException)
        { throw Error("xml_value_invalid"); }
    }

    public static void ValidateRules(JsonElement rules)
    {
        try { XmlProjection.ValidateRules(rules); }
        catch (XmlProjectionException error) { throw Error(error.Code); }
    }

    private static void Check(long actual, int maximum, string unit, string property, string rule)
    {
        if (actual <= maximum) return;
        var output = rule == "xml_output_limit";
        var section = output ? FunctionContentOptions.SectionName : XmlContentOptions.SectionName;
        throw DataContracts.Failure(rule, output ? "function-output" : "function-input", "xml.to_json", output ? "$" : "$.value",
            rule, "bounded value", "processing limit exceeded", limit: new(unit, actual, Maximum: maximum, Setting: section + ":" + property));
    }

    private static TransformationFunctionException Error(string code) => new(code, "The bounded XML mapping could not be validated or executed.");
}
