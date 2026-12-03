using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Functions.Contracts;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Web.FlowDesigner.Backend;

/// <summary>Authoring selections shared by Source cards and Flow nodes.</summary>
public static class FlowFunctionConfiguration
{
    public static FlowCompositionCall UpdateParameters(FlowCompositionCall call, JsonElement parameters)
    {
        var values = parameters.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
        var samePath = Same("path");
        if (!samePath && call.DerivedItemSchemaParentHash is not null) values.Remove("itemSchema");
        return call with
        {
            Parameters = JsonSerializer.SerializeToElement(values),
            FunctionSchemaSnapshots = null,
            DerivedItemSchemaParentHash = samePath && Same("itemSchema") ? call.DerivedItemSchemaParentHash : null,
            DerivedProjectionInputHash = Same("paths") && Same("target") && Same("inputSchema") ? call.DerivedProjectionInputHash : null
        };
        bool Same(string name) => call.Parameters.TryGetProperty(name, out var before)
            ? parameters.TryGetProperty(name, out var after) && JsonElement.DeepEquals(before, after)
            : !parameters.TryGetProperty(name, out _);
    }

    public static FlowCompositionCall SelectCollection(FlowCompositionCall call, string? selection, SequenceStepContract? contract)
    {
        var values = call.Parameters.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
        values.Remove("path");
        if (call.DerivedItemSchemaParentHash is not null) values.Remove("itemSchema");
        if (selection?.StartsWith("path:", StringComparison.Ordinal) == true
            && contract?.Collections.SingleOrDefault(item => item.DataPath == selection[5..]) is { } collection)
        {
            values["path"] = JsonSerializer.SerializeToElement(collection.DataPath);
            values["itemSchema"] = JsonSerializer.SerializeToElement(collection.Binding, JsonSerializerOptions.Web);
        }
        return call with
        {
            Parameters = JsonSerializer.SerializeToElement(values),
            FunctionSchemaSnapshots = null,
            DerivedItemSchemaParentHash = values.ContainsKey("path") ? contract?.Input?.DefinitionHash : null
        };
    }

    public static FlowCompositionCall SelectProperties(FlowCompositionCall call, IReadOnlyList<string> paths, SequenceStepContract? contract)
    {
        var values = new Dictionary<string, object> { ["paths"] = paths };
        var input = contract?.Input;
        var literal = call.Parameters.TryGetProperty("target", out var target) && target.GetString() == "value";
        if (literal && input is not null) { values["target"] = "value"; input = input with { ArtifactContent = null }; }
        if (input?.ArtifactContent is { } content)
        {
            values["target"] = "contents";
            values["inputSchema"] = new SchemaBinding { Inline = new() { Format = content.Format, Dialect = content.Dialect, Content = content.Content } };
        }
        return call with
        {
            Parameters = JsonSerializer.SerializeToElement(values, JsonSerializerOptions.Web),
            FunctionSchemaSnapshots = null,
            DerivedProjectionInputHash = input is null ? null : FunctionContentSchemas.InputIdentityHash(input)
        };
    }
}
